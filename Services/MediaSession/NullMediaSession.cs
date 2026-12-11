using System;
using System.Threading;
using System.Threading.Tasks;

namespace IzumiMusic.Services.MediaSession;

/// <summary>
/// 什么都没做的媒体会话。
///
/// 用在「这个平台还没实现」和「没有会话总线」两种情况下：
/// 桥接层的接线逻辑只写一遍，不需要在外面到处判断「当前平台支持吗」。
/// </summary>
public sealed class NullMediaSession : IMediaSession
{
    public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;

    public void SetTrack(NowPlayingTrack? track)
    {
    }

    public void SetPlayback(MediaPlaybackStatus status)
    {
    }

    public void SetPosition(double positionMs)
    {
    }

    public void SetVolume(int volume)
    {
    }

    public void SetModes(bool shuffle, MediaLoopMode loop)
    {
    }

    public event Action? PlayPauseRequested;
    public event Action? NextRequested;
    public event Action? PreviousRequested;
    public event Action<double>? SeekToRequested;
    public event Action<double>? SeekByRequested;
    public event Action<int>? VolumeRequested;
    public event Action<MediaLoopMode>? LoopModeRequested;
    public event Action<bool>? ShuffleRequested;
    public event Action? RaiseRequested;

    public void Dispose()
    {
        // 事件字段只是为了让编译器不报「从未使用」，从来不会有人订阅空实现。
        _ = PlayPauseRequested;
        _ = NextRequested;
        _ = PreviousRequested;
        _ = SeekToRequested;
        _ = SeekByRequested;
        _ = VolumeRequested;
        _ = LoopModeRequested;
        _ = ShuffleRequested;
        _ = RaiseRequested;
    }
}
