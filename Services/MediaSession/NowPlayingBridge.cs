using System;
using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using IzumiMusic.ViewModels;

namespace IzumiMusic.Services.MediaSession;

/// <summary>
/// 把播放器的状态推给系统媒体卡，再把系统那边的操作接回播放器。
///
/// 是「胶水」不是「状态源」：所有真相仍然在 <see cref="MainViewModel"/> 上，
/// 这里只做三件事——
/// 1) 听 VM 的属性变化，翻译成后端能懂的快照；
/// 2) 把后端的回调 post 回 UI 线程再动 VM（D-Bus / WinRT 回调都不在 UI 线程）；
/// 3) 管住「封面图落到临时文件」这件后端需要、VM 不关心的事。
/// </summary>
public sealed class NowPlayingBridge : IDisposable
{
    /// <summary>
    /// 封面落盘的位置。放临时目录而不是缓存目录：
    /// 这张图是给系统读的（MPRIS 只认 URL），跟「缓存开关」「缓存上限」都不是一回事，
    /// 用户关掉缓存也不该让媒体卡变成灰块。
    /// </summary>
    private static readonly string ArtDirectory =
        Path.Combine(Path.GetTempPath(), "izumi-media-art");

    private readonly MainViewModel _vm;
    private readonly IMediaSession _session;
    private readonly Action? _raise;

    /// <summary>封面已经存成文件的那首歌；换歌就作废，避免媒体卡挂着上一首的图。</summary>
    private string _artTrackId = "";
    private string? _artPath;

    private bool _disposed;

    private NowPlayingBridge(MainViewModel vm, IMediaSession session, Action? raise)
    {
        _vm = vm;
        _session = session;
        _raise = raise;

        session.PlayPauseRequested += OnPlayPauseRequested;
        session.NextRequested += OnNextRequested;
        session.PreviousRequested += OnPreviousRequested;
        session.SeekToRequested += OnSeekToRequested;
        session.SeekByRequested += OnSeekByRequested;
        session.VolumeRequested += OnVolumeRequested;
        session.LoopModeRequested += OnLoopModeRequested;
        session.ShuffleRequested += OnShuffleRequested;
        session.RaiseRequested += OnRaiseRequested;

        vm.PropertyChanged += OnShellPropertyChanged;

        // 先把当前状态推一遍：程序起来时如果已经在播（回放上次的队列），
        // 媒体卡不必等下一次属性变化才出现。
        _session.SetVolume(vm.Volume);
        PublishModes();
        PublishPlayback();
        PublishTrack();

        _ = session.StartAsync();
        _ = Task.Run(CleanupArtDirectory);
    }

    /// <summary>
    /// 给这个播放器挂上系统媒体卡。当前只实现了 Linux 的 MPRIS，
    /// 其它平台返回 null——桥接层没必要为一个「还没实现的平台」建一堆空对象。
    /// </summary>
    /// <param name="raise">系统要求把窗口抬到前台时调它（点媒体卡上的应用名）。</param>
    public static NowPlayingBridge? Attach(MainViewModel vm, Action? raise = null)
    {
        if (!MprisMediaSession.IsSupported)
            return null;

        return new NowPlayingBridge(vm, new MprisMediaSession(), raise);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        _vm.PropertyChanged -= OnShellPropertyChanged;

        _session.PlayPauseRequested -= OnPlayPauseRequested;
        _session.NextRequested -= OnNextRequested;
        _session.PreviousRequested -= OnPreviousRequested;
        _session.SeekToRequested -= OnSeekToRequested;
        _session.SeekByRequested -= OnSeekByRequested;
        _session.VolumeRequested -= OnVolumeRequested;
        _session.LoopModeRequested -= OnLoopModeRequested;
        _session.ShuffleRequested -= OnShuffleRequested;
        _session.RaiseRequested -= OnRaiseRequested;

        _session.Dispose();
    }

    // ---------------------------------------------------------------- VM → 系统

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 这里是插在播放器属性变化链路里的：抛异常会把「切歌 / 开始播放」本身弄失败，
        // 所以整段兜住——媒体卡坏了顶多不显示，不能拖累播放。
        try
        {
            switch (e.PropertyName)
            {
                case nameof(MainViewModel.CurrentTrack):
                    PublishTrack();
                    PublishPlayback();
                    break;

                case nameof(MainViewModel.IsPlaying):
                    PublishPlayback();
                    break;

                case nameof(MainViewModel.NowPlayingCover):
                    // 封面是后到的（列表先出、大图后下），到了再补一次 Metadata。
                    TryPublishArt();
                    break;

                case nameof(MainViewModel.PositionText):
                    // 每 tick（200ms）都会走到这里，但 SetPosition 只是挪一下校准点、不发信号；
                    // 真正需要广播的只有「切歌 / 暂停」那些明确的状态变化。
                    _session.SetPosition(_vm.PositionMilliseconds);
                    break;

                case nameof(MainViewModel.Volume):
                    _session.SetVolume(_vm.Volume);
                    break;

                case nameof(MainViewModel.IsShuffleOn):
                case nameof(MainViewModel.Repeat):
                    PublishModes();
                    break;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[mpris] 推状态失败（{e.PropertyName}）：{ex.Message}");
        }
    }

