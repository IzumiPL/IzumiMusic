using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Lunote.Services;

/// <summary>
/// 磁盘缓存：封面图、音频流都落在本地，下次打开不用重新下载。
///
/// 和 <see cref="RemoteImage"/> 那份内存缓存是两层：内存那份只管「这一屏正在看的图」，
/// 关掉程序就没了；这一层跨进程存活，所以封面第二次启动是直接读文件，
/// 听过的歌再听也不走网络（音频按 mid + 音质存，vkey 每次都不一样，不能按 URL 存）。
///
/// 目录结构：<c>&lt;根&gt;/image/ab/abcd…img</c>、<c>&lt;根&gt;/audio/ab/abcd….flac</c>。
/// 用 key 的 SHA-1 当文件名：URL 里带 <c>?</c>、<c>&amp;</c>、超长 query，
/// 直接拿来当文件名在 Windows 上会非法；分两级目录是为了别把几万个文件堆进同一个目录。
///
/// 淘汰按「最后使用时间」来：命中的时候把 mtime 往前推，超上限就从最旧的开始删。
/// </summary>
public static class CacheStore
{
    /// <summary>封面图（歌单封面、专辑图、头像）的缓存分区。</summary>
    public const string ImageKind = "image";

    /// <summary>音频流的缓存分区。</summary>
    public const string AudioKind = "audio";

    /// <summary>
    /// 分区目录里的标记文件。
    ///
    /// 缓存目录允许用户指到任意位置，万一指到一个已经有 <c>image/</c> 的目录
    /// （比如自己的图片库），「清空缓存」就会把人家的照片删了。所以每个分区目录里放一个标记：
    /// 没有标记的目录一律当成别人的，不往里写、也不删里面任何东西。
    /// </summary>
    private const string MarkerFile = ".izumi-cache";

    /// <summary>一次清理最多删这么多轮，防止磁盘上几十万个文件时卡住退出流程。</summary>
    private const int TrimRounds = 4000;

    /// <summary>命中后多久推一次 mtime。每次读都写一次磁盘太浪费，一小时一次够用了。</summary>
    private static readonly TimeSpan TouchInterval = TimeSpan.FromHours(1);

    /// <summary>两次自动淘汰之间的最小间隔：批量下封面时不要每存一张就全盘扫一遍。</summary>
    private static readonly TimeSpan TrimInterval = TimeSpan.FromSeconds(20);

    private static readonly SemaphoreSlim TrimGate = new(1, 1);

    private static DateTime _lastTrim = DateTime.MinValue;

