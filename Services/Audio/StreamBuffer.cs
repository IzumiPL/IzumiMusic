using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace IzumiMusic.Services.Audio;

/// <summary>
/// 边下边播的字节来源：HTTP 边收边往一段可增长的缓冲里写，解码器在音频线程上直接读。
///
/// 这里刻意不再用环形缓冲。环形缓冲只能保留最近读过的有限一段，
/// 于是「拖回前面重听」根本做不到（那段早被覆盖了）。改成整首留在内存之后，
/// 任意位置的定位都成立：已下载过的直接改读指针，没下载到的才顺着往前读。
/// 单曲体积最多几十兆，换来的可随意拖动是完全值得的。
/// </summary>
public sealed class StreamBuffer : IDisposable
{
    /// <summary>
    /// 未读数据的上限。正常一首歌远小于它，只在异常大的流上起兜底作用：
    /// 真撞到了就暂停下载，等解码器消费，内存不会无限涨。
    /// </summary>
    private const int MaxBufferedBytes = 512 << 20;

    private readonly object _gate = new();

    /// <summary>已收到的字节；索引 0.._length 始终有效。</summary>
    private byte[] _data = new byte[256 << 10];

    /// <summary>已收到的总长度（= 可读区间的右端）。</summary>
    private int _length;

    /// <summary>解码器读到的绝对位置。和 _length 之间的部分就是「已缓冲未消费」。</summary>
    private long _consumed;

    private bool _ended;
    private string? _error;
    private CancellationTokenSource? _cts;
    private Task? _pump;

    /// <summary>这条流的磁盘缓存键。null 表示不缓存（本地文件、或者调用方没给）。</summary>
    private string? _cacheKey;

    /// <summary>缓存文件的扩展名。解码器靠嗅探认格式，扩展名只是为了让人看得懂。</summary>
    private string _cacheExtension = ".bin";

    /// <summary>已收到的总字节数，用于判断是否需要补齐预缓冲。</summary>
    public long ReceivedBytes { get; private set; }

    /// <summary>
    /// 已经交给解码器的总字节数。
    ///
    /// 它同时是解码器眼里的「当前位置」：flac 初始化时要跳过封面等 metadata 块，
    /// miniaudio 会用 seek 告诉我们跳到哪，这个值就是计算的基准点。
    /// </summary>
    public long ConsumedBytes
    {
        get { lock (_gate) return _consumed; }
    }

    /// <summary>服务器声明的总长度（拿不到就是 null）。</summary>
    public long? ContentLength { get; private set; }

    /// <summary>缓冲里最前面的几个字节，排查「解码器说不是音频文件」时用。</summary>
    public string Sniff
    {
        get
        {
            lock (_gate)
            {
                return _length == 0
                    ? "(无数据)"
                    : Convert.ToHexString(_data, 0, Math.Min(_sniffed, _length));
            }
        }
    }

    private readonly byte[] _sniff = new byte[8];
    private int _sniffed;

    /// <summary>
    /// 测试用：收满这么多字节后模拟一次「服务器关掉连接」。
    /// 0 表示关闭。用来验证断流后的 Range 续传，不参与正常播放。
    /// </summary>
    public static long SimulateDropAfter { get; set; }

    public bool Ended
    {
        get { lock (_gate) return _ended; }
    }

    public string? Error
    {
        get { lock (_gate) return _error; }
    }

    /// <summary>
    /// 开始下载。返回的任务在下载结束（或失败/取消）时完成。
    ///
    /// <paramref name="cacheKey"/> 非空时，收全的音频会顺手落进磁盘缓存
    /// （见 <see cref="CacheStore"/>）。只存收全的：断流、被掐断的半截文件
    /// 存下来只会让下次播放直接失败，还不如重下。
    /// </summary>
    public Task StartAsync(string url, string? cacheKey = null, string? cacheExtension = null,
        CancellationToken ct = default)
    {
        _cacheKey = cacheKey;
        if (cacheExtension is { Length: > 0 })
            _cacheExtension = cacheExtension.StartsWith('.') ? cacheExtension : "." + cacheExtension;

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _pump = Task.Run(() => PumpAsync(url, _cts.Token), CancellationToken.None);
        return _pump;
    }

