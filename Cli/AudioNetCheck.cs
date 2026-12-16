using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Lunote.Models;
using Lunote.Services;
using Lunote.Services.Audio;
using Lunote.Services.QQMusic;

namespace Lunote.Cli;

/// <summary>
/// --audionetcheck：需要网络的音频链路检查（在线流 / 缓存原子提交 / 本地缓存回放 / 在线 Seek / 中途取消）。
///
/// 会临时修改内存里的缓存配置（指向沙盒目录，结束恢复），不写用户真实缓存；
/// 只搜索并读取音频流，不写账号数据。
/// </summary>
public static class AudioNetCheck
{
    public static async Task<int> RunAsync(string query)
    {
        var failures = 0;
        Console.WriteLine("【在线音频链路】");

        QQMusicClient.RestoreAccount();
        Console.WriteLine(QQMusicClient.IsLoggedIn
            ? $"[账号] QQ {QQMusicClient.Account!.Uin}（{QQMusicClient.Account.MembershipText}）"
            : "[账号] 匿名");

        var tracks = await QQMusicClient.SearchSongsAsync(query);
        Console.WriteLine($"搜索「{query}」：{tracks.Count} 条");
        if (tracks.Count == 0)
        {
            Console.WriteLine("没有搜索结果，可能被限流，稍后再试。");
            return 2;
        }

        Track? picked = null;
        QQMusicClient.StreamInfo? stream = null;
        foreach (var candidate in tracks.OrderBy(t => t.IsFree))
        {
            try
            {
                var s = await QQMusicClient.GetStreamAsync(candidate, QQMusicClient.Quality.Lossless);
                if (s is not null)
                {
                    picked = candidate;
                    stream = s;
                    break;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  {candidate.Name}：取流失败 {ex.Message}");
            }
        }

        if (picked is null || stream is null)
        {
            Console.WriteLine("所有候选都取不到播放地址。");
            return 2;
        }

        Console.WriteLine($"选用：{picked.Name} | {picked.ArtistName} | {stream.QualityText}（{stream.Format}）");
        Console.WriteLine($"流主机：{new Uri(stream.Url).Host}{new Uri(stream.Url).AbsolutePath}");

        // ---------------------------------------------------------------- 1. 下载中途取消
        {
            var source = new DiskAudioSource(stream.Url);
            var temp = source.TempPath;
            source.Start();

            var gotData = await WaitUntilAsync(() => source.DownloadedBytes >= (256 << 10), 15000);
            var stillDownloading = !source.Completed;
            var downloaded = source.DownloadedBytes;
            await source.DisposeAsync();

            Check(gotData && stillDownloading,
                $"下载中途取消：已收 {downloaded / 1024} KiB 时仍未下载完", ref failures);
            Check(source.Ended && !File.Exists(temp),
                $"下载取消后任务退出、临时文件已清理（{Path.GetFileName(temp)}）", ref failures);
        }

        // ---------------------------------------------------------------- 2. 播放会话启动后立刻切歌 / 退出（下载仍在进行）
        {
            // 先跑几次让 HttpClient 连接池 / 线程池完成预热，再取基线；
            // 否则首批连接句柄会被算进增量，看起来像泄漏。
            for (var i = 0; i < 3; i++)
            {
                var warm = await PlaybackSession.StartAsync(stream.Url, nullDevice: true);
                warm.Dispose();
            }

            await Task.Delay(500);

            var process = Process.GetCurrentProcess();
            process.Refresh();
            GC.Collect();
            GC.Collect();
            var heapBefore = GC.GetTotalMemory(true);
            var handlesBefore = SafeHandleCount(process);
            var threadsBefore = SafeThreadCount(process);
            var privateBefore = process.PrivateMemorySize64;

            var cleaned = 0;
            for (var i = 0; i < 10; i++)
            {
                var session = await PlaybackSession.StartAsync(stream.Url, nullDevice: true);
                var temp = (session.Source as DiskAudioSource)?.TempPath;
                await WaitUntilAsync(() => session.PositionMs >= 100, 3000);
                session.Dispose();
                if (temp is not null && !File.Exists(temp))
                    cleaned++;
            }

            await Task.Delay(500);
            GC.Collect();
            GC.Collect();
            process.Refresh();
            var heapAfter = GC.GetTotalMemory(true);
            var handlesAfter = SafeHandleCount(process);
            var threadsAfter = SafeThreadCount(process);
            var privateAfter = process.PrivateMemorySize64;

            Check(cleaned == 10, $"启动后立刻切歌 10 次：{cleaned}/10 个临时文件已清理", ref failures);
            Console.WriteLine($"      托管堆 {heapBefore / 1024 / 1024.0:F2} → {heapAfter / 1024 / 1024.0:F2} MB，"
                              + $"Private Bytes {privateBefore / 1024 / 1024.0:F1} → {privateAfter / 1024 / 1024.0:F1} MB，"
                              + $"句柄 {handlesBefore} → {handlesAfter}，线程 {threadsBefore} → {threadsAfter}");

            Check((heapAfter - heapBefore) / 1024.0 / 1024.0 < 8, "在线会话反复起停后托管堆没有明显增长", ref failures);
            if (handlesBefore >= 0 && handlesAfter >= 0)
                Check(handlesAfter <= handlesBefore + 16, "在线会话反复起停后句柄未持续增长", ref failures);
            if (threadsBefore >= 0 && threadsAfter >= 0)
                Check(threadsAfter <= threadsBefore + 4, "在线会话反复起停后线程未持续增长", ref failures);
        }

        // ---------------------------------------------------------------- 3. 缓存原子提交 + 本地缓存回放 + Seek
        {
            var originalDirectory = AppSettings.Current.CacheDirectory;
            var originalLimit = AppSettings.Current.CacheLimitMb;
            var originalEnabled = AppSettings.Current.CacheEnabled;
            var sandbox = Path.Combine(Path.GetTempPath(), "izumi-audionet-" + Guid.NewGuid().ToString("N")[..8]);

            try
            {
                AppSettings.Current.CacheDirectory = sandbox;
                AppSettings.Current.CacheEnabled = true;
                AppSettings.Current.CacheLimitMb = 1024;

                var key = $"audionet|{picked.Mid}|{stream.Quality}";
                var session = await PlaybackSession.StartAsync(stream.Url, key, stream.Format, nullDevice: true);
                var source = (DiskAudioSource)session.Source;

                var committed = await WaitUntilAsync(() => source.Committed, 60000);
                var posWhilePlaying = session.PositionMs;
                session.Dispose();

                var cachedPath = CacheStore.TryGetPath(CacheStore.AudioKind, key);
                Check(committed && cachedPath is not null && File.Exists(cachedPath),
                    $"在线流下载收全后原子提交缓存（播放位置 {posWhilePlaying:F0}ms）", ref failures);

                if (cachedPath is not null)
                {
                    Check(File.Exists(cachedPath), "会话释放后缓存文件仍然保留（未被提前删除）", ref failures);

                    // 用本地文件路径回放刚缓存下来的 FLAC / MP3，并验证定位
                    var local = await PlaybackSession.StartLocalAsync(cachedPath, nullDevice: true);
                    try
                    {
                        var duration = local.DurationMs;
                        var started = await WaitUntilAsync(() => local.PositionMs >= 200, 10000);
                        Check(started && duration > 1000,
                            $"缓存文件本地回放正常（时长 {duration:F0}ms）", ref failures);

                        var target = duration * 0.5;
                        var seekOk = await local.SeekAsync(target);
                        await Task.Delay(100);
                        var pos = local.PositionMs;
                        var tolerance = Math.Max(600, duration * 0.03);
                        var advanced = await WaitUntilAsync(() => local.PositionMs >= pos + 150, 3000);
                        Check(seekOk && Math.Abs(pos - target) <= tolerance && advanced,
                            $"缓存本地 FLAC 回放 Seek 到 50%：{pos:F0}ms（目标 {target:F0}ms）且继续播放", ref failures);
                    }
                    finally
                    {
                        local.Dispose();
                    }

                    Check(File.Exists(cachedPath), "本地回放释放后缓存文件仍保留", ref failures);
                    CacheStore.Forget(cachedPath);
                }
            }
            finally
            {
                AppSettings.Current.CacheDirectory = originalDirectory;
                AppSettings.Current.CacheLimitMb = originalLimit;
                AppSettings.Current.CacheEnabled = originalEnabled;

                try
                {
                    if (Directory.Exists(sandbox))
                        Directory.Delete(sandbox, recursive: true);
                }
                catch (Exception)
                {
                    // 忽略清理失败。
                }
            }
        }

        // ---------------------------------------------------------------- 4. 在线流 Seek（含尚未下载区域）
        {
            var session = await PlaybackSession.StartAsync(stream.Url, nullDevice: true);
            try
            {
                await WaitUntilAsync(() => session.PositionMs >= 300, 5000);
                var duration = session.DurationMs > 1000 ? session.DurationMs : picked.DurationMs;
                var target = Math.Max(1000, duration * 0.5);

                var ok = await session.SeekAsync(target);
                await Task.Delay(150);
                var pos = session.PositionMs;
                var tolerance = Math.Max(1000, duration * 0.03);
                var advanced = await WaitUntilAsync(() => session.PositionMs >= pos + 150, 10000);

                Check(ok && Math.Abs(pos - target) <= tolerance && advanced,
                    $"在线流 Seek 到 50%：{pos:F0}ms（目标 {target:F0}ms，容差 {tolerance:F0}ms）且继续播放",
                    ref failures);
            }
            finally
            {
                session.Dispose();
            }
        }

        Console.WriteLine(failures == 0
            ? "\n在线音频链路检查全部通过。"
            : $"\n在线音频链路检查失败 {failures} 项。");
        return failures == 0 ? 0 : 1;
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
                return true;

            await Task.Delay(20);
        }

        return condition();
    }

    private static void Check(bool condition, string name, ref int failures)
    {
        Console.WriteLine($"  [{(condition ? "OK" : "FAIL")}] {name}");
        if (!condition)
            failures++;
    }

    private static int SafeHandleCount(Process process)
    {
        try { return process.HandleCount; }
        catch (Exception) { return -1; }
    }

    private static int SafeThreadCount(Process process)
    {
        try { return process.Threads.Count; }
        catch (Exception) { return -1; }
    }
}
