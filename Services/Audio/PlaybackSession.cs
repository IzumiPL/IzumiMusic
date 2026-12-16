using System;
using System.Threading;
using System.Threading.Tasks;

namespace Lunote.Services.Audio;

/// <summary>
/// 一次播放会话：统一管理音频源、固定容量 PCM 环形缓冲区、后台解码器和声卡设备。
///
/// 数据流：<see cref="AudioSource"/> → 解码线程（<see cref="AudioDecoder"/>）→
/// <see cref="PcmRingBuffer"/> → 声卡回调（<see cref="AudioPlayer"/>）。
/// 原始音频只存在磁盘（在线流写临时文件 / 本地文件直接随机读），托管内存里只保留
/// 固定时长的解码后 PCM，不随歌曲长度增长。
/// </summary>
public sealed class PlaybackSession : IDisposable, IAsyncDisposable
{
    private readonly AudioSource _source;
    private readonly PcmRingBuffer _ring;
    private readonly AudioDecoder _decoder;
    private readonly AudioPlayer _player;
    private readonly CancellationTokenSource _cts;
    private readonly AudioBufferConfig _config;
    private readonly SemaphoreSlim _seekGate = new(1, 1);

    private int _disposed;
    private int _seeking;
    private volatile bool _isPlaying;

    private PlaybackSession(
        AudioSource source,
        PcmRingBuffer ring,
        AudioDecoder decoder,
        AudioPlayer player,
        CancellationTokenSource cts,
        AudioBufferConfig config)
    {
        _source = source;
        _ring = ring;
        _decoder = decoder;
        _player = player;
        _cts = cts;
        _config = config;
    }

    public AudioPlayer Player => _player;

    public AudioSource Source => _source;

    public AudioDecoder Decoder => _decoder;

    public PcmRingBuffer Ring => _ring;

    public bool IsPlaying => _isPlaying;

    public double PositionMs => _player.PositionMs;

    /// <summary>总时长（毫秒），解码器初始化时缓存；拿不到时为 0。</summary>
    public double DurationMs => _player.DurationMs;

    /// <summary>解码或下载层报的错（连接中断、格式不支持等）；没有错误时为 null。</summary>
    public string? Error => _decoder.Error ?? _source.Error;

    /// <summary>服务器声明的总字节数，用来判断是不是被提前掐断。</summary>
    public long? TotalBytes => _source.Length;

    public long ReceivedBytes => _source.DownloadedBytes;

    public bool Ended => _player.Ended
                         || (_source.Ended && _player.PositionMs <= 0 && _source.DownloadedBytes == 0);

    /// <summary>当前播放状态。</summary>
    public PlaybackState State
    {
        get
        {
            if (Error is not null)
                return PlaybackState.Failed;
            if (_player.Ended)
                return PlaybackState.Ended;
            if (!_isPlaying)
                return PlaybackState.Paused;
            if (!_decoder.IsInitialized)
                return PlaybackState.Decoding;
            if (!_decoder.Completed && _ring.Available < _config.LowWaterSamples)
                return PlaybackState.Buffering;
            return PlaybackState.Playing;
        }
    }

    /// <summary>打开一个在线流并开始播放。</summary>
    /// <param name="cacheKey">
    /// 磁盘缓存键（见 <see cref="CacheStore.AudioKey"/>）。给了就在下载收全后
    /// 原子重命名进磁盘缓存，下次同一首歌直接读本地文件。
    /// </param>
    /// <param name="cacheExtension">缓存文件扩展名，取接口给的格式（flac / mp3 / m4a）。</param>
    public static Task<PlaybackSession> StartAsync(
        string url,
        string? cacheKey = null,
        string? cacheExtension = null,
        bool nullDevice = false,
        CancellationToken ct = default,
        AudioBufferConfig? bufferConfig = null)
    {
        return StartCoreAsync(
            token => new DiskAudioSource(url, cacheKey, cacheExtension, token),
            nullDevice,
            bufferConfig ?? AudioBufferConfig.Default,
            ct);
    }

    /// <summary>
    /// 打开一个本地音频文件并开始播放。和在线流走同一套解码 / 环形缓冲 / 设备链路，
    /// 只是 <see cref="AudioSource"/> 换成本地文件随机读。
    /// </summary>
    public static Task<PlaybackSession> StartLocalAsync(
        string path,
        bool nullDevice = false,
        CancellationToken ct = default,
        AudioBufferConfig? bufferConfig = null)
    {
        return StartCoreAsync(
            _ => new LocalAudioSource(path),
            nullDevice,
            bufferConfig ?? AudioBufferConfig.Default,
            ct);
    }