    private void PublishPlayback()
    {
        var status = _vm.CurrentTrack is null
            ? MediaPlaybackStatus.Stopped
            : _vm.IsPlaying ? MediaPlaybackStatus.Playing : MediaPlaybackStatus.Paused;

        _session.SetPlayback(status);
    }

    private void PublishModes()
    {
        var loop = _vm.Repeat switch
        {
            RepeatMode.One => MediaLoopMode.Track,
            RepeatMode.All => MediaLoopMode.Playlist,
            _ => MediaLoopMode.None,
        };

        _session.SetModes(_vm.IsShuffleOn, loop);
    }

    private void PublishTrack()
    {
        PublishTrackCore();
        TryPublishArt();
    }

    /// <summary>只重发曲目信息，不碰封面（封面那条路自己会再调它一次）。</summary>
    private void PublishTrackCore()
    {
        if (_vm.CurrentTrack is not { } row)
        {
            _artTrackId = "";
            _artPath = null;
            _session.SetTrack(null);
            return;
        }

        var key = row.Track.Key;

        // 换歌：旧封面立刻作废。宁可让媒体卡先显示占位图，也别挂着上一首的封面。
        if (!string.Equals(key, _artTrackId, StringComparison.Ordinal))
        {
            _artTrackId = key;
            _artPath = null;
        }

        _session.SetTrack(new NowPlayingTrack(
            key,
            row.Track.Name,
            row.Track.ArtistName,
            row.Track.AlbumName,
            row.Track.DurationMs,
            _artPath));
    }

    /// <summary>
    /// 把当前封面写成 PNG，路径交给后端当 artUrl。
    ///
    /// 前端只有内存里的 <c>Bitmap</c>，MPRIS 要的是 URL，所以必须落一次盘。
    /// 文件名带曲目哈希：同名覆盖的话，GNOME 那边会继续用缓存里的旧图，
    /// 换了歌还是上一张封面。
    /// </summary>
    private void TryPublishArt()
    {
        if (_vm.NowPlayingCover is not { } cover || _vm.CurrentTrack is not { } row)
            return;

        var key = row.Track.Key;

        // 同一首歌已经存过（封面补到之前也调过一次）就不重复写盘。
        if (string.Equals(key, _artTrackId, StringComparison.Ordinal) && _artPath is not null)
            return;

        var name = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant() + ".png";
        var path = Path.Combine(ArtDirectory, name);

        try
        {
            Directory.CreateDirectory(ArtDirectory);
            // 和 --shot / 封面自检用同一个编码器选项，PNG 是各家桌面都认的格式。
            cover.Save(path, new PngBitmapEncoderOptions());
        }
        catch (Exception)
        {
            // 存不下来就当没有封面，媒体卡退占位图，不影响播放。
            return;
        }

        // 写的这几毫秒里用户可能已经切歌了，这张图就对不上当前曲目。
        if (!string.Equals(_vm.CurrentTrack?.Track.Key, key, StringComparison.Ordinal))
            return;

        _artTrackId = key;
        _artPath = path;
        PublishTrackCore();
    }

    /// <summary>清掉过期的封面文件。一张一换，不清理的话临时目录会越积越多。</summary>
    private static void CleanupArtDirectory()
    {
        try
        {
            if (!Directory.Exists(ArtDirectory))
                return;

            var cutoff = DateTime.UtcNow.AddDays(-7);
            foreach (var file in Directory.EnumerateFiles(ArtDirectory, "*.png"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                        File.Delete(file);
                }
                catch (Exception)
                {
                }
            }
        }
        catch (Exception)
        {
        }
    }

    // ---------------------------------------------------------------- 系统 → VM

    private void OnPlayPauseRequested() => Post(() => _vm.TogglePlayCommand.Execute(null));

    private void OnNextRequested() => Post(() => _vm.NextTrackCommand.Execute(null));

    private void OnPreviousRequested() => Post(() => _vm.PrevTrackCommand.Execute(null));

    private void OnSeekToRequested(double positionMs) => Post(() =>
    {
        var duration = _vm.DurationMilliseconds;
        if (duration <= 0)
            return;

        _vm.SeekCommand.Execute(Math.Clamp(positionMs / duration, 0, 1));
    });

    private void OnSeekByRequested(double offsetMs) => Post(() =>
    {
        var duration = _vm.DurationMilliseconds;
        if (duration <= 0)
            return;

        var target = _vm.PositionMilliseconds + offsetMs;
        _vm.SeekCommand.Execute(Math.Clamp(target / duration, 0, 1));
    });

    private void OnVolumeRequested(int volume) => Post(() => _vm.Volume = volume);

    private void OnLoopModeRequested(MediaLoopMode mode) => Post(() =>
    {
        // 系统那边只有三态，映射到播放器自己的循环模式。
        _vm.Repeat = mode switch
        {
            MediaLoopMode.Track => RepeatMode.One,
            MediaLoopMode.Playlist => RepeatMode.All,
            _ => RepeatMode.Off,
        };
    });

    private void OnShuffleRequested(bool shuffle) => Post(() => _vm.IsShuffleOn = shuffle);

    private void OnRaiseRequested() => Post(() => _raise?.Invoke());

    /// <summary>D-Bus / WinRT 的回调线程不能直接动 VM（绑定、集合、渲染都不在这条线程上）。</summary>
    private static void Post(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
            action();
        else
            Dispatcher.UIThread.Post(action);
    }
}
