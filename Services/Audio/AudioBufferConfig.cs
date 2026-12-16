using System;

namespace Lunote.Services.Audio;

/// <summary>
/// 解码输出与 PCM 缓冲区的参数配置。
///
/// 解码输出固定为 48kHz / 双声道 / Float32；缓冲区默认 3 秒，
/// 低水位 0.5 秒（低于它开始补充），高水位 2 秒（达到它停止解码）。
/// 需要调整缓冲容量时构造新的配置传给 <see cref="PlaybackSession"/> 即可。
/// </summary>
public sealed record AudioBufferConfig
{
    /// <summary>默认采样率（Hz）。</summary>
    public const int DefaultSampleRate = 48000;

    /// <summary>默认声道数。</summary>
    public const int DefaultChannels = 2;

    /// <summary>默认 PCM 缓冲时长（秒）。</summary>
    public const double DefaultBufferSeconds = 3.0;

    /// <summary>默认低水位（秒）。</summary>
    public const double DefaultLowWaterSeconds = 0.5;

    /// <summary>默认高水位（秒）。</summary>
    public const double DefaultHighWaterSeconds = 2.0;

    /// <summary>默认配置。</summary>
    public static AudioBufferConfig Default { get; } = new();

    public int SampleRate { get; init; } = DefaultSampleRate;

    public int Channels { get; init; } = DefaultChannels;

    /// <summary>PCM 缓冲区时长（秒）。</summary>
    public double BufferSeconds { get; init; } = DefaultBufferSeconds;

    /// <summary>低水位（秒）：可播数据降到这个量以下时开始补充。</summary>
    public double LowWaterSeconds { get; init; } = DefaultLowWaterSeconds;

    /// <summary>高水位（秒）：可播数据达到这个量时停止解码。</summary>
    public double HighWaterSeconds { get; init; } = DefaultHighWaterSeconds;

    /// <summary>缓冲区容量（采样数）。</summary>
    public int CapacitySamples => Samples(BufferSeconds);

    /// <summary>低水位（采样数）。</summary>
    public int LowWaterSamples => Samples(LowWaterSeconds);

    /// <summary>高水位（采样数）。</summary>
    public int HighWaterSamples => Samples(HighWaterSeconds);

    /// <summary>校验参数是否自洽，配置错误时尽早抛异常，别在音频线程里才炸。</summary>
    public void Validate()
    {
        if (SampleRate <= 0)
            throw new InvalidOperationException("采样率必须大于 0");
        if (Channels <= 0)
            throw new InvalidOperationException("声道数必须大于 0");
        if (BufferSeconds <= 0 || LowWaterSeconds < 0 || HighWaterSeconds <= 0)
            throw new InvalidOperationException("缓冲时长必须大于 0");
        if (LowWaterSeconds >= HighWaterSeconds)
            throw new InvalidOperationException("低水位必须小于高水位");
        if (HighWaterSeconds >= BufferSeconds)
            throw new InvalidOperationException("高水位必须小于缓冲总时长");
        if (CapacitySamples <= 0)
            throw new InvalidOperationException("缓冲区容量必须大于 0");
        if (HighWaterSamples > CapacitySamples)
            throw new InvalidOperationException("高水位不能超过缓冲区容量");
    }

    private int Samples(double seconds) => (int)Math.Ceiling(SampleRate * Channels * seconds);
}
