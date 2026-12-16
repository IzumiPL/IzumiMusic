using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Lunote.Services.Audio;

namespace Lunote.Cli;

/// <summary>
/// --audiosoak &lt;文件&gt; [秒数]：真实时间长时间播放一个本地音频文件（空后端），
/// 定期打印位置 / 托管堆 / Private Bytes / 句柄 / 线程，验证长时播放内存稳定与播完自动结束。
/// </summary>
public static class AudioSoak
{
    public static async Task<int> RunAsync(string file, int seconds)
    {
        if (!File.Exists(file))
        {
            Console.WriteLine($"文件不存在：{file}");
            return 2;
        }

        var session = await PlaybackSession.StartLocalAsync(file, nullDevice: true);
        try
        {
            var duration = session.DurationMs;
            Console.WriteLine($"长时间播放：{Path.GetFileName(file)}，时长 {duration / 1000.0:F1}s，"
                              + $"缓冲容量 {session.Ring.Capacity} 采样，预计观察 {seconds}s");

            var process = Process.GetCurrentProcess();
            process.Refresh();
            GC.Collect();
            GC.Collect();
            var heapStart = GC.GetTotalMemory(true);
            var handlesStart = SafeHandleCount(process);
            var threadsStart = SafeThreadCount(process);

            var clock = Stopwatch.StartNew();
            var lastPrint = 0.0;

            while (clock.Elapsed.TotalSeconds < seconds)
            {
                await Task.Delay(250);

                if (clock.Elapsed.TotalSeconds - lastPrint >= 10)
                {
                    lastPrint = clock.Elapsed.TotalSeconds;
                    process.Refresh();
                    Console.WriteLine($"  [{clock.Elapsed.TotalSeconds,5:F0}s] 位置 {session.PositionMs / 1000.0,6:F1}s / "
                                      + $"堆 {GC.GetTotalMemory(false) / 1024.0 / 1024.0:F2} MB，"
                                      + $"Private {process.PrivateMemorySize64 / 1024.0 / 1024.0:F1} MB，"
                                      + $"句柄 {SafeHandleCount(process)}，线程 {SafeThreadCount(process)}，"
                                      + $"underrun {session.Player.UnderrunCount}");
                }

                if (session.Player.Ended)
                    break;
            }

            process.Refresh();
            GC.Collect();
            GC.Collect();
            var heapEnd = GC.GetTotalMemory(true);
            var handlesEnd = SafeHandleCount(process);
            var threadsEnd = SafeThreadCount(process);
            var heapDeltaMb = (heapEnd - heapStart) / 1024.0 / 1024.0;
            var played = session.PositionMs;
            var ended = session.Player.Ended;
            var error = session.Error;

            Console.WriteLine($"结果：播放 {clock.Elapsed.TotalSeconds:F1}s，位置 {played / 1000.0:F1}s，"
                              + $"结束={ended}，错误={error ?? "无"}，underrun={session.Player.UnderrunCount}");
            Console.WriteLine($"      托管堆 {heapStart / 1024.0 / 1024.0:F2} → {heapEnd / 1024.0 / 1024.0:F2} MB（Δ {heapDeltaMb:F2} MB），"
                              + $"句柄 {handlesStart} → {handlesEnd}，线程 {threadsStart} → {threadsEnd}");

            var failures = 0;
            if (error is not null)
            {
                Console.WriteLine("  [FAIL] 播放过程中出现错误");
                failures++;
            }

            if (heapDeltaMb > 8)
            {
                Console.WriteLine("  [FAIL] 托管堆随播放时间明显增长");
                failures++;
            }

            if (session.Ring.Capacity != AudioBufferConfig.Default.CapacitySamples)
            {
                Console.WriteLine("  [FAIL] PCM 环形缓冲容量发生变化");
                failures++;
            }

            if (handlesStart >= 0 && handlesEnd >= 0 && handlesEnd > handlesStart + 16)
            {
                Console.WriteLine("  [FAIL] 句柄持续增长");
                failures++;
            }

            if (threadsStart >= 0 && threadsEnd >= 0 && threadsEnd > threadsStart + 4)
            {
                Console.WriteLine("  [FAIL] 线程持续增长");
                failures++;
            }

            // 跑满整首：应自然播完且位置接近总时长
            if (seconds >= duration / 1000.0 + 2)
            {
                if (!ended || Math.Abs(played - duration) > 1500)
                {
                    Console.WriteLine("  [FAIL] 整首播完后未正确进入 Ended 状态");
                    failures++;
                }
                else
                {
                    Console.WriteLine("  [OK] 整首播完并正确进入 Ended 状态");
                }
            }

            Console.WriteLine(failures == 0 ? "长时间播放检查通过。" : $"长时间播放检查失败 {failures} 项。");
            return failures == 0 ? 0 : 1;
        }
        finally
        {
            session.Dispose();
        }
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