    private static async Task<PlaybackSession> StartCoreAsync(
        Func<CancellationToken, AudioSource> sourceFactory,
        bool nullDevice,
        AudioBufferConfig config,
        CancellationToken ct)
    {
        config.Validate();

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        AudioSource? source = null;
        AudioDecoder? decoder = null;
        AudioPlayer? player = null;

        try
        {
            source = sourceFactory(cts.Token);

            if (source is DiskAudioSource disk)
                disk.Start();

            var ring = new PcmRingBuffer(config.CapacitySamples);
            decoder = new AudioDecoder(source, ring, config, cts.Token);
            decoder.Start();

            // 解码器初始化要读到文件头（网络流需要先下到开头一段），给 10 秒兜底。
            await decoder.WaitReadyAsync(TimeSpan.FromSeconds(10), cts.Token).ConfigureAwait(false);

            if (decoder.Failed)
                throw new QQMusicPlaybackException(decoder.Error ?? source.Error ?? "音频流初始化失败");

            // 先攒到低水位再开声卡，避免解码器刚启动就贴着空缓冲等数据。
            var buffered = await decoder
                .WaitBufferedAsync(config.LowWaterSamples, TimeSpan.FromSeconds(10), cts.Token)
                .ConfigureAwait(false);

            if (!buffered)
                throw new QQMusicPlaybackException(source.Error ?? "音频流初始化超时");

            if (decoder.Failed)
                throw new QQMusicPlaybackException(decoder.Error ?? source.Error ?? "音频解码失败");

            if (ring.Available == 0 && decoder.Completed)
                throw new QQMusicPlaybackException(source.Error ?? "音频流为空");

            player = AudioPlayer.Open(decoder, ring, nullDevice);
            player.Play();

            var session = new PlaybackSession(source, ring, decoder, player, cts, config);
            session._isPlaying = true;
            return session;
        }
        catch (Exception ex)
        {
            await RollbackAsync(player, decoder, source, cts).ConfigureAwait(false);

            if (ex is OperationCanceledException or QQMusicPlaybackException)
                throw;

            if (ex is TimeoutException)
                throw new QQMusicPlaybackException(source?.Error ?? "音频流初始化超时");

            throw new QQMusicPlaybackException(source?.Error ?? ex.Message);
        }
    }

    /// <summary>初始化失败时按「设备 → 解码线程 → 下载线程 → CTS」的顺序回滚，任何一步失败都不影响后面几步。</summary>
    private static async Task RollbackAsync(
        AudioPlayer? player,
        AudioDecoder? decoder,
        AudioSource? source,
        CancellationTokenSource cts)
    {
        try { cts.Cancel(); } catch (Exception) { }
        try { source?.Interrupt(); } catch (Exception) { }

        if (player is not null)
        {
            try { player.Dispose(); } catch (Exception) { }
        }

        if (decoder is not null)
        {
            try { await decoder.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        }

        if (source is not null)
        {
            try { await source.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        }

        try { cts.Dispose(); } catch (Exception) { }
    }

    public void TogglePlay()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        // 定位期间设备已暂停、缓冲正在清空 / 重填，这时恢复设备会打乱环形缓冲区。
        if (Volatile.Read(ref _seeking) != 0)
            return;

        if (_isPlaying)
        {
            // 暂停时停设备：不再消费 PCM；下载和后台解码仍会继续把缓冲区补到高水位后停下。
            _player.Pause();
            _isPlaying = false;
            return;
        }

        // 恢复前检查缓冲区：暂停期间通常已经被解码线程补满；如果不足（例如之前断流），
        // 先等解码线程补一点再开设备，最多等 1 秒，避免界面卡死。
        if (!_decoder.Finished && _ring.Available < _config.LowWaterSamples)
        {
            var deadline = Environment.TickCount64 + 1000;
            while (Environment.TickCount64 < deadline
                   && !_decoder.Finished
                   && _ring.Available < _config.LowWaterSamples
                   && Volatile.Read(ref _disposed) == 0)
            {
                Thread.Sleep(5);
            }
        }

        _player.Play();
        _isPlaying = true;
    }

    /// <summary>
    /// 跳到指定时间点。
    ///
    /// 依次：暂停设备消费 → 等解码线程执行定位（内部会先打断可能阻塞的读取）→
    /// 清空旧位置的 PCM 缓冲 → <c>ma_decoder_seek_to_pcm_frame</c> → 重新预缓冲 →
    /// 根据原来的播放状态决定是否恢复设备。
    /// </summary>
    public async Task<bool> SeekAsync(double positionMs)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;

        // 先排队再决定暂停 / 恢复：并发 Seek 时必须逐个完整执行，
        // 否则后来的请求会在设备已恢复播放时清空环形缓冲区，破坏 SPSC 前提。
        await _seekGate.WaitAsync().ConfigureAwait(false);
        var ok = false;
        var wasPlaying = false;

        try
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;

            Volatile.Write(ref _seeking, 1);
            wasPlaying = _isPlaying;
            if (wasPlaying)
            {
                _player.Pause();
                _isPlaying = false;
            }

            var outcome = await _decoder.SeekAsync(positionMs, _cts.Token).ConfigureAwait(false);
            if (outcome.Success)
            {
                _player.SetPositionFrame(outcome.Frame);
                ok = true;

                // 定位后重新预缓冲；解码已经结束（例如跳到曲尾附近）也直接返回。
                await _decoder
                    .WaitBufferedAsync(_config.LowWaterSamples, TimeSpan.FromSeconds(5), _cts.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            ok = false;
        }
        catch (ObjectDisposedException)
        {
            ok = false;
        }
        finally
        {
            // 定位失败也要接着放：位置没变，设备不能一直停着，
            // 否则界面显示在播、实际没声。
            if (wasPlaying && Volatile.Read(ref _disposed) == 0)
            {
                _player.Play();
                _isPlaying = true;
            }

            Volatile.Write(ref _seeking, 0);
            _seekGate.Release();
        }

        return ok;
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>
    /// 释放顺序：停设备（等待回调退出）→ 取消并等待解码线程退出、释放 Decoder →
    /// 取消并等待下载线程退出、关闭文件句柄、清理临时文件。重复调用安全。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _cts.Cancel(); } catch (Exception) { }
        try { _source.Interrupt(); } catch (Exception) { }

        // 1) 先停设备并释放原生 Device / Context，保证之后没有回调再读环形缓冲区。
        try { _player.Dispose(); } catch (Exception) { }

        // 2) 再等解码线程真正退出并释放原生 Decoder。
        try { await _decoder.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }

        // 3) 最后取消下载、等下载线程退出、关闭文件句柄并清理临时文件。
        try { await _source.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }

        try { _cts.Dispose(); } catch (Exception) { }
    }
}

public sealed class QQMusicPlaybackException(string message) : Exception(message);
