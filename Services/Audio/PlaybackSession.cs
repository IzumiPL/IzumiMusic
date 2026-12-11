using System;
using System.Threading;
using System.Threading.Tasks;

namespace IzumiMusic.Services.Audio;

/// <summary>
/// 一次播放会话：一个下载缓冲 + 一个播放器。
///
/// 播放前先等一小段预缓冲，避免解码器刚启动就断粮——
/// <c>ma_decoder_init</c> 需要读到开头几个字节才能认出格式。
/// </summary>
public sealed class PlaybackSession : IDisposable
{
    /// <summary>开声卡之前至少要有的字节数：够解码器识别格式并解出几百毫秒。</summary>
    private const int PrebufferBytes = 64 << 10;

    private readonly StreamBuffer _buffer;

    private PlaybackSession(StreamBuffer buffer, AudioPlayer player)
    {
        _buffer = buffer;
        Player = player;
    }

    public AudioPlayer Player { get; }

    public bool IsPlaying { get; private set; }

    public double PositionMs => Player.PositionMs;

    /// <summary>下载层报的错（连接中断、被拒绝等）。</summary>
    public string? Error => _buffer.Error;

    /// <summary>服务器声明的总字节数，用来判断是不是被提前掐断。</summary>
    public long? TotalBytes => _buffer.ContentLength;

    public long ReceivedBytes => _buffer.ReceivedBytes;

    public bool Ended => Player.Ended || _buffer.Ended && Player.PositionMs <= 0 && _buffer.ReceivedBytes == 0;

    /// <summary>打开一个流并开始播放。</summary>
    /// <param name="cacheKey">
    /// 磁盘缓存键（见 <see cref="CacheStore.AudioKey"/>）。给了就把收全的音频存下来，
    /// 下次同一首歌直接读本地文件。
    /// </param>
    /// <param name="cacheExtension">缓存文件扩展名，取接口给的格式（flac / mp3 / m4a）。</param>
    public static async Task<PlaybackSession> StartAsync(string url, string? cacheKey = null,
        string? cacheExtension = null, bool nullDevice = false, CancellationToken ct = default)
    {
        var buffer = new StreamBuffer();
        try
        {
            _ = buffer.StartAsync(url, cacheKey, cacheExtension, ct);

            if (!await buffer.WaitForAsync(PrebufferBytes, TimeSpan.FromSeconds(10), ct))
                throw new QQMusicPlaybackException(buffer.Error ?? "音频流初始化超时");

            var player = AudioPlayer.Open(buffer, nullDevice);
            player.Play();
            return new PlaybackSession(buffer, player) { IsPlaying = true };
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 打开一个本地音频文件并开始播放。
    ///
    /// 和 <see cref="StartAsync"/> 唯一的区别是字节来源：本地文件不下载，
    /// 但同样先填一块预缓冲再开声卡——省得解码器刚启动就贴着空缓冲等磁盘。
    /// </summary>
    public static async Task<PlaybackSession> StartLocalAsync(
        string path, bool nullDevice = false, CancellationToken ct = default)
    {
        var buffer = new StreamBuffer();
        try
        {
            _ = buffer.StartLocalAsync(path, ct);

            if (!await buffer.WaitForAsync(PrebufferBytes, TimeSpan.FromSeconds(10), ct))
                throw new QQMusicPlaybackException(buffer.Error ?? "打不开这个本地文件");

            var player = AudioPlayer.Open(buffer, nullDevice);
            player.Play();
            return new PlaybackSession(buffer, player) { IsPlaying = true };
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    public void TogglePlay()
    {
        if (IsPlaying)
        {
            Player.Pause();
            IsPlaying = false;
        }
        else
        {
            Player.Play();
            IsPlaying = true;
        }
    }

    /// <summary>
    /// 跳到指定时间点。
    ///
    /// 先停设备再定位：解码器要顺着缓冲跳到目标字节，
    /// 音频线程同时还在读的话，两边会抢同一个读指针。
    /// 定位完成后按原来的播放状态决定要不要接着放。
    /// </summary>
    public async Task<bool> SeekAsync(double positionMs)
    {
        var wasPlaying = IsPlaying;

        Player.Pause();
        var ok = false;
        try
        {
            ok = await Task.Run(() => Player.SeekTo(positionMs));
        }
        finally
        {
            // 定位失败也要接着放：位置没变，设备不能一直停着，
            // 否则界面显示在播、实际没声。
            if (wasPlaying)
                Player.Play();
        }

        return ok;
    }

    public void Dispose()
    {
        // 先拆播放器（内部会停设备），再释放缓冲区，避免解码器读到已归还的数组。
        Player.Dispose();
        _buffer.Dispose();
    }
}

public sealed class QQMusicPlaybackException(string message) : Exception(message);