    /// <summary>默认缓存根目录：跟随平台的本地应用数据目录。</summary>
    public static string DefaultRoot
    {
        get
        {
            var root = Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.Create);

            // 少数精简系统上 LocalApplicationData 是空的，退到 Roaming 那份，
            // 至少不要往当前工作目录里写缓存。
            if (string.IsNullOrEmpty(root))
                root = Environment.GetFolderPath(
                    Environment.SpecialFolder.ApplicationData,
                    Environment.SpecialFolderOption.Create);

            return Path.Combine(root, "Lunote", "Cache");
        }
    }

    /// <summary>
    /// 当前缓存根目录。配置里留空就是默认位置；
    /// 配的路径不可用（盘没挂上、写不进）时也退回默认位置，别让缓存把播放拖垮。
    /// </summary>
    public static string Root
    {
        get
        {
            var configured = AppSettings.Current.CacheDirectory;
            if (string.IsNullOrWhiteSpace(configured))
                return DefaultRoot;

            try
            {
                return Path.GetFullPath(configured);
            }
            catch (Exception)
            {
                return DefaultRoot;
            }
        }
    }

    /// <summary>
    /// 磁盘缓存是否启用。设置页里选「不缓存」时是 false：
    /// 读不再命中、写一律跳过——之前留下的文件就当不存在，等用户点「清除缓存」再删。
    /// </summary>
    public static bool Enabled => AppSettings.Current.CacheEnabled;

    /// <summary>
    /// 缓存上限（字节）。配置里是 MB，这里换算一次；关掉缓存、或者上限填成 0 / 负数时是 0。
    ///
    /// 0 在 <see cref="TrimAsync"/> 里等于「不淘汰」——但关掉缓存时压根不会写，
    /// 所以这个 0 只表示「没有上限可言」，不是「不限量地存」。
    /// </summary>
    public static long LimitBytes
    {
        get
        {
            if (!Enabled)
                return 0;

            var mb = AppSettings.Current.CacheLimitMb;
            return mb <= 0 ? 0 : (long)mb << 20;
        }
    }

    // ---------------------------------------------------------------- 读

    /// <summary>
    /// 一首歌的缓存键。
    ///
    /// 不能用流地址：purl 里带着每次都变的 vkey，按 URL 存等于永远不命中。
    /// 用「实际发流的那个 mid + 音质」——同一首歌换音质是不同的文件，得分开存。
    /// </summary>
    public static string AudioKey(Models.Track track, string quality)
    {
        var id = track.MediaMid.Length > 0 ? track.MediaMid
            : track.Mid.Length > 0 ? track.Mid
            : track.Key;

        return $"{id}|{quality}";
    }

    /// <summary>
    /// 命中就返回文件路径（顺带把「最后使用时间」往前推），否则 null。
    ///
    /// 音频用得上这个：拿到路径直接交给解码器，比读成 byte[] 再喂进去省一次拷贝。
    /// </summary>
    public static string? TryGetPath(string kind, string key)
    {
        if (!Enabled || string.IsNullOrEmpty(key))
            return null;

        try
        {
            var path = PathOf(kind, key);
            if (!File.Exists(path))
                return null;

            Touch(path);
            return path;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>读一条缓存。读失败（文件被删、权限不对）就当没命中，顺手把坏文件清掉。</summary>
    public static async Task<byte[]?> TryReadAsync(string kind, string key)
    {
        var path = TryGetPath(kind, key);
        if (path is null)
            return null;

        try
        {
            return await File.ReadAllBytesAsync(path).ConfigureAwait(false);
        }
        catch (Exception)
        {
            Forget(path);
            return null;
        }
    }

    // ---------------------------------------------------------------- 写

    /// <summary>
    /// 存一条缓存。先写 <c>.tmp</c> 再改名：
    /// 中途被杀掉只会留下半个临时文件，不会让下次读到一个截断的音频。
    /// </summary>
    public static async Task SaveAsync(string kind, string key, byte[] data, string extension = ".bin")
    {
        if (data.Length == 0 || string.IsNullOrEmpty(key))
            return;

        // 「不缓存」时连目录都不碰：不建、不认领、不写。
        if (!Enabled)
            return;

        try
        {
            var path = PathOf(kind, key, extension);
            var folder = Path.GetDirectoryName(path);
            if (folder is null)
                return;

            if (!PrepareKind(Path.Combine(Root, kind)))
                return;

            Directory.CreateDirectory(folder);

            var temp = path + ".tmp";
            await File.WriteAllBytesAsync(temp, data).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);

            await TrimAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 缓存写不进去只是下次还得再下，不该影响播放。
        }
    }

    /// <summary>
    /// 为在线音频下载预留一条缓存槽位：返回「下载中的临时文件」和「收全后的正式文件」两个路径。
    /// 缓存关闭、目录不属于我们或创建失败时返回 null，调用方退回系统临时目录。
    ///
    /// 临时文件与正式文件在同一个目录（同一卷），下载收全后直接原子重命名，
    /// 不再把整首歌曲拷一份内存快照再写盘。
    /// </summary>
    public static AudioCacheSlot? TryReserveAudio(string key, string extension = ".bin")
    {
        if (!Enabled || string.IsNullOrEmpty(key))
            return null;

        try
        {
            var kindRoot = Path.Combine(Root, AudioKind);
            if (!PrepareKind(kindRoot))
                return null;

            if (!extension.StartsWith('.'))
                extension = "." + extension;

            var final = PathOf(AudioKind, key, extension);
            var folder = Path.GetDirectoryName(final);
            if (folder is null)
                return null;

            Directory.CreateDirectory(folder);

            // 带随机后缀：同一首歌被两个会话同时下载时各自写自己的临时文件，不会互相踩。
            var temp = final + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            return new AudioCacheSlot(temp, final);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 把下载完成的临时文件原子重命名为正式缓存文件。
    /// 失败（被占用、权限不够）返回 false，调用方保留临时文件等销毁时清理。
    /// </summary>
    public static bool CommitAudio(AudioCacheSlot slot)
    {
        try
        {
            var folder = Path.GetDirectoryName(slot.FinalPath);
            if (folder is not null)
                Directory.CreateDirectory(folder);

            File.Move(slot.TempPath, slot.FinalPath, overwrite: true);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 清理音频分区里超过指定年龄的 <c>.tmp</c> 残留文件（异常退出留下的半截下载）。
    /// 正在播放的临时文件通常刚写完，年龄很小，不会被误删。
    /// </summary>
    public static int CleanupStaleTemps(TimeSpan olderThan)
    {
        var cutoff = DateTime.UtcNow - olderThan;
        var removed = 0;

        try
        {
            var folder = Path.Combine(Root, AudioKind);
            if (!Directory.Exists(folder))
                return 0;

            // 不是我们的目录就别动里面任何东西。
            if (!File.Exists(Path.Combine(folder, MarkerFile)) && !PrepareKind(folder))
                return 0;

            foreach (var file in Directory.EnumerateFiles(folder, "*.tmp", SearchOption.AllDirectories))
            {
                try
                {
                    if (new FileInfo(file).LastWriteTimeUtc > cutoff)
                        continue;

                    File.Delete(file);
                    removed++;
                }
                catch (Exception)
                {
                    // 正在被别的会话写入或占用，留给下一轮。
                }
            }
        }
        catch (Exception)
        {
            // 清理失败不影响播放。
        }

        return removed;
    }

    /// <summary>删掉一个已知文件（解码器打不开的坏缓存之类）。</summary>
    public static void Forget(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception)
        {
            // 删不掉就算了，下次读到还是会走失败分支。
        }
    }

    // ---------------------------------------------------------------- 统计 / 清理

    /// <summary>缓存占了多少、有多少个文件，按分区各算一份。</summary>
    public static Task<CacheStats> StatsAsync() => Task.Run(() =>
    {
        long image = 0, audio = 0;
        var files = 0;

        foreach (var (kind, path) in EnumerateFiles())
        {
            long size;
            try
            {
                size = new FileInfo(path).Length;
            }
            catch (Exception)
            {
                continue;
            }

            files++;
            if (kind == AudioKind)
                audio += size;
            else
                image += size;
        }

        return new CacheStats(image, audio, files);
    });

    /// <summary>
    /// 清空缓存，返回释放的字节数和删掉的文件数。
    ///
    /// 只删 <c>image/</c> 和 <c>audio/</c> 两个分区：缓存目录允许用户指到任意位置
    /// （比如某个盘的 <c>Cache</c> 文件夹），整根删掉会误伤旁边的东西。
    /// </summary>
    public static Task<CacheClearResult> ClearAsync() => Task.Run(() =>
    {
        long freed = 0;
        var removed = 0;

        foreach (var (_, path) in EnumerateFiles())
        {
            try
            {
                var size = new FileInfo(path).Length;
                File.Delete(path);
                freed += size;
                removed++;
            }
            catch (Exception)
            {
                // 正在被解码器读的文件删不掉，留着下次再说。
            }
        }

        _lastTrim = DateTime.MinValue;
        return new CacheClearResult(freed, removed);
    });

    /// <summary>
    /// 按上限淘汰。删到上限的九成——留一点余量，
    /// 否则每存一张封面都会再触发一次全盘扫描。
    /// </summary>
    public static async Task TrimAsync(bool force = false)
    {
        // 关掉缓存时 LimitBytes 是 0：不存在「超上限」，也就不必扫一遍磁盘。
        var limit = LimitBytes;
        if (limit <= 0)
            return;

        if (!force && DateTime.UtcNow - _lastTrim < TrimInterval)
            return;

        // 同一时间只跑一轮：批量下封面时会有十几个保存同时想淘汰。
        // 强制调用（用户把上限调小、自检）就排队等，不能因为别人正在跑就跳过。
        var entered = force
            ? await TrimGate.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false)
            : await TrimGate.WaitAsync(0).ConfigureAwait(false);

        if (!entered)
            return;

        try
        {
            _lastTrim = DateTime.UtcNow;

            var files = await Task.Run(() =>
            {
                var list = new List<(string Path, long Size, DateTime Used)>();
                long total = 0;

                foreach (var (_, path) in EnumerateFiles())
                {
                    try
                    {
                        var info = new FileInfo(path);
                        list.Add((path, info.Length, info.LastWriteTimeUtc));
                        total += info.Length;
                    }
                    catch (Exception)
                    {
                        // 统计时被删掉了，跳过。
                    }
                }

                return (List: list, Total: total);
            }).ConfigureAwait(false);

            if (files.Total <= limit)
                return;

            var target = limit * 9 / 10;
            var total = files.Total;

            // 最久没被用到的先删。
            files.List.Sort(static (a, b) => a.Used.CompareTo(b.Used));

            foreach (var item in files.List.Take(TrimRounds))
            {
                if (total <= target)
                    break;

                try
                {
                    File.Delete(item.Path);
                    total -= item.Size;
                }
                catch (Exception)
                {
                    // 删不掉（正被读）就跳过，别为它卡住。
                }
            }
        }
        finally
        {
            TrimGate.Release();
        }
    }

    /// <summary>
    /// 换目录：把旧目录里的缓存搬到新目录，能搬多少搬多少。
    ///
    /// 搬家而不是直接丢弃，是因为用户改目录多半是想把缓存挪到大盘上，
    /// 顺手清空的话下次开首页又得重下一遍封面。
    /// </summary>
    public static Task<int> MigrateAsync(string fromRoot, string toRoot) => Task.Run(() =>
    {
        if (string.Equals(fromRoot, toRoot, StringComparison.OrdinalIgnoreCase))
            return 0;

        var moved = 0;

        foreach (var kind in new[] { ImageKind, AudioKind })
        {
            var source = Path.Combine(fromRoot, kind);
            if (!Directory.Exists(source))
                continue;

            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var relative = Path.GetRelativePath(fromRoot, file);
                    var target = Path.Combine(toRoot, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                    File.Move(file, target, overwrite: true);

                    // 标记文件跟着搬（新目录也要认得出是我们的），但不计入文件数。
                    if (Path.GetFileName(file) != MarkerFile)
                        moved++;
                }
                catch (Exception)
                {
                    // 单个文件搬不过去（被占用 / 目标没权限）就留在原地。
                }
            }
        }

        return moved;
    });

    // ---------------------------------------------------------------- 内部

    /// <summary>
    /// 确认这个分区目录归我们管：已经存在但不是我们建的（没有标记）就返回 false，
    /// 调用方据此放弃写入——宁可不缓存，也不往别人的目录里塞文件。
    /// </summary>
    private static bool PrepareKind(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                var marker = Path.Combine(folder, MarkerFile);
                if (File.Exists(marker))
                    return true;

                // 空目录直接接管（多半是上次没写完）；非空的话再看内容像不像我们的
                // ——早期版本建的缓存没有标记文件，不能因为少一个文件就整片作废。
                var empty = !Directory.EnumerateFileSystemEntries(folder).Any();
                return (empty || LooksLikeOurs(folder)) && Claim(folder);
            }

            return Claim(folder);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 目录里的东西是不是我们这种布局：两级十六进制子目录 + 40 位哈希文件名。
    /// 用来接管老版本（没有标记文件）留下的缓存，同时挡住「用户指到了自己的图片目录」。
    /// </summary>
    private static bool LooksLikeOurs(string folder)
    {
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
            {
                var name = Path.GetFileName(entry);

                if (Directory.Exists(entry))
                {
                    if (name.Length != 2 || !name.All(Uri.IsHexDigit))
                        return false;

                    continue;
                }

                if (!IsCacheFileName(name))
                    return false;
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>40 位十六进制哈希 + 可选扩展名，<c>.tmp</c> 也算。</summary>
    private static bool IsCacheFileName(string name)
    {
        var dot = name.IndexOf('.');
        var stem = dot < 0 ? name : name[..dot];

        return stem.Length == 40 && stem.All(Uri.IsHexDigit);
    }

    private static bool Claim(string folder)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, MarkerFile), "Lunote cache\n");
        return true;
    }

    /// <summary>枚举两个分区里的所有缓存文件，带上是哪个分区。只认有标记的目录。</summary>
    private static IEnumerable<(string Kind, string Path)> EnumerateFiles()
    {
        foreach (var kind in new[] { ImageKind, AudioKind })
        {
            var folder = Path.Combine(Root, kind);
            if (!Directory.Exists(folder))
                continue;

            // 老版本建的目录没有标记：统计 / 清空时顺手认领，否则会「看不见」自己以前存的缓存。
            if (!File.Exists(Path.Combine(folder, MarkerFile)) && !PrepareKind(folder))
                continue;

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories);
            }
            catch (Exception)
            {
                continue;
            }

            // 上一条被中断留下的半截 .tmp 也算进来：它占着空间，
            // 统计和清理都该把它当垃圾处理。
            foreach (var file in files)
            {
                // 标记文件本身不算缓存内容。
                if (Path.GetFileName(file) == MarkerFile)
                    continue;

                yield return (kind, file);
            }
        }
    }

    private static string PathOf(string kind, string key, string extension = "")
    {
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        var folder = Path.Combine(Root, kind, hash[..2]);

        if (extension.Length == 0)
        {
            // 读的时候不知道扩展名：同 key 只会有一个文件，按名字前缀找。
            if (Directory.Exists(folder))
            {
                var match = Directory.EnumerateFiles(folder, hash + ".*")
                    .FirstOrDefault(file => !file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                    return match;
            }

            return Path.Combine(folder, hash + ".bin");
        }

        if (!extension.StartsWith('.'))
            extension = "." + extension;

        return Path.Combine(folder, hash + extension);
    }

    /// <summary>把「最后使用时间」推到现在，淘汰时就不会先删它。</summary>
    private static void Touch(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (DateTime.UtcNow - info.LastWriteTimeUtc < TouchInterval)
                return;

            info.LastWriteTimeUtc = DateTime.UtcNow;
        }
        catch (Exception)
        {
            // 推不动就算了，最多是这条被提前淘汰。
        }
    }
}

/// <summary>缓存占用的快照。</summary>
public readonly record struct CacheStats(long ImageBytes, long AudioBytes, int Files)
{
    public long TotalBytes => ImageBytes + AudioBytes;
}

/// <summary>音频缓存槽位：下载中的临时文件与收全后的正式文件。</summary>
public readonly record struct AudioCacheSlot(string TempPath, string FinalPath);

/// <summary>一次「清除缓存」的结果。</summary>
public readonly record struct CacheClearResult(long FreedBytes, int RemovedFiles);
