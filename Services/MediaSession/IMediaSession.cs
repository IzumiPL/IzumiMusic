using System;
using System.Threading;
using System.Threading.Tasks;

namespace IzumiMusic.Services.MediaSession;

/// <summary>
/// 系统侧媒体卡上要显示的那首歌。
///
/// 只带「系统要知道的」东西，不塞 <see cref="Models.Track"/>：
/// 后端是 MPRIS / SMTC / Now Playing 这些平台 API，它们不认识项目的模型，
/// 而且桥接层要能在不碰模型的前提下拼出这份快照。
/// </summary>
/// <param name="Id">稳定标识（在线歌是 mid，本地歌是路径），后端拿去生成「当前曲目 id」。</param>
/// <param name="ArtPath">封面图文件路径；空表示没有封面，系统显示占位图。</param>
public sealed record NowPlayingTrack(
    string Id,
    string Title,
    string Artist,
    string Album,
    double DurationMs,
    string? ArtPath);

/// <summary>播放状态。MPRIS 的 Playing / Paused / Stopped 是三态，别用 bool 硬凑。</summary>
public enum MediaPlaybackStatus
{
    Stopped,
    Playing,
    Paused,
}

/// <summary>循环模式，对应 MPRIS 的 LoopStatus。</summary>
public enum MediaLoopMode
{
    None,
    Track,
    Playlist,
}

/// <summary>
/// 一块系统媒体会话后端。
///
/// 上层（<see cref="NowPlayingBridge"/>）只往下推状态，只从事件里收用户操作：
/// 系统那边的「播放 / 下一首 / 拖进度」要能反过来驱动播放器，光显示是不够的。
/// 平台实现里所有成员都可能在 UI 线程或 D-Bus / WinRT 的回调线程上被调到，
/// 实现自己保证线程安全，桥接层不替它扛。
/// </summary>
public interface IMediaSession : IDisposable
{
    /// <summary>
    /// 连上系统。失败（没有会话总线、接口不可用）就安静地不显示媒体卡，
    /// 不能因为「通知栏」这一个功能把播放器拖垮。
    /// </summary>
    Task StartAsync(CancellationToken ct = default);

    /// <summary>换歌（传 null 表示没在播任何东西）。</summary>
    void SetTrack(NowPlayingTrack? track);

    /// <summary>播放 / 暂停 / 停止。</summary>
    void SetPlayback(MediaPlaybackStatus status);

    /// <summary>
    /// 校准播放位置（毫秒）。只在切歌、seek、进度数字跳动时调，
    /// 别跟着 200ms 的 ticker 每帧推：系统那边是「按播放态自己插值 + 偶尔来读一次」，
    /// 每帧发通知只会让桌面卡成幻灯片。
    /// </summary>
    void SetPosition(double positionMs);

    /// <summary>音量 0–100，和项目里的整数音量同一套单位。</summary>
    void SetVolume(int volume);

    /// <summary>播放模式（随机 / 循环）。</summary>
    void SetModes(bool shuffle, MediaLoopMode loop);

    /// <summary>系统那边点了播放/暂停（也包含「Play」「Pause」「Stop」折过来的）。</summary>
    event Action? PlayPauseRequested;

    event Action? NextRequested;

    event Action? PreviousRequested;

    /// <summary>绝对定位，单位毫秒。</summary>
    event Action<double>? SeekToRequested;

    /// <summary>相对定位（正负），单位毫秒。</summary>
    event Action<double>? SeekByRequested;

    /// <summary>系统调了音量滑杆，单位 0–100。</summary>
    event Action<int>? VolumeRequested;

    /// <summary>循环模式被改（KDE 的媒体控制器会发）。</summary>
    event Action<MediaLoopMode>? LoopModeRequested;

    /// <summary>随机开关被改。</summary>
    event Action<bool>? ShuffleRequested;

    /// <summary>系统那边要求把窗口抬出来（点媒体卡上的「打开应用」）。</summary>
    event Action? RaiseRequested;
}
