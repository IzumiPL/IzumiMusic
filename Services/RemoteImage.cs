using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;

namespace IzumiMusic.Services;

/// <summary>
/// 远程图片（歌单封面、账号头像）的下载与缓存。
///
/// 列表滚动时同一张封面可能被请求多次，所以按 URL 做 in-flight 合并：
/// 同一个地址并发只发一次请求，其余等同一份结果。
/// 失败也缓存成 null，避免每次滚动都重试一遍坏地址。
///
/// 缓存键带上了目标宽度：一行 36px 的封面没必要留一张 500×500 的位图在内存里，
/// 167 首无损封面按原尺寸解下来能吃掉上百兆。解码时就按 <paramref name="width"/> 缩放
/// （<see cref="Bitmap.DecodeToWidth"/>），位图进内存之前就已经是小图了。
///
/// 缓存本身是有上限的（见 <see cref="BudgetBytes"/>）：滚动、翻页、换页会不断产生新封面，
/// 只增不减的字典最后会把整个曲库的封面都留在内存里。这里按「最近最少使用」淘汰，
/// 淘汰时只把引用从字典里摘掉，**不 Dispose**——界面上的 Image 可能还在显示它，
/// 主动释放会让正在显示的行变成空白甚至抛异常。摘掉引用之后，
/// 等界面不再持有它，GC 会连同 Skia 那边的非托管位图一起回收。
///
/// 除了「装不下」，还有「用不着」：预算没满时，一张一小时前滚动时瞥过一眼的封面
/// 也会一直躺在里面。所以每条记录带一个最后使用时间，<see cref="TrimIdle"/> 会把
/// 闲置太久的摘掉（由 <see cref="IdleRelease"/> 定期调）；再需要时按 URL 重新取——
/// 磁盘缓存还在，多半连网络都不用走。
/// </summary>
public static class RemoteImage
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    })
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    /// <summary>缓存总预算。一张 264×264 的封面约 280KB，64MB 能放两百多张，
    /// 比一屏（十几张封面）多得多，来回切页时命中率仍然够高。</summary>
    private const long BudgetBytes = 64L << 20;

    /// <summary>条目数上限，兜住「一堆 8×8 的小图也占不了多少字节」这种情况。</summary>
    private const int MaxEntries = 800;

    /// <summary>一条缓存记录：位图、估算字节数、最后一次命中的序号与墙钟时间。</summary>
    private sealed class Entry(Bitmap? bitmap, long bytes, long stamp)
    {
        public Bitmap? Bitmap { get; } = bitmap;

        public long Bytes { get; } = bytes;

        /// <summary>LRU 的先后次序（单调递增，比时间戳便宜）。</summary>
        public long Stamp { get; set; } = stamp;

        /// <summary>
        /// 最后一次被取用的时间。顺序淘汰看 <see cref="Stamp"/>，
        /// 「闲置太久就放掉」看这个——两者的语义不一样：
        /// 一张图可能排得不算最旧，但确实已经十分钟没人要了。
        /// </summary>
        public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;
    }

    private static readonly object Gate = new();

    /// <summary>已完成（含失败）的图片。Bitmap 可以直接跨线程用。</summary>
    private static readonly Dictionary<string, Entry> Done = new(StringComparer.Ordinal);

    /// <summary>正在下载的图片，用于合并并发请求。</summary>
    private static readonly ConcurrentDictionary<string, Task<Bitmap?>> Running = new(StringComparer.Ordinal);

    private static long _stamp;
    private static long _trackedBytes;

    /// <summary>列表行封面：36 逻辑像素，按 2 倍屏解码到 72。</summary>
    public const int RowWidth = 72;

    /// <summary>歌单封面：侧栏 20px、歌单页抬头 188px，取一份 200 就够两边用。</summary>
    public const int PlaylistWidth = 200;

    /// <summary>账号头像：侧栏 32px、设置页 34px。</summary>
    public const int AvatarWidth = 72;

    /// <summary>播放条封面：54px，按 2 倍屏解到 108。</summary>
    public const int NowPlayingWidth = 108;

    /// <summary>歌词页大封面：卡片 330px，2 倍屏要 660，取 720 留点余量。</summary>
    public const int LyricsWidth = 720;

    /// <summary>首页 / 日推的封面卡片：132px，按 2 倍屏解到 264。</summary>
    public const int CardWidth = 264;

    /// <summary>首页横幅和日推抬头的那张大封面：最高 168px，解到 400 就够清晰了。</summary>
    public const int HeroWidth = 400;

    /// <summary>当前缓存占用的估算字节数, 排查内存时打出来看。</summary>
    public static long TrackedBytes
    {
        get { lock (Gate) return _trackedBytes; }
    }

    /// <summary>缓存预算上限。自检按它判断内存有没有失控。</summary>
    public static long Budget => BudgetBytes;

    public static int Count
    {
        get { lock (Gate) return Done.Count; }
    }

    /// <summary>
    /// 读一张本地图片(用户选的歌单封面这类)。不走网络缓存:
    /// 它只被一个对象持有, 而且用户随时可能换一张。
    /// </summary>
    public static async Task<Bitmap?> LoadLocalAsync(string path, int width)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            // 先读到内存再解码: Bitmap 直接从文件读会把文件锁住, 用户就没法删掉它。
            var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            using var stream = new MemoryStream(bytes);
            return Decode(stream, width);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static Task<Bitmap?> LoadAsync(string? url, CancellationToken ct = default)
        => LoadAsync(url, 0, ct);

    /// <summary>
    /// 取一张图。<paramref name="width"/> 是解码宽度的上限，0 表示按原始尺寸解码。
    /// </summary>
    public static async Task<Bitmap?> LoadAsync(string? url, int width, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        var key = width > 0 ? $"{url}#{width}" : url;
        lock (Gate)
        {
            if (Done.TryGetValue(key, out var cached))
            {
                cached.Stamp = ++_stamp;
                cached.LastUsedUtc = DateTime.UtcNow;
                return cached.Bitmap;
            }
        }

        var task = Running.GetOrAdd(key, _ => DownloadAsync(url, width, key));
        return await task.WaitAsync(ct).ConfigureAwait(false);
    }

    private static async Task<Bitmap?> DownloadAsync(string url, int width, string key)
    {
        try
        {
            // 先看磁盘：封面地址里的 hash 是不变的，第二次启动不该再走一遍网络。
            // 存的是**原始字节**，按宽度解码在内存那层做——同一个 URL 的 72 和 720
            // 共用一份文件，不用为每个尺寸各存一份。
            var cached = await CacheStore.TryReadAsync(CacheStore.ImageKind, url).ConfigureAwait(false);
            if (cached is not null)
            {
                using var buffered = new MemoryStream(cached);
                var fromDisk = Decode(buffered, width);
                Remember(key, fromDisk);
                return fromDisk;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            // 腾讯的图片 CDN 会看 Referer，缺了就是 403。
            request.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/");
            request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");

            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode)
            {
                Remember(key, null);
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync();
            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory);
            memory.Position = 0;

            var bitmap = Decode(memory, width);
            Remember(key, bitmap);

            // 落盘不挡首屏：图已经能画了，写文件交给后台。
            var bytes = memory.ToArray();
            _ = CacheStore.SaveAsync(CacheStore.ImageKind, url, bytes, ".img");

            return bitmap;
        }
        catch (Exception)
        {
            Remember(key, null);
            return null;
        }
        finally
        {
            Running.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// 按宽度解码。原图比目标还小就按原尺寸，别把小图放大（放大只会更模糊、更占内存）。
    /// </summary>
    private static Bitmap? Decode(Stream stream, int width)
    {
        if (width <= 0)
            return new Bitmap(stream);

        var probe = new Bitmap(stream);
        if (probe.PixelSize.Width <= width)
            return probe;

        // 已经量过尺寸，回到流开头重新按目标宽度解一次。
        probe.Dispose();
        stream.Position = 0;
        return Bitmap.DecodeToWidth(stream, width, BitmapInterpolationMode.HighQuality);
    }

    private static void Remember(string key, Bitmap? bitmap)
    {
        var bytes = bitmap is null ? 0 : Estimate(bitmap);

        lock (Gate)
        {
            if (Done.TryGetValue(key, out var old))
                _trackedBytes -= old.Bytes;

            Done[key] = new Entry(bitmap, bytes, ++_stamp);
            _trackedBytes += bytes;

            TrimLocked();
        }
    }

    /// <summary>位图占的字节数，RGBA 四通道粗算。只用来做预算控制，不必精确。</summary>
    private static long Estimate(Bitmap bitmap) =>
        (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4;

    /// <summary>
    /// 把闲置超过 <paramref name="idle"/> 的记录摘掉（含下载失败的那些空记录），
    /// 返回摘掉的条数。只摘引用、不 Dispose：可能还有行 / 页面正显示着这张图，
    /// 它们的生命周期由页面那边管（页面被闲置释放时连行一起扔掉）。
    /// </summary>
    public static int TrimIdle(TimeSpan idle)
    {
        if (idle <= TimeSpan.Zero)
            return 0;

        var now = DateTime.UtcNow;
        List<string>? victims = null;

        lock (Gate)
        {
            foreach (var (key, entry) in Done)
            {
                if (now - entry.LastUsedUtc < idle)
                    continue;

                (victims ??= []).Add(key);
            }

            if (victims is null)
                return 0;

            foreach (var key in victims)
            {
                if (Done.Remove(key, out var entry))
                    _trackedBytes -= entry.Bytes;
            }
        }

        return victims.Count;
    }

    /// <summary>
    /// 超出预算就丢最久没被用到的那几条。
    /// 先丢失败记录（它们不占内存，但会占条目数），再按命中时间从旧到新丢。
    /// </summary>
    private static void TrimLocked()
    {
        if (_trackedBytes <= BudgetBytes && Done.Count <= MaxEntries)
            return;

        var victims = new List<(string Key, long Bytes, long Stamp)>(Done.Count);
        foreach (var (key, entry) in Done)
            victims.Add((key, entry.Bytes, entry.Stamp));
        victims.Sort(static (a, b) => a.Stamp.CompareTo(b.Stamp));

        var index = 0;
        while (index < victims.Count && (_trackedBytes > BudgetBytes || Done.Count > MaxEntries))
        {
            var victim = victims[index++];
            if (!Done.Remove(victim.Key))
                continue; // 中途被新记录顶掉了，字节数在 Remember 里已经算过

            _trackedBytes -= victim.Bytes;
        }
    }
}