    /// <summary>
    /// 本地文件：不联网，按块读进同一块缓冲。
    ///
    /// 走同一条路的好处是解码、定位、进度全都不用分叉——
    /// 对解码器来说「字节从哪来」是无所谓的，它只认一只能读能 seek 的源。
    /// </summary>
    public Task StartLocalAsync(string path, CancellationToken ct = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _pump = Task.Run(() => PumpFileAsync(path, _cts.Token), CancellationToken.None);
        return _pump;
    }

    private async Task PumpFileAsync(string path, CancellationToken ct)
    {
        try
        {
            await using var file = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 << 10, useAsync: true);

            ContentLength = file.Length;

            var chunk = new byte[64 << 10];
            int n;
            while ((n = await file.ReadAsync(chunk, ct)) > 0)
                Write(chunk.AsSpan(0, n), ct);
        }
        catch (OperationCanceledException)
        {
            // 切歌 / 停止。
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

    private async Task PumpAsync(string url, CancellationToken ct)
    {
        try
        {
            var chunk = new byte[64 << 10];
            var offset = 0L; // 已写入缓冲的字节数，用于 Range 续传
            var attempts = 0;

            while (true)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("User-Agent", "QQMusic 14090008(android 10)");
                req.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/");
                if (offset > 0)
                    req.Headers.Range = new RangeHeaderValue(offset, null);

                using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                res.EnsureSuccessStatusCode();

                // 续传时返回的是剩余长度，只有首次（或整段）才是全长。
                if (res.Content.Headers.ContentLength is { } len && (ContentLength is null || offset == 0))
                    ContentLength = offset + len;

                var partial = res.StatusCode == HttpStatusCode.PartialContent;
                if (offset > 0 && !partial)
                    throw new IOException("服务器不支持 Range 续传，无法从中断处继续");

                await using var body = await res.Content.ReadAsStreamAsync(ct);

                int n;
                while ((n = await body.ReadAsync(chunk, ct)) > 0)
                {
                    Write(chunk.AsSpan(0, n), ct);
                    offset += n;

                    // 测试钩子：假装连接被服务器掐断，交给下面的续传逻辑接上。
                    if (SimulateDropAfter > 0 && offset >= SimulateDropAfter)
                    {
                        SimulateDropAfter = 0;
                        Console.WriteLine($"      [模拟] 连接在 {offset} 字节处断开");
                        break;
                    }
                }

                // 连接被服务器关掉，但内容还没收全：用 Range 续上。
                if (ContentLength is null || offset >= ContentLength)
                    break;

                if (++attempts > 5)
                    throw new IOException($"连接中断，只收到 {offset}/{ContentLength} 字节");

                await Task.Delay(250 * attempts, ct);
            }

            // 收全了才存缓存。放在这里而不是播放结束时：
            // 一首歌通常十几秒就下完了，早存下来下次点开立刻就能本地播。
            if (_cacheKey is not null && ContentLength is not null && offset >= ContentLength)
                SaveToCache();
        }
        catch (OperationCanceledException)
        {
            // 主动停止，不算错误。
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

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        // 媒体流直连。QQ 音乐的 CDN 对经过代理的请求会返回 403，
        // 所以这里不吃 HTTP_PROXY；需要走代理的环境可以自行打开。
        UseProxy = false,
    })
    {
        // 流式下载没有整体超时，靠 CancellationToken 控制生命周期。
        Timeout = System.Threading.Timeout.InfiniteTimeSpan,
    };

    /// <summary>
    /// 把收全的字节拷一份交给缓存。
    ///
    /// 必须先在锁里拷出来：写盘期间解码器还在读同一块缓冲，
    /// 直接拿着 <c>_data</c> 去写会读到被后续扩容换掉的旧数组。
    /// 拷一份最多几十兆、几十毫秒，比卡住音频线程划算。
    /// </summary>
    private void SaveToCache()
    {
        byte[] snapshot;
        lock (_gate)
        {
            if (_length <= 0)
                return;

            snapshot = new byte[_length];
            Array.Copy(_data, snapshot, _length);
        }

        // 后台写，不挡住 pump 收尾（pump 一结束就能让界面认为「流结束了」）。
        _ = CacheStore.SaveAsync(CacheStore.AudioKind, _cacheKey!, snapshot, _cacheExtension);
    }

