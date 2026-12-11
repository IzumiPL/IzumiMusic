using System;
using System.IO;
using System.Threading.Tasks;
using IzumiMusic.Services;

namespace IzumiMusic.Cli;

/// <summary>
/// --cachecheck：验证磁盘缓存这一层。
///
/// 覆盖五件事：关掉缓存时什么都不写、写入能命中、上限到了会淘汰最旧的、换目录能把文件搬过去、清空真的清干净。
/// 全程在一个临时目录里跑，跑完删掉——不会碰用户真正的缓存。
/// </summary>
public static class CacheCheck
{
    public static async Task<int> RunAsync()
    {
        var originalDirectory = AppSettings.Current.CacheDirectory;
        var originalLimit = AppSettings.Current.CacheLimitMb;
        var originalEnabled = AppSettings.Current.CacheEnabled;

        var sandbox = Path.Combine(Path.GetTempPath(), "izumi-cachecheck-" + Guid.NewGuid().ToString("N")[..8]);
        var moved = sandbox + "-moved";

        try
        {
            AppSettings.Current.CacheDirectory = sandbox;

            // ---------------------------------------------------------- 0. 不缓存
            // 默认就是「不缓存」：写入该被整个跳过，连分区目录都不建
            // （建了目录等于告诉用户「我在缓存」，实际什么都没存）。
            AppSettings.Current.CacheEnabled = false;
            AppSettings.Current.CacheLimitMb = 1024;

            await CacheStore.ClearAsync();
            await CacheStore.SaveAsync(CacheStore.ImageKind, "cover:off", Random(4096), ".img");

            if (Directory.Exists(Path.Combine(sandbox, CacheStore.ImageKind)))
                return Fail("选了「不缓存」还建出了 image 目录");
            if (CacheStore.TryGetPath(CacheStore.ImageKind, "cover:off") is not null)
                return Fail("选了「不缓存」还是写了文件");

            Console.WriteLine("不缓存：写入被跳过，磁盘上没多出任何东西");

            // 4 MB 上限，下面刚好能凑出「超一点」的量。
            AppSettings.Current.CacheEnabled = true;
            AppSettings.Current.CacheLimitMb = 4;

            await CacheStore.ClearAsync();

            if (!string.Equals(CacheStore.Root, sandbox, StringComparison.Ordinal))
                return Fail($"缓存根目录没跟着配置走：{CacheStore.Root}");

            Console.WriteLine($"临时缓存目录：{sandbox}");

            // ---------------------------------------------------------- 1. 写入 + 命中
            var payload = Random(256 * 1024);
            await CacheStore.SaveAsync(CacheStore.ImageKind, "cover:alpha", payload, ".img");

            var read = await CacheStore.TryReadAsync(CacheStore.ImageKind, "cover:alpha");
            if (read is null)
                return Fail("写进去的封面读不回来");
            if (!read.AsSpan().SequenceEqual(payload))
                return Fail("读回来的字节和写进去的不一样");

            var path = CacheStore.TryGetPath(CacheStore.ImageKind, "cover:alpha");
            if (path is null || !File.Exists(path))
                return Fail("TryGetPath 没给出真实存在的文件");

            Console.WriteLine($"写入命中：{Path.GetFileName(path)}（{read.Length / 1024} KB）");

            // 音频分区按 mid + 音质存，键不一样就该互不干扰。
            await CacheStore.SaveAsync(CacheStore.AudioKind, "000abc|lossless", Random(64 * 1024), ".flac");
            if (CacheStore.TryGetPath(CacheStore.AudioKind, "000abc|lossless") is null)
                return Fail("音频缓存没写进去");
            if (CacheStore.TryGetPath(CacheStore.AudioKind, "000abc|high") is not null)
                return Fail("不同音质不该共用同一份缓存");

            // ---------------------------------------------------------- 2. 超限淘汰
            // 已经有 320 KB，再写 6 个 1 MB 的：总量超过 4 MB，最旧的应该被删。
            for (var i = 0; i < 6; i++)
                await CacheStore.SaveAsync(CacheStore.ImageKind, $"cover:bulk{i}", Random(1024 * 1024), ".img");

            // 保存时那次淘汰是被节流的（20 秒一次），这里强制跑一轮。
            await CacheStore.TrimAsync(force: true);

            var stats = await CacheStore.StatsAsync();
            var limit = CacheStore.LimitBytes;

            Console.WriteLine($"淘汰后占用：{stats.TotalBytes / 1024} KB / 上限 {limit / 1024} KB，{stats.Files} 个文件");

            if (stats.TotalBytes > limit)
                return Fail($"淘汰之后还超上限：{stats.TotalBytes} > {limit}");
            if (CacheStore.TryGetPath(CacheStore.ImageKind, "cover:alpha") is not null)
                return Fail("最旧的那条应该被淘汰掉，但它还在");
            if (CacheStore.TryGetPath(CacheStore.ImageKind, "cover:bulk5") is null)
                return Fail("最新写的那条不该被淘汰");

            // ---------------------------------------------------------- 3. 换目录搬家
            var beforeMove = (await CacheStore.StatsAsync()).Files;

            AppSettings.Current.CacheDirectory = moved;
            var carried = await CacheStore.MigrateAsync(sandbox, moved);

            if (carried != beforeMove)
                return Fail($"搬家搬了 {carried} 个，应该是 {beforeMove} 个");
            if (CacheStore.TryGetPath(CacheStore.ImageKind, "cover:bulk5") is null)
                return Fail("搬完目录之后缓存读不到了");

            Console.WriteLine($"换目录：{beforeMove} 个文件搬到新位置，仍然可读");

            // ---------------------------------------------------------- 4. 清空
            var cleared = await CacheStore.ClearAsync();
            var afterClear = await CacheStore.StatsAsync();

            if (afterClear.Files != 0 || afterClear.TotalBytes != 0)
                return Fail($"清空之后还剩 {afterClear.Files} 个文件 / {afterClear.TotalBytes} 字节");
            if (cleared.RemovedFiles != beforeMove)
                return Fail($"清空报了 {cleared.RemovedFiles} 个，应该是 {beforeMove} 个");

            Console.WriteLine($"清空：删掉 {cleared.RemovedFiles} 个文件，释放 {cleared.FreedBytes / 1024} KB");

            Console.WriteLine("检查通过：缓存能写能读、超限按最旧淘汰、换目录会搬家、清空清得干净。");
            return 0;
        }
        finally
        {
            AppSettings.Current.CacheDirectory = originalDirectory;
            AppSettings.Current.CacheLimitMb = originalLimit;
            AppSettings.Current.CacheEnabled = originalEnabled;

            TryDelete(sandbox);
            TryDelete(moved);
        }
    }

    private static byte[] Random(int size)
    {
        var buffer = new byte[size];
        new System.Random(size).NextBytes(buffer);
        return buffer;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception)
        {
            // 临时目录删不掉不影响检查结论。
        }
    }

    private static int Fail(string why)
    {
        Console.WriteLine($"检查失败：{why}");
        return 1;
    }
}
