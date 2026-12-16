namespace Lunote.Services.Audio;

/// <summary>播放会话对外可见的状态。</summary>
public enum PlaybackState
{
    /// <summary>解码器正在初始化 / 尚未产出数据。</summary>
    Decoding,

    /// <summary>正在等待缓冲区补充到可播放水位。</summary>
    Buffering,

    /// <summary>正常播放中。</summary>
    Playing,

    /// <summary>暂停（设备停止消费，缓冲区保留）。</summary>
    Paused,

    /// <summary>播放结束（数据已全部消费）。</summary>
    Ended,

    /// <summary>解码或下载失败。</summary>
    Failed,
}