    private void Write(ReadOnlySpan<byte> data, CancellationToken ct)
    {
        while (!data.IsEmpty)
        {
            int room;
            lock (_gate)
            {
                // 缓冲太满时等解码器消费。正常歌曲碰不到这个上限，
                // 保留它是为了不让一个异常长的流把内存吃光。
                while (_length - _consumed >= MaxBufferedBytes && _error is null)
                {
                    ct.ThrowIfCancellationRequested();
                    Monitor.Wait(_gate, 200);
                }
                if (_error is not null)
                    return;

                room = (int)Math.Min(data.Length, MaxBufferedBytes - (_length - _consumed));
            }

            lock (_gate)
            {
                EnsureCapacity(_length + room);
                data[..room].CopyTo(_data.AsSpan(_length));

                if (_sniffed < _sniff.Length)
                {
                    var take = Math.Min(_sniff.Length - _sniffed, room);
                    _data.AsSpan(_length, take).CopyTo(_sniff.AsSpan(_sniffed));
                    _sniffed += take;
                }

                _length += room;
                ReceivedBytes += room;
                Monitor.PulseAll(_gate);
            }
            data = data[room..];
        }
    }

    /// <summary>按 2 倍增长扩容。调用方必须已经持有 _gate。</summary>
    private void EnsureCapacity(int need)
    {
        if (need <= _data.Length)
            return;

        var size = Math.Max(_data.Length * 2, 1 << 20);
        while (size < need)
            size *= 2;

        Array.Resize(ref _data, size);
    }

    /// <summary>
    /// 读一段给解码器。空且未结束时短暂等待（最多 200ms 一轮），
    /// 返回 0 表示真的没有更多数据了。
    /// </summary>
    public int Read(Span<byte> dst)
    {
        lock (_gate)
        {
            while (_consumed >= _length && !_ended && _error is null)
                Monitor.Wait(_gate, 200);

            if (_consumed >= _length)
                return 0;

            var n = (int)Math.Min(dst.Length, _length - _consumed);
            _data.AsSpan((int)_consumed, n).CopyTo(dst);
            _consumed += n;
            Monitor.PulseAll(_gate);
            return n;
        }
    }

    /// <summary>
    /// 把「解码器当前位置」移到绝对偏移 <paramref name="target"/>。
    ///
    /// 整首都在内存里，所以往回跳是改一下读指针的事；
    /// 往前跳超出已下载范围时，顺着读过去（顺带把没下载的部分等下来）。
    ///
    /// 这个函数同时服务于两件事：flac 初始化跳过封面 metadata，
    /// 以及用户拖动进度条之后的解码器定位。
    /// </summary>
    public bool TrySeekTo(long target)
    {
        if (target < 0)
            return false;

        Span<byte> scratch = stackalloc byte[4096];

        while (true)
        {
            int available;
            lock (_gate)
            {
                available = _length;

                // 已经在缓冲范围内：直接挪指针，连同「已消费」一起对齐。
                if (target <= available)
                {
                    _consumed = target;
                    Monitor.PulseAll(_gate);
                    return true;
                }
            }

            var want = (int)Math.Min(scratch.Length, target - available);
            if (Read(scratch[..want]) == 0)
                return false; // 流已经结束，跳不过去
        }
    }

    /// <summary>等到缓冲里够 <paramref name="bytes"/> 字节再开声卡，避免开头爆音/断续。</summary>
    public async Task<bool> WaitForAsync(int bytes, TimeSpan timeout, CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            lock (_gate)
            {
                if (_length - _consumed >= bytes)
                    return true;

                // 出错或已经结束：有数据还能凑合播，一个字节都没有就是失败，
                // 不能放行去开声卡（否则解码器拿到空数据会报 InvalidFile）。
                if (_error is not null || _ended)
                    return _length - _consumed > 0;
            }
            await Task.Delay(20, ct);
        }
        return true;
    }

    public void Dispose()
    {
        _cts?.Cancel();
        try { _pump?.Wait(TimeSpan.FromSeconds(2)); } catch { /* 停止时的竞态忽略 */ }
        _cts?.Dispose();

        lock (_gate)
        {
            _data = [];
            _length = 0;
            _consumed = 0;
        }
    }
}
