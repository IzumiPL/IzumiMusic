using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Tmds.DBus.Protocol;

namespace IzumiMusic.Services.MediaSession;

/// <summary>
/// Linux 的系统媒体卡：自己当一台 MPRIS 播放器挂到会话总线上。
///
/// GNOME 43+ 的通知中心 / 快速设置、KDE 的「媒体控制器」、锁屏上的播放控件，
/// 读的都是 MPRIS（<c>org.mpris.MediaPlayer2.Player</c>），所以这里做的是「服务端」：
/// 导出对象、答属性查询、把用户按的键用事件抛回给播放器。
///
/// 用 <c>Tmds.DBus.Protocol</c> 而不是它的高层封装：高层那套靠反射建代理，
/// 这个项目开着 <c>PublishAot</c>，反射路径在发布版里会直接崩。
/// 代价是要手写消息编解码，但 MPRIS 用到的类型就那几个（s / b / d / x / as / a{sv}）。
///
/// 位置（Position）**不主动推**：协议里它是「客户端来读」的属性，
/// GNOME 会按 PlaybackStatus 自己插值。这里只记一个校准点（位置 + 校准时的时间戳），
/// 读的时候按播放态外推——省掉每秒一次的全网广播。
/// </summary>
public sealed class MprisMediaSession : IMediaSession
{
    internal const string ObjectPath = "/org/mpris/MediaPlayer2";
    internal const string RootInterface = "org.mpris.MediaPlayer2";
    internal const string PlayerInterface = "org.mpris.MediaPlayer2.Player";

    private const string PropertiesInterface = "org.freedesktop.DBus.Properties";
    private const string BaseBusName = "org.mpris.MediaPlayer2.IzumiMusic";

    /// <summary>没有曲目时 MPRIS 约定的 id，客户端据此判断「这首歌已经不在播了」。</summary>
    private const string NoTrackPath = "/org/mpris/MediaPlayer2/TrackList/NoTrack";

    private readonly Stopwatch _clock = Stopwatch.StartNew();

    /// <summary>状态会被两拨人碰：UI 线程推、D-Bus 线程读/改（系统调 Set/Seek）。</summary>
    private readonly object _gate = new();

    private DBusConnection? _connection;
    private bool _disposed;

    private NowPlayingTrack? _track;
    private MediaPlaybackStatus _status = MediaPlaybackStatus.Stopped;
    private double _positionMs;
    private long _positionStampMs;
    private double _durationMs;
    private double _volume = 0.8;
    private bool _shuffle;
    private MediaLoopMode _loop = MediaLoopMode.None;

    public event Action? PlayPauseRequested;
    public event Action? NextRequested;
    public event Action? PreviousRequested;
    public event Action<double>? SeekToRequested;
    public event Action<double>? SeekByRequested;
    public event Action<int>? VolumeRequested;
    public event Action<MediaLoopMode>? LoopModeRequested;
    public event Action<bool>? ShuffleRequested;
    public event Action? RaiseRequested;

