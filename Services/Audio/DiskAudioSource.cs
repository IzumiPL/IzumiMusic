using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace Lunote.Services.Audio;

/// <summary>
/// 在线音频源：下载线程按 64KB 分块把 HTTP 响应写进临时文件，解码线程按绝对偏移随机读取。
///
/// 原始音频数据只落在磁盘上，不整首驻留托管内存：
/// <list type="bullet">
/// <item>下载线程只通过 <see cref="RandomAccess.WriteAsync"/> 写文件，不碰读指针；</item>
/// <item>解码线程只通过 <see cref="RandomAccess.Read"/> 读已经下载完的区域，不共享文件位置；</item>
/// <item>尚未下载到的区域由读取方等待「已下载长度」推进，断流后用 Range 续传；</item>
/// <item>启用缓存且收全后，临时文件原子重命名为正式缓存文件，不再做整曲内存拷贝。</item>
/// </list>
/// </summary>
public sealed class DiskAudioSource : AudioSource
{
    private const int ChunkSize = 64 << 10;
    private const int MaxRangeAttempts = 5;

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        // 媒体流直连。QQ 音乐的 CDN 对经过代理的请求会返回 403，
        // 所以这里不吃 HTTP_PROXY；需要走代理的环境可以自行打开。
        UseProxy = false,
    })
    {
        // 流式下载没有整体超时，靠 CancellationToken 控制生命周期。
        Timeout = Timeout.InfiniteTimeSpan,
    };

    /// <summary>
    /// 测试用：收满这么多字节后模拟一次「服务器关掉连接」。
    /// 0 表示关闭。用来验证断流后的 Range 续传，不参与正常播放。
    /// </summary>
    public static long SimulateDropAfter { get; set; }

    private static int s_cleanupStarted;

    private readonly string _url;
    private readonly AudioCacheSlot? _slot;
    private readonly string _tempPath;
    private readonly CancellationTokenSource _cts;
    private readonly object _gate = new();

    private FileStream? _readStream;
    private FileStream? _writeStream;
    private FileStream? _asyncReadStream;

    /// <summary>已连续下载好的字节数（单调不减，Range 续传重下时也不会回退）。</summary>
    private long _downloaded;

    /// <summary>顺序读指针（绝对字节偏移），只由解码线程读写。</summary>
    private long _position;

    /// <summary>服务器声明的总长度；未知时为 -1。</summary>
    private long _contentLength = -1;

    private bool _ended;
    private bool _completed;
    private string? _error;
    private int _disposed;
    private volatile bool _interrupted;
    private int _committed;

    private readonly byte[] _sniff = new byte[8];
    private int _sniffed;

    private int _started;
    private Task? _pump;

    public DiskAudioSource(string url, string? cacheKey = null, string? cacheExtension = null,
        CancellationToken ct = default)
    {
        _url = url;
        EnsureStaleCleanupStarted();

        var extension = cacheExtension is { Length: > 0 }
            ? (cacheExtension.StartsWith('.') ? cacheExtension : "." + cacheExtension)
            : ".bin";

        _slot = cacheKey is null ? null : CacheStore.TryReserveAudio(cacheKey, extension);
        if (_slot is { } slot)
        {
            _tempPath = slot.TempPath;
        }
        else
        {
            var folder = Path.Combine(Path.GetTempPath(), "Lunote", "audio");
            Directory.CreateDirectory(folder);
            _tempPath = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        try
        {
            // 写句柄（异步）+ 读句柄（同步）分开：下载与解码各自按偏移操作，不抢文件位置。
            _writeStream = new FileStream(
                _tempPath, FileMode.Create, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete, ChunkSize, FileOptions.Asynchronous);
            _readStream = new FileStream(
                _tempPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, ChunkSize, FileOptions.None);
        }
        catch
        {
            _writeStream?.Dispose();
            _readStream?.Dispose();
            _cts.Dispose();
            TryDelete(_tempPath);
            throw;
        }
    }

    public override bool IsLocal => false;

    public override long? Length
    {
        get
        {
            var length = Interlocked.Read(ref _contentLength);
            return length >= 0 ? length : null;
        }
    }

    public override long DownloadedBytes => Interlocked.Read(ref _downloaded);

    public override long Position => Interlocked.Read(ref _position);

    public override bool Ended
    {
        get { lock (_gate) return _ended; }
    }

    public override string? Error
    {
        get { lock (_gate) return _error; }
    }

    /// <summary>下载收全并成功提交到磁盘缓存。</summary>
    public bool Committed => Volatile.Read(ref _committed) != 0;

    /// <summary>下载全流程结束（收全 / 失败 / 取消）。</summary>
    public bool Completed
    {
        get { lock (_gate) return _completed; }
    }

    /// <summary>当前临时文件路径（测试与排查用）。</summary>
    internal string TempPath => _tempPath;

    /// <summary>缓冲里最前面的几个字节，排查「解码器说不是音频文件」时用。</summary>
    public string Sniff
    {
        get
        {
            lock (_gate)
            {
                return _sniffed == 0 ? "(无数据)" : Convert.ToHexString(_sniff, 0, _sniffed);
            }
        }
    }

    /// <summary>开始下载（幂等）。返回的任务在收全、失败或取消时完成。</summary>
    public Task Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (Interlocked.Exchange(ref _started, 1) != 0)
            return _pump ?? Task.CompletedTask;

        _pump = Task.Run(() => PumpAsync(_cts.Token), CancellationToken.None);
        return _pump;
    }

    private async Task PumpAsync(CancellationToken ct)
    {
        try
        {
            var buffer = new byte[ChunkSize];
            long offset = 0;
            var attempts = 0;

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                using var request = new HttpRequestMessage(HttpMethod.Get, _url);
                request.Headers.TryAddWithoutValidation("User-Agent", "QQMusic 14090008(android 10)");
                request.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/");
                if (offset > 0)
                    request.Headers.Range = new RangeHeaderValue(offset, null);

                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                var partial = response.StatusCode == HttpStatusCode.PartialContent;

                if (partial)
                {
                    var range = response.Content.Headers.ContentRange;

                    // 续传要求服务器从我们中断的位置开始返回，起点不对就当成错误，别把错位数据拼进去。
                    if (offset > 0 && range?.From is { } from && from != offset)
                        throw new IOException($"服务器返回的续传起点不一致：请求 {offset}，返回 {from}");

                    if (range?.Length is { } rangeTotal && rangeTotal > 0)
                        SetLength(rangeTotal);
                    else if (response.Content.Headers.ContentLength is { } remaining && remaining > 0)
                        SetLength((offset > 0 ? offset : range?.From ?? 0) + remaining);
                }
                else
                {
                    // 服务器忽略了 Range 返回完整内容：从头覆盖重写，不追加、不重复写同一段。
                    offset = 0;
                    if (response.Content.Headers.ContentLength is { } full && full > 0)
                        SetLength(full);
                }

                await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

                int n;
                while ((n = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    ct.ThrowIfCancellationRequested();

                    var start = offset;
                    await RandomAccess.WriteAsync(_writeStream!.SafeFileHandle, buffer.AsMemory(0, n), start, ct)
                        .ConfigureAwait(false);
                    offset += n;
                    PublishProgress(offset, buffer, n, start);

                    // 测试钩子：假装连接被服务器掐断，交给下面的 Range 续传接上。
                    if (SimulateDropAfter > 0 && offset >= SimulateDropAfter)
                    {
                        SimulateDropAfter = 0;
                        Console.WriteLine($"      [模拟] 连接在 {offset} 字节处断开");
                        break;
                    }
                }

                var total = Length;
                if (total is null || offset >= total)
                    break;

                if (++attempts > MaxRangeAttempts)
                    throw new IOException($"连接中断，只收到 {offset}/{total} 字节");

                await Task.Delay(250 * attempts, ct).ConfigureAwait(false);
            }

            await CommitIfCompleteAsync(offset).ConfigureAwait(false);

            lock (_gate)
                _completed = true;
        }
        catch (OperationCanceledException)
        {
            // 主动取消 / 停止，不算错误。
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _error = ex.Message;
                Monitor.PulseAll(_gate);
            }
        }
        finally
        {
            lock (_gate)
            {
                _ended = true;
                Monitor.PulseAll(_gate);
            }
        }
    }

    private void SetLength(long length)
    {
        if (length <= 0)
            return;

        lock (_gate)
        {
            if (_contentLength < length)
                Interlocked.Exchange(ref _contentLength, length);
        }
    }

    private void PublishProgress(long offset, byte[] chunk, int count, long startOffset)
    {
        lock (_gate)
        {
            var current = Interlocked.Read(ref _downloaded);
            if (offset > current)
                Interlocked.Exchange(ref _downloaded, offset);

            if (startOffset == 0 && _sniffed < _sniff.Length)
            {
                var take = Math.Min(_sniff.Length - _sniffed, count);
                chunk.AsSpan(0, take).CopyTo(_sniff.AsSpan(_sniffed));
                _sniffed += take;
            }

            Monitor.PulseAll(_gate);
        }
    }

    private async Task CommitIfCompleteAsync(long offset)
    {
        if (_slot is not { } slot)
            return;

        var total = Length;
        if (total is null || offset < total)
            return;

        try
        {
            await _writeStream!.FlushAsync().ConfigureAwait(false);
            _writeStream.Flush(flushToDisk: true);

            if (!CacheStore.CommitAudio(slot))
                return;

            Interlocked.Exchange(ref _committed, 1);

            // 提交后顺手按上限淘汰；后台跑，不挡住下载收尾。
            _ = CacheStore.TrimAsync();
        }
        catch (Exception)
        {
            // 缓存提交失败只是下次重新下，不该影响正在播放的会话。
        }
    }

    public override int Read(Span<byte> destination)
    {
        if (destination.IsEmpty || Volatile.Read(ref _disposed) != 0 || _interrupted)
            return 0;

        long available;
        lock (_gate)
        {
            while (true)
            {
                if (_interrupted || Volatile.Read(ref _disposed) != 0)
                    return 0;

                available = Interlocked.Read(ref _downloaded);
                var positionNow = Interlocked.Read(ref _position);
                if (positionNow < available)
                    break;

                if (_ended)
                    return 0;

                Monitor.Wait(_gate, 100);
            }
        }

        var position = Interlocked.Read(ref _position);
        var want = (int)Math.Min(destination.Length, available - position);
        if (want <= 0)
            return 0;

        int read;
        try
        {
            read = RandomAccess.Read(_readStream!.SafeFileHandle, destination[..want], position);
        }
        catch (Exception)
        {
            return 0;
        }

        if (read > 0)
            Interlocked.Add(ref _position, read);

        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct = default)
    {
        if (destination.IsEmpty)
            return 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (_interrupted || Volatile.Read(ref _disposed) != 0)
                return 0;

            long available;
            bool ended;
            lock (_gate)
            {
                available = Interlocked.Read(ref _downloaded);
                ended = _ended;
            }

            var position = Interlocked.Read(ref _position);
            if (position < available)
            {
                var want = (int)Math.Min(destination.Length, available - position);
                FileStream? stream;
                try
                {
                    stream = GetAsyncReadStream();
                }
                catch (Exception)
                {
                    return 0;
                }

                if (stream is null)
                    return 0;

                int read;
                try
                {
                    read = await RandomAccess.ReadAsync(stream.SafeFileHandle, destination[..want], position, ct)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    return 0;
                }

                if (read > 0)
                    Interlocked.Add(ref _position, read);

                return read;
            }

            if (ended)
                return 0;

            await Task.Delay(10, ct).ConfigureAwait(false);
        }
    }

    private FileStream? GetAsyncReadStream()
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return null;

            if (_asyncReadStream is null)
            {
                _asyncReadStream = new FileStream(
                    _tempPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, ChunkSize, FileOptions.Asynchronous);
            }

            return _asyncReadStream;
        }
    }

    public override int ReadAt(long offset, Span<byte> destination)
    {
        if (destination.IsEmpty || offset < 0 || Volatile.Read(ref _disposed) != 0)
            return 0;

        long available;
        lock (_gate)
            available = Interlocked.Read(ref _downloaded);

        if (offset >= available)
            return 0;

        var want = (int)Math.Min(destination.Length, available - offset);
        try
        {
            return RandomAccess.Read(_readStream!.SafeFileHandle, destination[..want], offset);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    public override bool Seek(long offset)
    {
        if (Volatile.Read(ref _disposed) != 0 || offset < 0)
            return false;

        if (Length is { } length && offset > length)
            return false;

        Interlocked.Exchange(ref _position, offset);
        return true;
    }

    public override void Interrupt()
    {
        _interrupted = true;
        lock (_gate)
            Monitor.PulseAll(_gate);
    }

    public override void ResumeReads() => _interrupted = false;

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _interrupted = true;
        lock (_gate)
            Monitor.PulseAll(_gate);

        _cts.Cancel();

        var pump = _pump;
        if (pump is not null)
        {
            try { await pump.ConfigureAwait(false); } catch (Exception) { }
        }

        FileStream? write;
        FileStream? read;
        FileStream? asyncRead;
        lock (_gate)
        {
            write = _writeStream;
            read = _readStream;
            asyncRead = _asyncReadStream;
            _writeStream = null;
            _readStream = null;
            _asyncReadStream = null;
        }

        try { if (write is not null) await write.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        try { if (read is not null) await read.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        try { if (asyncRead is not null) await asyncRead.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }

        _cts.Dispose();

        // 已经提交进缓存的正式文件保留；临时文件（失败 / 取消 / 未启用缓存）删掉。
        if (Volatile.Read(ref _committed) == 0)
            TryDelete(_tempPath);

        lock (_gate)
        {
            _ended = true;
            Monitor.PulseAll(_gate);
        }
    }

    // ---------------------------------------------------------------- 残留临时文件清理

    private static void EnsureStaleCleanupStarted()
    {
        if (Interlocked.Exchange(ref s_cleanupStarted, 1) != 0)
            return;

        _ = Task.Run(() =>
        {
            try
            {
                CacheStore.CleanupStaleTemps(TimeSpan.FromHours(1));
            }
            catch (Exception)
            {
                // 清理失败不影响正常播放。
            }

            try
            {
                var folder = Path.Combine(Path.GetTempPath(), "Lunote", "audio");
                if (!Directory.Exists(folder))
                    return;

                var cutoff = DateTime.UtcNow - TimeSpan.FromDays(1);
                foreach (var file in Directory.EnumerateFiles(folder, "*.tmp"))
                {
                    try
                    {
                        if (new FileInfo(file).LastWriteTimeUtc < cutoff)
                            File.Delete(file);
                    }
                    catch (Exception)
                    {
                        // 正在使用，留给下次。
                    }
                }
            }
            catch (Exception)
            {
                // 同上。
            }
        });
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception)
        {
            // 删不掉只是多占一点临时空间，下次清理会带走。
        }
    }
}