    /// <summary>这台机器上能不能用：必须是 Linux，而且有会话总线（纯 SSH 里没有）。</summary>
    public static bool IsSupported
    {
        get
        {
            if (!OperatingSystem.IsLinux())
                return false;

            try
            {
                return !string.IsNullOrEmpty(DBusAddress.Session);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (!IsSupported || _disposed)
            return;

        var address = DBusAddress.Session!;
        var connection = new DBusConnection(address);

        try
        {
            await connection.ConnectAsync().ConfigureAwait(false);
            connection.AddMethodHandler(new MprisObject(this));
            _connection = connection;

            // 正常情况独占 org.mpris.MediaPlayer2.IzumiMusic。
            // 已经开着一个实例（用户又双击了一次）时不要干等：抢不到就退成带 pid 的名字，
            // 两台各显示各的；否则后来的那台既不显示、又一直排队等着，用户只会觉得「没生效」。
            if (!await connection.TryRequestNameAsync(BaseBusName, RequestNameOptions.None).ConfigureAwait(false))
            {
                var fallback = $"{BaseBusName}.instance{Environment.ProcessId}";
                if (!await connection.TryRequestNameAsync(fallback, RequestNameOptions.ReplaceExisting).ConfigureAwait(false))
                    Console.WriteLine($"[mpris] 拿不到总线名 {BaseBusName}，系统媒体卡不会出现");
            }
        }
        catch (Exception ex)
        {
            // 通知栏是锦上添花：连不上总线就当没这功能，播放照旧。
            Console.WriteLine($"[mpris] 连接会话总线失败：{ex.Message}");
            _connection = null;
            connection.Dispose();
        }
    }

    public void SetTrack(NowPlayingTrack? track)
    {
        bool canSkipChanged;

        lock (_gate)
        {
            // 从「没有曲目」到「有曲目」会翻转 CanGoNext / CanGoPrevious，
            // 这个翻转必须靠信号通知出去，见下面注释。
            canSkipChanged = (_track is not null) != (track is not null);

            _track = track;
            _durationMs = track?.DurationMs ?? 0;
            _positionMs = 0;
            _positionStampMs = _clock.ElapsedMilliseconds;
        }

        var changed = new Dictionary<string, VariantValue> { ["Metadata"] = MetadataValue() };

        // 桌面环境不是每次都重新读全部属性：读一次 GetAll 之后就只靠 PropertiesChanged 更新。
        // 程序刚起来时没有曲目，CanGoNext / CanGoPrevious 都是 false，GNOME 会据此把
        // 上一首 / 下一首按钮置灰（GNOME Shell 里是 reactive = false，点上去毫无反应）。
        // 开始播放时如果不把这两个属性一起推过去，按钮就永远是灰的——「点不掉」。
        if (canSkipChanged)
        {
            var canSkip = VariantValue.Bool(track is not null);
            changed["CanGoNext"] = canSkip;
            changed["CanGoPrevious"] = canSkip;
        }

        EmitPropertiesChanged(changed);
    }

    public void SetPlayback(MediaPlaybackStatus status)
    {
        lock (_gate)
        {
            if (_status == status)
                return;

            // 先把当前进度定住再改状态：不然从 Playing 切到 Paused 之后，
            // 位置还会按「仍在播」继续外推，媒体卡上的进度条会自己往前爬。
            _positionMs = PositionLocked();
            _positionStampMs = _clock.ElapsedMilliseconds;
            _status = status;
        }

        EmitPropertiesChanged(new Dictionary<string, VariantValue>
        {
            ["PlaybackStatus"] = VariantValue.String(StatusText(status)),
        });
    }

    public void SetPosition(double positionMs)
    {
        lock (_gate)
        {
            _positionMs = Math.Max(0, positionMs);
            _positionStampMs = _clock.ElapsedMilliseconds;
        }
    }

    public void SetVolume(int volume)
    {
        var value = Math.Clamp(volume, 0, 100) / 100.0;

        lock (_gate)
        {
            if (Math.Abs(_volume - value) < 0.001)
                return;

            _volume = value;
        }

        EmitPropertiesChanged(new Dictionary<string, VariantValue> { ["Volume"] = VariantValue.Double(value) });
    }

    public void SetModes(bool shuffle, MediaLoopMode loop)
    {
        var changed = new Dictionary<string, VariantValue>();

        lock (_gate)
        {
            if (_shuffle != shuffle)
            {
                _shuffle = shuffle;
                changed["Shuffle"] = VariantValue.Bool(shuffle);
            }

            if (_loop != loop)
            {
                _loop = loop;
                changed["LoopStatus"] = VariantValue.String(LoopText(loop));
            }
        }

        EmitPropertiesChanged(changed);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        // 连接一断，总线名自动释放；下次启动不会撞名。
        _connection?.Dispose();
        _connection = null;
    }

    // ---------------------------------------------------------------- 读状态

    /// <summary>按「上次校准 + 已经过去了多久」估算当前进度。锁内调用。</summary>
    private double PositionLocked()
    {
        if (_status != MediaPlaybackStatus.Playing)
            return _positionMs;

        var position = _positionMs + (_clock.ElapsedMilliseconds - _positionStampMs);
        if (_durationMs > 0)
            return Math.Clamp(position, 0, _durationMs);

        return Math.Max(0, position);
    }

    private static string StatusText(MediaPlaybackStatus status) => status switch
    {
        MediaPlaybackStatus.Playing => "Playing",
        MediaPlaybackStatus.Paused => "Paused",
        _ => "Stopped",
    };

    private static string LoopText(MediaLoopMode loop) => loop switch
    {
        MediaLoopMode.Track => "Track",
        MediaLoopMode.Playlist => "Playlist",
        _ => "None",
    };

    /// <summary>MPRIS 的 trackid 必须是合法 object path，mid 里若有 `-`、路径里的 `/` 都得换掉。</summary>
    private static string TrackIdPath(string id)
    {
        var builder = new StringBuilder(id.Length + 24);
        builder.Append("/com/izumimusic/track/");

        foreach (var ch in id)
        {
            var ok = ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_';
            builder.Append(ok ? ch : '_');
        }

        return builder.Length > 24 ? builder.ToString() : builder.Append("unknown").ToString();
    }

    private VariantValue MetadataValue()
    {
        var metadata = new Dict<string, VariantValue>();

        NowPlayingTrack? track;
        lock (_gate)
            track = _track;

        if (track is null || track.Title.Length == 0)
        {
            metadata.Add("mpris:trackid", VariantValue.ObjectPath((ObjectPath)NoTrackPath));
            return metadata;
        }

        metadata.Add("mpris:trackid", VariantValue.ObjectPath((ObjectPath)TrackIdPath(track.Id)));

        if (track.DurationMs > 0)
            metadata.Add("mpris:length", VariantValue.Int64((long)Math.Round(track.DurationMs * 1000)));

        metadata.Add("xesam:title", VariantValue.String(track.Title));

        if (track.Artist.Length > 0)
            metadata.Add("xesam:artist", VariantValue.Array(new[] { track.Artist }));

        if (track.Album.Length > 0)
            metadata.Add("xesam:album", VariantValue.String(track.Album));

        // artUrl 用 file://：GNOME 也能吃 http，但走本地文件既不用等下载，
        // 也不受「缓存关掉」影响（这张图是给系统看的，不是歌单缓存）。
        if (!string.IsNullOrEmpty(track.ArtPath))
        {
            try
            {
                metadata.Add("mpris:artUrl", VariantValue.String(new Uri(track.ArtPath).AbsoluteUri));
            }
            catch (Exception)
            {
                // 路径不合法就干脆不给封面，系统会退回占位图。
            }
        }

        return metadata;
    }

    private Dictionary<string, VariantValue> RootProperties()
    {
        return new Dictionary<string, VariantValue>
        {
            ["Identity"] = VariantValue.String("IzumiMusic"),

            // 桌面环境靠它去找 .desktop 里的名字和图标；没有这个文件时 GNOME 显示 Unknown。
            ["DesktopEntry"] = VariantValue.String("izumimusic"),
            ["CanRaise"] = VariantValue.Bool(true),

            // 不给「从媒体卡退出程序」：真要退出走托盘菜单，媒体卡上误点一下就退太危险。
            ["CanQuit"] = VariantValue.Bool(false),
            ["SupportedUriSchemes"] = VariantValue.Array(Array.Empty<string>()),
            ["SupportedMimeTypes"] = VariantValue.Array(Array.Empty<string>()),
        };
    }

    private Dictionary<string, VariantValue> PlayerProperties()
    {
        MediaPlaybackStatus status;
        double volume;
        double positionUs;
        bool shuffle;
        MediaLoopMode loop;
        NowPlayingTrack? track;

        lock (_gate)
        {
            status = _status;
            volume = _volume;
            positionUs = PositionLocked() * 1000;
            shuffle = _shuffle;
            loop = _loop;
            track = _track;
        }

        return new Dictionary<string, VariantValue>
        {
            ["PlaybackStatus"] = VariantValue.String(StatusText(status)),
            ["LoopStatus"] = VariantValue.String(LoopText(loop)),
            ["Rate"] = VariantValue.Double(1.0),
            ["Shuffle"] = VariantValue.Bool(shuffle),
            ["Metadata"] = MetadataValue(),
            ["Volume"] = VariantValue.Double(volume),
            ["Position"] = VariantValue.Int64((long)Math.Round(positionUs)),
            ["MinimumRate"] = VariantValue.Double(1.0),
            ["MaximumRate"] = VariantValue.Double(1.0),
            ["CanGoNext"] = VariantValue.Bool(track is not null),
            ["CanGoPrevious"] = VariantValue.Bool(track is not null),
            ["CanPlay"] = VariantValue.Bool(true),
            ["CanPause"] = VariantValue.Bool(true),
            ["CanSeek"] = VariantValue.Bool(true),
            ["CanControl"] = VariantValue.Bool(true),
        };
    }

    // ---------------------------------------------------------------- 信号

    private void EmitPropertiesChanged(Dictionary<string, VariantValue> changed)
    {
        if (changed.Count == 0)
            return;

        var connection = _connection;
        if (connection is null || _disposed)
            return;

        try
        {
            var writer = connection.GetMessageWriter();
            writer.WriteSignalHeader(null, ObjectPath, PropertiesInterface, "PropertiesChanged", "sa{sv}as");
            writer.WriteString(PlayerInterface);
            writer.WriteDictionary(changed);
            writer.WriteArray(Array.Empty<string>());
            connection.TrySendMessage(writer.CreateMessage());
        }
        catch (Exception)
        {
            // 总线断了就当没这回事，等下次状态变化再看。
        }
    }

    private static void EmitEmptySignal(DBusConnection? connection, string @interface, string member)
    {
        if (connection is null)
            return;

        try
        {
            var writer = connection.GetMessageWriter();
            writer.WriteSignalHeader(null, ObjectPath, @interface, member, null);
            connection.TrySendMessage(writer.CreateMessage());
        }
        catch (Exception)
        {
        }
    }

    // ---------------------------------------------------------------- 方法调用

    /// <summary>处理一条到达 <c>/org/mpris/MediaPlayer2</c> 的调用。</summary>
    internal void Handle(MethodContext context)
    {
        var iface = context.Request.InterfaceAsString ?? "";
        var member = context.Request.MemberAsString ?? "";

        try
        {
            if (context.IsDBusIntrospectRequest)
            {
                context.ReplyIntrospectXml(
                    new ReadOnlyMemory<byte>[]
                    {
                        Encoding.UTF8.GetBytes(RootXml),
                        Encoding.UTF8.GetBytes(PlayerXml),
                    },
                    Array.Empty<string>());
                return;
            }

            switch (iface)
            {
                case PropertiesInterface:
                    HandleProperties(context, member);
                    return;
                case RootInterface:
                    HandleRoot(context, member);
                    return;
                case PlayerInterface:
                    HandlePlayer(context, member);
                    return;
                default:
                    context.ReplyError("org.freedesktop.DBus.Error.UnknownInterface", $"未知接口：{iface}");
                    return;
            }
        }
        catch (Exception ex)
        {
            try
            {
                context.HandleException(ex, false);
            }
            catch (Exception)
            {
                // 连错误都回不出去（客户端已经走了），忽略。
            }
        }
    }

    private void HandleProperties(MethodContext context, string member)
    {
        var reader = context.Request.GetBodyReader();

        switch (member)
        {
            case "Get":
            {
                var iface = reader.ReadString();
                var name = reader.ReadString();

                if (!TryGetProperty(iface, name, out var value, out var error))
                {
                    context.ReplyError("org.freedesktop.DBus.Error.InvalidArgs", error);
                    return;
                }

                var writer = context.CreateReplyWriter("v");
                writer.WriteVariant(value);
                context.Reply(writer.CreateMessage());
                return;
            }

            case "GetAll":
            {
                var iface = reader.ReadString();
                var properties = iface switch
                {
                    RootInterface => RootProperties(),
                    PlayerInterface => PlayerProperties(),
                    _ => null,
                };

                if (properties is null)
                {
                    context.ReplyError("org.freedesktop.DBus.Error.UnknownInterface", $"未知接口：{iface}");
                    return;
                }

                var writer = context.CreateReplyWriter("a{sv}");
                writer.WriteDictionary(properties);
                context.Reply(writer.CreateMessage());
                return;
            }

            case "Set":
            {
                var iface = reader.ReadString();
                var name = reader.ReadString();
                var value = reader.ReadVariantValue();

                // 只接三个「系统媒体卡真会改」的属性；其余是只读的，
                // 按协议回 PropertyReadOnly，别静默吞掉——客户端会据此判断按钮该不该亮。
                if (iface != PlayerInterface)
                {
                    context.ReplyError("org.freedesktop.DBus.Error.PropertyReadOnly", $"{iface} 的属性不可写");
                    return;
                }

                switch (name)
                {
                    case "Volume":
                        VolumeRequested?.Invoke((int)Math.Round(value.GetDouble() * 100));
                        break;
                    case "Shuffle":
                        ShuffleRequested?.Invoke(value.GetBool());
                        break;
                    case "LoopStatus":
                        LoopModeRequested?.Invoke(value.GetString() switch
                        {
                            "Track" => MediaLoopMode.Track,
                            "Playlist" => MediaLoopMode.Playlist,
                            _ => MediaLoopMode.None,
                        });
                        break;
                    default:
                        context.ReplyError("org.freedesktop.DBus.Error.PropertyReadOnly", $"{name} 是只读属性");
                        return;
                }

                ReplyEmpty(context);
                return;
            }

            default:
                context.ReplyUnknownMethodError();
                return;
        }
    }

    /// <summary>按接口取一个属性。找不到时 <paramref name="error"/> 给客户端看的理由。</summary>
    private bool TryGetProperty(string iface, string name, out VariantValue value, out string error)
    {
        value = default;
        error = "";

        if (iface != RootInterface && iface != PlayerInterface)
        {
            error = $"未知接口：{iface}";
            return false;
        }

        var properties = iface == RootInterface ? RootProperties() : PlayerProperties();

        if (!properties.TryGetValue(name, out value))
        {
            error = $"{iface} 上没有属性 {name}";
            return false;
        }

        return true;
    }

    private void HandleRoot(MethodContext context, string member)
    {
        switch (member)
        {
            case "Raise":
                RaiseRequested?.Invoke();
                ReplyEmpty(context);
                return;
            case "Quit":
                // 声明了 CanQuit=false，真要实现也别让媒体卡上的一个误点把程序退掉。
                context.ReplyError("org.freedesktop.DBus.Error.NotSupported", "不支持从系统媒体卡退出");
                return;
            default:
                context.ReplyUnknownMethodError();
                return;
        }
    }

    private void HandlePlayer(MethodContext context, string member)
    {
        switch (member)
        {
            case "Play":
            case "Pause":
            case "PlayPause":
            case "Stop":
                // 播放器只有「切换」这一个动作：按 Play 时已经在播就别再切回去。
                // 先问一下当前状态，避免系统重复发同一个指令导致来回跳。
                if (member != "PlayPause" && ShouldIgnore(member))
                {
                    ReplyEmpty(context);
                    return;
                }

                PlayPauseRequested?.Invoke();
                ReplyEmpty(context);
                return;

            case "Next":
                NextRequested?.Invoke();
                ReplyEmpty(context);
                return;

            case "Previous":
                PreviousRequested?.Invoke();
                ReplyEmpty(context);
                return;

            case "Seek":
            {
                var offsetUs = context.Request.GetBodyReader().ReadInt64();
                SeekByRequested?.Invoke(offsetUs / 1000.0);
                ReplyEmpty(context);
                return;
            }

            case "SetPosition":
            {
                // 第一个参数是 trackid，简单起见不校验——客户端只会拿我们发出去的那一个。
                var reader = context.Request.GetBodyReader();
                reader.ReadObjectPathAsString();
                var positionUs = reader.ReadInt64();

                // 顺手把自己的校准点挪过去：客户端马上会来读 Position，
                // 这时要是还报旧值，进度条会「弹回去再跳过来」。
                SetPosition(positionUs / 1000.0);
                EmitSeeked(positionUs);
                SeekToRequested?.Invoke(positionUs / 1000.0);
                ReplyEmpty(context);
                return;
            }

            case "OpenUri":
                context.ReplyError("org.freedesktop.DBus.Error.NotSupported", "不支持从系统媒体卡打开链接");
                return;

            default:
                context.ReplyUnknownMethodError();
                return;
        }
    }

    /// <summary>这条指令在当前状态下是不是可以不理（Play 已经播着、Pause 已经停着）。</summary>
    private bool ShouldIgnore(string member)
    {
        MediaPlaybackStatus status;
        lock (_gate)
            status = _status;

        return member switch
        {
            "Play" => status == MediaPlaybackStatus.Playing,
            "Pause" or "Stop" => status != MediaPlaybackStatus.Playing,
            _ => false,
        };
    }

    private void EmitSeeked(long positionUs)
    {
        var connection = _connection;
        if (connection is null)
            return;

        try
        {
            var writer = connection.GetMessageWriter();
            writer.WriteSignalHeader(null, ObjectPath, PlayerInterface, "Seeked", "x");
            writer.WriteInt64(positionUs);
            connection.TrySendMessage(writer.CreateMessage());
        }
        catch (Exception)
        {
        }
    }

    private static void ReplyEmpty(MethodContext context)
    {
        var writer = context.CreateReplyWriter(null);
        context.Reply(writer.CreateMessage());
    }

    // ---------------------------------------------------------------- 自描述

    /// <summary>
    /// 自省 XML。桌面环境不靠它显示媒体卡（那是读属性），
    /// 但 <c>busctl introspect</c> / <c>gdbus introspect</c> 和排障都靠它，
    /// 少了这段 <c>--notifycheck</c> 也没法确认接口真的导出成功了。
    /// </summary>
    private const string RootXml = """
        <interface name="org.mpris.MediaPlayer2">
          <method name="Raise"/>
          <method name="Quit"/>
          <property name="CanQuit" type="b" access="read"/>
          <property name="CanRaise" type="b" access="read"/>
          <property name="Identity" type="s" access="read"/>
          <property name="DesktopEntry" type="s" access="read"/>
          <property name="SupportedUriSchemes" type="as" access="read"/>
          <property name="SupportedMimeTypes" type="as" access="read"/>
        </interface>
        """;

    private const string PlayerXml = """
        <interface name="org.mpris.MediaPlayer2.Player">
          <method name="Next"/>
          <method name="Previous"/>
          <method name="Pause"/>
          <method name="PlayPause"/>
          <method name="Stop"/>
          <method name="Play"/>
          <method name="Seek">
            <arg name="Offset" type="x" direction="in"/>
          </method>
          <method name="SetPosition">
            <arg name="TrackId" type="o" direction="in"/>
            <arg name="Position" type="x" direction="in"/>
          </method>
          <method name="OpenUri">
            <arg name="Uri" type="s" direction="in"/>
          </method>
          <signal name="Seeked">
            <arg name="Position" type="x"/>
          </signal>
          <property name="PlaybackStatus" type="s" access="read"/>
          <property name="LoopStatus" type="s" access="readwrite"/>
          <property name="Rate" type="d" access="read"/>
          <property name="Shuffle" type="b" access="readwrite"/>
          <property name="Metadata" type="a{sv}" access="read"/>
          <property name="Volume" type="d" access="readwrite"/>
          <property name="Position" type="x" access="read"/>
          <property name="MinimumRate" type="d" access="read"/>
          <property name="MaximumRate" type="d" access="read"/>
          <property name="CanGoNext" type="b" access="read"/>
          <property name="CanGoPrevious" type="b" access="read"/>
          <property name="CanPlay" type="b" access="read"/>
          <property name="CanPause" type="b" access="read"/>
          <property name="CanSeek" type="b" access="read"/>
          <property name="CanControl" type="b" access="read"/>
        </interface>
        """;
}

/// <summary>
/// 把 <see cref="MprisMediaSession"/> 挂到 D-Bus 的对象路径上。
///
/// 单开一个类型是因为 <see cref="IPathMethodHandler"/> 要求同步返回
/// （处理期间连接不读新消息），所以这里只做一件事：转手交给会话。
/// </summary>
internal sealed class MprisObject(MprisMediaSession session) : IPathMethodHandler
{
    public string Path => MprisMediaSession.ObjectPath;

    public bool HandlesChildPaths => false;

    public ValueTask HandleMethodAsync(MethodContext context)
    {
        session.Handle(context);
        return default;
    }
}
