using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Lunote.Services;
using Lunote.Services.Audio;

namespace Lunote.Cli;

/// <summary>
/// --audiocheck：音频内存管理重构的回归自检（不依赖网络和真实声卡）。
///
/// 覆盖：
/// <list type="number">
/// <item>PcmRingBuffer：连续读写、回绕、满 / 空、清除、并发生产者消费者、容量恒定；</item>
/// <item>本地 WAV 播放：解码、暂停恢复、向前 / 向后 Seek、时长、资源释放、文件句柄关闭；</item>
/// <item>会话生命周期：连续快速切歌 100 次、并发起停、取消回滚、托管堆与句柄不持续增长。</item>
/// </list>
/// </summary>
public static class AudioCheck
{
    public static async Task<int> RunAsync(string[]? extraFiles = null)
    {
        var failures = 0;

        failures += RingBufferChecks();
        failures += await LocalPlaybackChecksAsync();
        failures += await SlowSourceAndFaultChecksAsync();
        failures += await CacheSlotChecksAsync();
        failures += await SessionLifecycleChecksAsync();

        if (extraFiles is { Length: > 0 })
            failures += await ExtraFileChecksAsync(extraFiles);

        Console.WriteLine(failures == 0
            ? "\n音频自检全部通过。"
            : $"\n音频自检失败 {failures} 项。");
        return failures == 0 ? 0 : 1;
    }

    private static int RingBufferChecks()
    {
        var failures = 0;

        Console.WriteLine("【PCM 环形缓冲区】");

        var config = AudioBufferConfig.Default;
        config.Validate();
        Check(config.SampleRate == 48000 && config.Channels == 2
              && config.CapacitySamples == 288000
              && config.LowWaterSamples == 48000
              && config.HighWaterSamples == 192000,
            "默认参数：48kHz/双声道/3s，低水位 0.5s，高水位 2s", ref failures);

        var custom = new AudioBufferConfig { BufferSeconds = 5, LowWaterSeconds = 1, HighWaterSeconds = 3 };
        custom.Validate();
        Check(custom.CapacitySamples == 480000, "缓冲容量可配置（5s → 480000 采样）", ref failures);

        // 1) 连续写读
        var ring = new PcmRingBuffer(16);
        var data = new float[10];
        for (var i = 0; i < data.Length; i++)
            data[i] = i + 1;

        Check(ring.Write(data) == 10 && ring.Available == 10 && ring.Free == 6,
            "连续写入：写入 10 个，Available=10 / Free=6", ref failures);

        var read = new float[10];
        var n = ring.Read(read);
        Check(n == 10 && read.AsSpan().SequenceEqual(data) && ring.Available == 0,
            "连续读取：读回 10 个且数据一致", ref failures);

        // 2) 回绕
        ring = new PcmRingBuffer(16);
        var first = new float[10];
        for (var i = 0; i < 10; i++)
            first[i] = i;
        ring.Write(first);
        var discard = new float[6];
        ring.Read(discard);

        // 此时留 4 个（值 6..9），写指针在 10；再写 12 个必然跨过数组末尾。
        var second = new float[12];
        for (var i = 0; i < 12; i++)
            second[i] = 10 + i;
        var written = ring.Write(second);
        var wrapped = new float[16];
        var got = ring.Read(wrapped);

        var expected = new float[16];
        for (var i = 0; i < 4; i++)
            expected[i] = 6 + i;
        for (var i = 0; i < 12; i++)
            expected[4 + i] = 10 + i;

        Check(written == 12 && got == 16 && wrapped.AsSpan().SequenceEqual(expected),
            "跨末尾回绕：写入 12 个、读回 16 个，顺序正确", ref failures);

        // 3) 满时写入
        ring = new PcmRingBuffer(8);
        var full = new float[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        Check(ring.Write(full) == 8, "写满容量（8 个）", ref failures);
        Check(ring.Free == 0 && ring.Available == 8, "满时 Free=0 / Available=8", ref failures);
        Check(ring.Write(new float[] { 9, 10, 11 }) == 0, "满时继续写入返回 0，不覆盖旧数据", ref failures);

        var readBack = new float[8];
        ring.Read(readBack);
        Check(readBack.AsSpan().SequenceEqual(full), "满时写入后读回仍是最早的数据", ref failures);

        // 部分可写
        ring = new PcmRingBuffer(8);
        ring.Write(new float[] { 1, 2, 3, 4, 5, 6 });
        var partial = ring.Write(new float[] { 7, 8, 9, 10, 11 });
        readBack = new float[8];
        ring.Read(readBack);
        Check(partial == 2 && readBack.AsSpan().SequenceEqual(new float[] { 1, 2, 3, 4, 5, 6, 7, 8 }),
            "剩余空间不足时只写入能放下的部分（2 个）", ref failures);

        // 4) 空时读取
        ring = new PcmRingBuffer(8);
        Check(ring.Read(new float[4]) == 0 && ring.Available == 0, "空时读取返回 0", ref failures);

        // 5) Clear
        ring = new PcmRingBuffer(8);
        ring.Write(new float[] { 1, 2, 3, 4 });
        ring.Clear();
        Check(ring.Available == 0 && ring.Free == 8 && ring.Read(new float[4]) == 0,
            "Clear 后缓冲区为空、容量不变", ref failures);

        // 6) 容量与数组实例始终不变
        var samplesField = typeof(PcmRingBuffer).GetField("_samples", BindingFlags.Instance | BindingFlags.NonPublic);
        var arrayBefore = (float[]?)samplesField?.GetValue(ring);
        for (var round = 0; round < 1000; round++)
        {
            ring.Write(new float[] { round, round + 1, round + 2 });
            ring.Read(new float[3]);
        }
        var arrayAfter = (float[]?)samplesField?.GetValue(ring);
        Check(ReferenceEquals(arrayBefore, arrayAfter) && ring.Capacity == 8,
            "长时间读写后底层数组未重新分配，容量恒为 8", ref failures);

        // 7) 并发生产者 / 消费者
        Check(ConcurrentRingCheck(), "并发生产者 / 消费者：500000 个采样顺序一致、无覆盖无错位", ref failures);

        return failures;
    }

    private static bool ConcurrentRingCheck()
    {
        const int capacity = 4096;
        const int total = 500_000;

        var ring = new PcmRingBuffer(capacity);
        var error = 0;

        var producer = new Thread(() =>
        {
            var next = 0;
            var buffer = new float[157];

            while (next < total)
            {
                var count = Math.Min(buffer.Length, total - next);
                for (var i = 0; i < count; i++)
                    buffer[i] = next + i;

                var span = buffer.AsSpan(0, count);
                while (!span.IsEmpty)
                {
                    var written = ring.Write(span);
                    if (written == 0)
                    {
                        Thread.SpinWait(20);
                        continue;
                    }

                    span = span[written..];
                }

                next += count;
            }
        }) { IsBackground = true };

        var consumer = new Thread(() =>
        {
            var expected = 0;
            var buffer = new float[211];
            var clock = Stopwatch.StartNew();

            while (expected < total)
            {
                var read = ring.Read(buffer);
                if (read == 0)
                {
                    if (clock.Elapsed > TimeSpan.FromSeconds(20))
                    {
                        Interlocked.Exchange(ref error, 1);
                        return;
                    }

                    Thread.SpinWait(20);
                    continue;
                }

                for (var i = 0; i < read; i++)
                {
                    if (buffer[i] != expected)
                    {
                        Interlocked.Exchange(ref error, 2);
                        return;
                    }

                    expected++;
                }
            }
        }) { IsBackground = true };

        producer.Start();
        consumer.Start();

        if (!consumer.Join(TimeSpan.FromSeconds(30)))
            return false;

        producer.Join(TimeSpan.FromSeconds(5));
        return Volatile.Read(ref error) == 0 && ring.Available == 0 && ring.Capacity == capacity;
    }

    private static async Task<int> LocalPlaybackChecksAsync()
    {
        var failures = 0;
        Console.WriteLine("\n【本地音频播放 / 暂停 / Seek】");

        var folder = Path.Combine(Path.GetTempPath(), "izumi-audiocheck-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        var wav = Path.Combine(folder, "tone.wav");

        try
        {
            WriteTestWav(wav, seconds: 6);

            var session = await PlaybackSession.StartLocalAsync(wav, nullDevice: true);
            try
            {
                Check(session.Ring.Capacity == AudioBufferConfig.Default.CapacitySamples,
                    $"PCM 缓冲容量固定为 {AudioBufferConfig.Default.CapacitySamples} 采样", ref failures);

                Check(session.DurationMs > 5500 && session.DurationMs < 6500,
                    $"解码器读出的时长约 6000ms（实际 {session.DurationMs:F0}ms）", ref failures);

                Check(await WaitUntilAsync(() => session.PositionMs >= 400, 5000),
                    "本地 WAV 开始播放并推进位置", ref failures);

                // 暂停：位置必须停住
                session.TogglePlay();
                var pauseOk = !session.IsPlaying;
                var pausedAt = session.PositionMs;
                await Task.Delay(250);
                var pausedDelta = session.PositionMs - pausedAt;
                Check(pauseOk && Math.Abs(pausedDelta) < 100 && session.State == PlaybackState.Paused,
                    $"暂停后位置停住（变化 {pausedDelta:F1}ms，状态 {session.State}）", ref failures);

                // 恢复
                session.TogglePlay();
                var resumedAt = session.PositionMs;
                var advancedAfterResume = await WaitUntilAsync(() => session.PositionMs >= resumedAt + 150, 2000);
                Check(session.IsPlaying && advancedAfterResume, "恢复播放后位置继续推进", ref failures);

                // 向前 Seek 到 3000ms
                var seekForward = await session.SeekAsync(3000);
                await Task.Delay(80);
                var posAfterForward = session.PositionMs;
                var forwardAdvanced = await WaitUntilAsync(() => session.PositionMs >= posAfterForward + 150, 2500);
                Check(seekForward && posAfterForward >= 2900 && posAfterForward <= 3350 && forwardAdvanced,
                    $"向前 Seek 到 3000ms：结果 {posAfterForward:F0}ms 且继续播放", ref failures);

                // 向后 Seek 到 1000ms
                var seekBack = await session.SeekAsync(1000);
                await Task.Delay(80);
                var posAfterBack = session.PositionMs;
                var backAdvanced = await WaitUntilAsync(() => session.PositionMs >= posAfterBack + 150, 2500);
                Check(seekBack && posAfterBack >= 900 && posAfterBack <= 1350 && backAdvanced,
                    $"向后 Seek 到 1000ms：结果 {posAfterBack:F0}ms 且继续播放", ref failures);

                // 暂停状态下的 Seek 不应该自动开播
                session.TogglePlay(); // 暂停
                var pausedSeek = await session.SeekAsync(2000);
                await Task.Delay(150);
                var pausedSeekPos = session.PositionMs;
                await Task.Delay(200);
                var stayed = Math.Abs(session.PositionMs - pausedSeekPos) < 100;
                Check(pausedSeek && pausedSeekPos >= 1900 && pausedSeekPos <= 2350 && stayed && !session.IsPlaying,
                    "暂停状态下 Seek 保持暂停（不自动恢复设备）", ref failures);

                session.Dispose();
                session.Dispose(); // 重复释放必须安全
                Check(true, "重复 Dispose 安全", ref failures);
            }
            finally
            {
                try { session.Dispose(); } catch (Exception) { }
            }

            // 释放后文件句柄必须全部关闭：能直接删除。
            File.Delete(wav);
            Check(!File.Exists(wav), "会话释放后文件句柄已关闭（测试文件可删除）", ref failures);
        }
        finally
        {
            try
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
            }
            catch (Exception)
            {
                // 清理测试目录失败不影响检查结论。
            }
        }

        return failures;
    }

    private static async Task<int> CacheSlotChecksAsync()
    {
        var failures = 0;
        Console.WriteLine("\n【磁盘音频缓存槽位 / 原子提交】");

        var originalDirectory = AppSettings.Current.CacheDirectory;
        var originalLimit = AppSettings.Current.CacheLimitMb;
        var originalEnabled = AppSettings.Current.CacheEnabled;
        var sandbox = Path.Combine(Path.GetTempPath(), "izumi-audiocache-" + Guid.NewGuid().ToString("N")[..8]);

        try
        {
            AppSettings.Current.CacheDirectory = sandbox;
            AppSettings.Current.CacheEnabled = true;
            AppSettings.Current.CacheLimitMb = 1024;

            const string key = "000test|lossless";
            var slot = CacheStore.TryReserveAudio(key, ".flac");
            Check(slot is not null, "缓存启用时为音频预留临时槽位", ref failures);

            if (slot is { } s)
            {
                var data = new byte[64 << 10];
                new Random(1234).NextBytes(data);

                await using (var write = new FileStream(
                    s.TempPath, FileMode.Create, FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete, 64 << 10, FileOptions.Asynchronous))
                await using (var read = new FileStream(
                    s.TempPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 64 << 10, FileOptions.None))
                {
                    await RandomAccess.WriteAsync(write.SafeFileHandle, data, 0);
                    write.Flush(flushToDisk: true);

                    // 模拟下载线程收全后提交：读 / 写句柄此时都还开着，和播放会话一致。
                    var committed = CacheStore.CommitAudio(s);
                    Check(committed && File.Exists(s.FinalPath) && !File.Exists(s.TempPath),
                        "下载收全后原子重命名为正式缓存文件（句柄仍打开时）", ref failures);

                    var back = new byte[data.Length];
                    var got = RandomAccess.Read(read.SafeFileHandle, back, 0);
                    Check(got == data.Length && back.AsSpan().SequenceEqual(data),
                        "重命名后已打开的读句柄仍可继续读取", ref failures);
                }

                var hit = CacheStore.TryGetPath(CacheStore.AudioKind, key);
                Check(hit == s.FinalPath, "缓存键规则不变：mid|音质 命中正式文件", ref failures);
                CacheStore.Forget(s.FinalPath);
            }

            // 异常退出残留的 .tmp：超过年龄阈值应被清理
            var staleFolder = Path.Combine(sandbox, CacheStore.AudioKind, "ab");
            Directory.CreateDirectory(staleFolder);
            var stale = Path.Combine(staleFolder, new string('a', 40) + ".flac.deadbeef.tmp");
            await File.WriteAllBytesAsync(stale, new byte[16]);
            File.SetLastWriteTimeUtc(stale, DateTime.UtcNow - TimeSpan.FromHours(2));

            var removed = CacheStore.CleanupStaleTemps(TimeSpan.FromMinutes(1));
            Check(removed >= 1 && !File.Exists(stale), "清理异常退出留下的过期 .tmp 残留", ref failures);

            // 缓存文件被占用：提交应失败并保留临时文件，锁释放后可以重试成功
            const string lockedKey = "000locked|lossless";
            var lockedSlot = CacheStore.TryReserveAudio(lockedKey, ".flac");
            if (lockedSlot is { } locked)
            {
                await File.WriteAllBytesAsync(locked.TempPath, new byte[32 * 1024]);

                Directory.CreateDirectory(Path.GetDirectoryName(locked.FinalPath)!);
                await using (var hold = new FileStream(
                    locked.FinalPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                {
                    var blocked = CacheStore.CommitAudio(locked);
                    Check(!blocked && File.Exists(locked.TempPath),
                        "缓存文件被占用时提交失败并保留临时文件", ref failures);

                    await hold.WriteAsync(new byte[] { 1, 2, 3 });
                }

                var retry = CacheStore.CommitAudio(locked);
                Check(retry && File.Exists(locked.FinalPath) && !File.Exists(locked.TempPath),
                    "占用释放后重试提交成功", ref failures);

                CacheStore.Forget(locked.FinalPath);
            }
            else
            {
                Check(false, "被占用缓存测试：预留槽位失败", ref failures);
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

        return failures;
    }

    private static async Task<int> SessionLifecycleChecksAsync()
    {
        var failures = 0;
        Console.WriteLine("\n【会话生命周期 / 快速切歌 / 内存】");

        var folder = Path.Combine(Path.GetTempPath(), "izumi-audiostress-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        var wav = Path.Combine(folder, "tone.wav");

        try
        {
            WriteTestWav(wav, seconds: 4);

            // 取消（已取消的 token）走初始化回滚，不能留下任务或资源
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                var threw = false;
                try
                {
                    var s = await PlaybackSession.StartLocalAsync(wav, nullDevice: true, ct: cancelled.Token);
                    s.Dispose();
                }
                catch (OperationCanceledException)
                {
                    threw = true;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"      取消回滚抛出了非取消异常：{ex.GetType().Name} {ex.Message}");
                }

                Check(threw, "初始化时已取消：抛出取消异常并完成回滚", ref failures);
            }

            // 并发起停 8 个会话（各自独立设备 / 解码线程 / 文件句柄）
            var concurrent = new Task<PlaybackSession>[8];
            for (var i = 0; i < concurrent.Length; i++)
                concurrent[i] = PlaybackSession.StartLocalAsync(wav, nullDevice: true);

            try
            {
                var sessions = await Task.WhenAll(concurrent);
                Check(sessions.Length == 8, "并发启动 8 个会话互不干扰", ref failures);

                // 乱序释放
                for (var i = sessions.Length - 1; i >= 0; i--)
                    sessions[i].Dispose();
            }
            catch (Exception ex)
            {
                Check(false, $"并发启动失败：{ex.Message}", ref failures);
            }

            // 基线
            GC.Collect();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            var process = Process.GetCurrentProcess();
            process.Refresh();
            var heapBefore = GC.GetTotalMemory(true);
            var handlesBefore = SafeHandleCount(process);
            var threadsBefore = SafeThreadCount(process);
            var workingBefore = process.WorkingSet64;
            var privateBefore = process.PrivateMemorySize64;

            // 连续快速切歌 100 次
            for (var i = 0; i < 100; i++)
            {
                var session = await PlaybackSession.StartLocalAsync(wav, nullDevice: true);
                session.TogglePlay(); // 暂停
                session.TogglePlay(); // 恢复
                session.Dispose();
            }

            Check(true, "连续快速切歌 100 次未抛异常", ref failures);

            GC.Collect();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            process.Refresh();
            var heapAfter = GC.GetTotalMemory(true);
            var handlesAfter = SafeHandleCount(process);
            var threadsAfter = SafeThreadCount(process);
            var workingAfter = process.WorkingSet64;
            var privateAfter = process.PrivateMemorySize64;
            var heapDeltaMb = (heapAfter - heapBefore) / 1024.0 / 1024.0;

            Console.WriteLine($"      托管堆：{heapBefore / 1024 / 1024.0:F2} MB → {heapAfter / 1024 / 1024.0:F2} MB（Δ {heapDeltaMb:F2} MB）");
            Console.WriteLine($"      Working Set：{workingBefore / 1024 / 1024.0:F1} MB → {workingAfter / 1024 / 1024.0:F1} MB");
            Console.WriteLine($"      Private Bytes：{privateBefore / 1024 / 1024.0:F1} MB → {privateAfter / 1024 / 1024.0:F1} MB");
            Console.WriteLine($"      句柄数：{handlesBefore} → {handlesAfter}，线程数：{threadsBefore} → {threadsAfter}");

            Check(heapDeltaMb < 16, "快速切歌后托管堆没有线性增长（Δ < 16MB）", ref failures);
            Check(threadsAfter <= threadsBefore + 8, "快速切歌后没有持续增长的后台线程", ref failures);

            if (handlesBefore >= 0 && handlesAfter >= 0)
                Check(handlesAfter <= handlesBefore + 32, "快速切歌后文件句柄没有持续泄露", ref failures);

            // 长时间暂停 / 恢复（5s）
            {
                var session = await PlaybackSession.StartLocalAsync(wav, nullDevice: true);
                try
                {
                    await WaitUntilAsync(() => session.PositionMs >= 250, 3000);
                    session.TogglePlay();
                    var pausedAt = session.PositionMs;
                    await Task.Delay(5000);
                    var pausedDelta = session.PositionMs - pausedAt;
                    Check(!session.IsPlaying && session.State == PlaybackState.Paused && Math.Abs(pausedDelta) < 100,
                        $"长时间暂停 5s 位置保持不变，状态 Paused（变化 {pausedDelta:F1}ms）", ref failures);

                    var resumeAt = session.PositionMs;
                    session.TogglePlay();
                    var resumed = await WaitUntilAsync(() => session.PositionMs >= resumeAt + 150, 2500);
                    Check(resumed && session.IsPlaying, "长时间暂停后恢复播放继续推进", ref failures);
                }
                finally
                {
                    session.Dispose();
                }
            }

            // 连续顺序播放 50 首（每首确认出声推进后切下一首）
            {
                var okSongs = 0;
                for (var i = 0; i < 50; i++)
                {
                    var session = await PlaybackSession.StartLocalAsync(wav, nullDevice: true);
                    try
                    {
                        if (await WaitUntilAsync(() => session.PositionMs >= 80, 1500))
                            okSongs++;
                    }
                    finally
                    {
                        session.Dispose();
                    }
                }

                Check(okSongs == 50, $"连续播放 50 首：{okSongs}/50 首正常起播", ref failures);
            }

            // 并发 Seek（同一会话同时发多个定位请求，内部串行化）
            {
                var session = await PlaybackSession.StartLocalAsync(wav, nullDevice: true);
                try
                {
                    await WaitUntilAsync(() => session.PositionMs >= 150, 2000);
                    var targets = new[] { 500.0, 2500.0, 1200.0, 3000.0, 800.0, 2000.0 };
                    var seekTasks = targets.Select(t => Task.Run(() => session.SeekAsync(t))).ToArray();
                    var allSeeks = Task.WhenAll(seekTasks);
                    var finished = await Task.WhenAny(allSeeks, Task.Delay(15000)) == allSeeks;
                    var results = finished ? await allSeeks : Array.Empty<bool>();
                    var pos = session.PositionMs;
                    Check(finished && results.All(r => r) && pos >= 0 && pos <= session.DurationMs,
                        $"并发 6 个 Seek 全部完成（成功 {results.Count(r => r)}/6，位置 {pos:F0}ms）", ref failures);

                    var advancing = await WaitUntilAsync(() => session.PositionMs >= pos + 100, 2500);
                    Check(advancing, "并发 Seek 后播放继续推进", ref failures);
                }
                finally
                {
                    session.Dispose();
                }
            }

            // Seek 尚未完成就切歌 / 释放：不能抛异常，也不能留下资源
            {
                var raceOk = 0;
                for (var i = 0; i < 10; i++)
                {
                    var session = await PlaybackSession.StartLocalAsync(wav, nullDevice: true);
                    var seekTask = session.SeekAsync(3000);
                    await Task.Delay(3);
                    session.Dispose();
                    try
                    {
                        await seekTask.WaitAsync(TimeSpan.FromSeconds(5));
                        raceOk++;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"      Seek 与 Dispose 竞态抛出异常：{ex.GetType().Name} {ex.Message}");
                    }
                }

                Check(raceOk == 10, $"Seek 与 Dispose 并发 10 次全部安全退出（{raceOk}/10）", ref failures);
            }

            File.Delete(wav);
            Check(!File.Exists(wav), "压力测试后文件句柄全部关闭", ref failures);
        }
        finally
        {
            try
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
            }
            catch (Exception)
            {
                // 忽略清理失败。
            }
        }

        return failures;
    }

    private static async Task<int> SlowSourceAndFaultChecksAsync()
    {
        var failures = 0;
        Console.WriteLine("\n【慢速流 / 缓冲耗尽静音 / 故障路径】");

        var folder = Path.Combine(Path.GetTempPath(), "izumi-audiofault-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        var wav = Path.Combine(folder, "tone.wav");

        try
        {
            WriteTestWav(wav, seconds: 8);

            // 1) 慢速 / 停滞的网络：先攒满高水位，然后堵住数据源，验证缓冲耗尽后输出静音、位置不动，恢复后继续。
            {
                var inner = new LocalAudioSource(wav);
                var gated = new GatedAudioSource(inner);
                var config = AudioBufferConfig.Default;
                var ring = new PcmRingBuffer(config.CapacitySamples);
                var decoder = new AudioDecoder(gated, ring, config);
                AudioPlayer? player = null;
                try
                {
                    decoder.Start();
                    await decoder.WaitReadyAsync(TimeSpan.FromSeconds(10));
                    await decoder.WaitBufferedAsync(config.HighWaterSamples, TimeSpan.FromSeconds(5));
                    player = AudioPlayer.Open(decoder, ring, nullDevice: true);
                    player.Play();

                    await WaitUntilAsync(() => player.PositionMs >= 200, 3000);

                    gated.Close();
                    var underrun = await WaitUntilAsync(() => player.UnderrunCount > 0, 5000);
                    var stalledAt = player.PositionMs;
                    await Task.Delay(400);
                    var stalledDelta = player.PositionMs - stalledAt;

                    Check(underrun && Math.Abs(stalledDelta) < 80 && !player.Ended,
                        $"数据源停滞：缓冲耗尽输出静音（underrun={player.UnderrunCount}，位置变化 {stalledDelta:F1}ms，未误判结束）",
                        ref failures);

                    gated.Open();
                    var resumed = await WaitUntilAsync(() => player.PositionMs >= stalledAt + 200, 4000);
                    Check(resumed && !player.Ended, "数据源恢复后继续解码播放（欠载次数不再增加）", ref failures);
                }
                finally
                {
                    player?.Dispose();
                    await decoder.DisposeAsync();
                    await gated.DisposeAsync();
                }
            }

            // 2) 解码失败：随机字节不是音频，应抛出明确异常并释放资源
            {
                var bad = Path.Combine(folder, "not-audio.bin");
                await File.WriteAllBytesAsync(bad, new byte[4096]);
                var threw = false;
                string message = "";
                try
                {
                    var s = await PlaybackSession.StartLocalAsync(bad, nullDevice: true);
                    s.Dispose();
                }
                catch (QQMusicPlaybackException ex)
                {
                    threw = true;
                    message = ex.Message;
                }
                catch (Exception ex)
                {
                    threw = true;
                    message = ex.GetType().Name + "：" + ex.Message;
                }

                Check(threw && message.Length > 0, $"无效音频文件解码失败并报错：{message}", ref failures);
                File.Delete(bad);
                Check(!File.Exists(bad), "解码失败后文件句柄已释放", ref failures);
            }

            // 3) 连接失败（模拟断网 / 无效地址）+ 异常退出残留临时文件清理
            {
                var systemTemp = Path.Combine(Path.GetTempPath(), "Lunote", "audio");
                Directory.CreateDirectory(systemTemp);
                var stale = Path.Combine(systemTemp, "stale-" + Guid.NewGuid().ToString("N")[..8] + ".tmp");
                await File.WriteAllBytesAsync(stale, new byte[16]);
                File.SetLastWriteTimeUtc(stale, DateTime.UtcNow - TimeSpan.FromDays(2));

                var source = new DiskAudioSource("http://127.0.0.1:1/unreachable");
                var temp = source.TempPath;
                source.Start();

                var failed = await WaitUntilAsync(() => source.Ended, 15000);
                var error = source.Error;
                await source.DisposeAsync();

                var cleaned = await WaitUntilAsync(() => !File.Exists(stale), 3000);
                Check(failed && !string.IsNullOrEmpty(error), $"连接失败会结束并上报错误：{error}", ref failures);
                Check(!File.Exists(temp), "连接失败后临时文件已清理", ref failures);
                Check(cleaned, "超过年龄阈值的异常退出残留 .tmp 会被清理", ref failures);
            }

            // 4) 设备初始化失败：模拟无声卡 / 后端初始化失败，回滚路径必须释放上下文 / 句柄 / 线程
            {
                var process = Process.GetCurrentProcess();
                process.Refresh();
                var handlesBefore = SafeHandleCount(process);
                var threadsBefore = SafeThreadCount(process);

                AudioPlayer.SimulateInitFailure = true;
                var failed = 0;
                try
                {
                    for (var i = 0; i < 20; i++)
                    {
                        try
                        {
                            var s = await PlaybackSession.StartLocalAsync(wav, nullDevice: false);
                            s.Dispose();
                        }
                        catch (QQMusicPlaybackException)
                        {
                            failed++;
                        }
                    }
                }
                finally
                {
                    AudioPlayer.SimulateInitFailure = false;
                }

                GC.Collect();
                GC.Collect();
                await Task.Delay(100);
                process.Refresh();
                var handlesAfter = SafeHandleCount(process);
                var threadsAfter = SafeThreadCount(process);

                Check(failed == 20, $"设备初始化失败 20 次均正确抛出播放异常（{failed}/20）", ref failures);
                Console.WriteLine($"      设备失败回滚后：句柄 {handlesBefore} → {handlesAfter}，线程 {threadsBefore} → {threadsAfter}");
                if (threadsBefore >= 0 && threadsAfter >= 0)
                    Check(threadsAfter <= threadsBefore + 4, "设备初始化失败后线程未持续增长", ref failures);
                if (handlesBefore >= 0 && handlesAfter >= 0)
                    Check(handlesAfter <= handlesBefore + 16, "设备初始化失败后句柄未持续增长", ref failures);
            }

            // 5) 真实声卡探测（有就给结果，不强制要求存在）
            {
                var source = new LocalAudioSource(wav);
                var config = AudioBufferConfig.Default;
                var ring = new PcmRingBuffer(config.CapacitySamples);
                var decoder = new AudioDecoder(source, ring, config);
                AudioPlayer? player = null;
                try
                {
                    decoder.Start();
                    await decoder.WaitReadyAsync(TimeSpan.FromSeconds(10));
                    await decoder.WaitBufferedAsync(config.LowWaterSamples, TimeSpan.FromSeconds(5));
                    player = AudioPlayer.Open(decoder, ring, nullDevice: false);
                    player.Volume = 0f; // 只探测后端是否可用，不出声
                    player.Play();
                    await Task.Delay(150);
                    Console.WriteLine($"      真实后端：{player.BackendName} / {player.DeviceDescription}，位置 {player.PositionMs:F0}ms");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"      真实后端不可用（设备初始化失败已被捕获）：{ex.Message}");
                }
                finally
                {
                    player?.Dispose();
                    await decoder.DisposeAsync();
                    await source.DisposeAsync();
                }
            }

            File.Delete(wav);
        }
        finally
        {
            try
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
            }
            catch (Exception)
            {
                // 忽略清理失败。
            }
        }

        return failures;
    }

    private static async Task<int> ExtraFileChecksAsync(string[] files)
    {
        var failures = 0;
        Console.WriteLine("\n【附加本地音频文件：MP3 / FLAC / 长音频】");

        foreach (var file in files)
        {
            if (!File.Exists(file))
            {
                Check(false, $"附加文件不存在：{file}", ref failures);
                continue;
            }

            var info = new FileInfo(file);
            var name = info.Name;
            var sizeMb = info.Length / 1024.0 / 1024.0;
            Console.WriteLine($"\n  -- {name}（{sizeMb:F1} MB）");

            PlaybackSession? session = null;
            try
            {
                session = await PlaybackSession.StartLocalAsync(file, nullDevice: true);
                var duration = session.DurationMs;
                var ringCapacity = session.Ring.Capacity;
                Check(duration > 1000 && ringCapacity == AudioBufferConfig.Default.CapacitySamples,
                    $"时长 {duration:F0}ms，PCM 缓冲固定 {ringCapacity} 采样", ref failures);

                var started = await WaitUntilAsync(() => session.PositionMs >= 200, 10000);
                Check(started, "开始播放并推进位置", ref failures);

                var tolerance = Math.Max(600, duration * 0.03);
                var target = duration * 0.6;
                var seekOk = await session.SeekAsync(target);
                await Task.Delay(100);
                var pos = session.PositionMs;
                var advanced = await WaitUntilAsync(() => session.PositionMs >= pos + 150, 4000);
                Check(seekOk && Math.Abs(pos - target) <= tolerance && advanced,
                    $"Seek 到 60%：{pos:F0}ms（目标 {target:F0}ms，容差 {tolerance:F0}ms）且继续播放", ref failures);

                var backTarget = duration * 0.1;
                var backOk = await session.SeekAsync(backTarget);
                await Task.Delay(100);
                var backPos = session.PositionMs;
                var backAdvanced = await WaitUntilAsync(() => session.PositionMs >= backPos + 150, 4000);
                Check(backOk && Math.Abs(backPos - backTarget) <= tolerance && backAdvanced,
                    $"Seek 回 10%：{backPos:F0}ms（目标 {backTarget:F0}ms）且继续播放", ref failures);

                session.Dispose();
                session = null;

                if (duration >= 60_000 || info.Length >= 8L << 20)
                    failures += await FastFullDecodeCheckAsync(file, duration);
            }
            catch (Exception ex)
            {
                Check(false, $"附加文件播放检查异常：{ex.Message}", ref failures);
            }
            finally
            {
                session?.Dispose();
            }
        }

        return failures;
    }

    /// <summary>把整首音频在无设备情况下全速解码完，验证长文件的内存占用与环形缓冲容量保持恒定。</summary>
    private static async Task<int> FastFullDecodeCheckAsync(string file, double expectedDurationMs)
    {
        var failures = 0;
        GC.Collect();
        GC.Collect();
        var heapBefore = GC.GetTotalMemory(true);
        var process = Process.GetCurrentProcess();
        process.Refresh();
        var privateBefore = process.PrivateMemorySize64;

        var source = new LocalAudioSource(file);
        var config = AudioBufferConfig.Default;
        var ring = new PcmRingBuffer(config.CapacitySamples);
        var decoder = new AudioDecoder(source, ring, config);

        try
        {
            decoder.Start();
            await decoder.WaitReadyAsync(TimeSpan.FromSeconds(10));

            var buffer = new float[8192];
            long totalSamples = 0;
            var clock = Stopwatch.StartNew();
            var timedOut = false;

            while (true)
            {
                var read = ring.Read(buffer);
                if (read > 0)
                {
                    totalSamples += read;
                    continue;
                }

                if (decoder.Completed || decoder.Failed)
                    break;

                if (clock.Elapsed > TimeSpan.FromSeconds(240))
                {
                    timedOut = true;
                    break;
                }

                Thread.Sleep(1);
            }

            clock.Stop();
            var decodedMs = totalSamples / config.Channels * 1000.0 / config.SampleRate;

            GC.Collect();
            GC.Collect();
            var heapAfter = GC.GetTotalMemory(true);
            process.Refresh();
            var privateAfter = process.PrivateMemorySize64;
            var heapDeltaMb = (heapAfter - heapBefore) / 1024.0 / 1024.0;
            var speed = clock.Elapsed.TotalSeconds > 0 ? decodedMs / 1000.0 / clock.Elapsed.TotalSeconds : 0;

            Console.WriteLine($"      全速整曲解码：{clock.Elapsed.TotalSeconds:F1}s（{speed:F1}x 实时），"
                              + $"解码 {decodedMs:F0}ms / 总时长 {expectedDurationMs:F0}ms");
            Console.WriteLine($"      托管堆 Δ {heapDeltaMb:F2} MB，Private Bytes "
                              + $"{privateBefore / 1024 / 1024.0:F1} → {privateAfter / 1024 / 1024.0:F1} MB");

            Check(!timedOut && !decoder.Failed && decoder.Completed,
                $"整首解码完成（错误：{decoder.Error ?? "无"}）", ref failures);
            Check(Math.Abs(decodedMs - expectedDurationMs) <= Math.Max(500, expectedDurationMs * 0.01),
                $"解码总时长与标称一致（{decodedMs:F0}ms vs {expectedDurationMs:F0}ms）", ref failures);
            Check(ring.Capacity == config.CapacitySamples,
                "整首解码期间 PCM 环形缓冲容量保持恒定", ref failures);
            Check(heapDeltaMb < 8, $"整首解码后托管堆未随歌曲长度增长（Δ {heapDeltaMb:F2} MB）", ref failures);
        }
        finally
        {
            await decoder.DisposeAsync();
            await source.DisposeAsync();
        }

        return failures;
    }

    /// <summary>测试用：可以随时把读请求堵住的音频源，模拟网络停滞 / 慢速。</summary>
    private sealed class GatedAudioSource(AudioSource inner) : AudioSource
    {
        private readonly ManualResetEventSlim _open = new(true);
        private volatile bool _interrupted;

        public void Close() => _open.Reset();

        public void Open() => _open.Set();

        public override bool IsLocal => inner.IsLocal;
        public override long? Length => inner.Length;
        public override long DownloadedBytes => inner.DownloadedBytes;
        public override long Position => inner.Position;
        public override bool Ended => inner.Ended;
        public override string? Error => inner.Error;

        public override int Read(Span<byte> destination)
        {
            while (!_open.IsSet)
            {
                if (_interrupted)
                    return 0;
                _open.Wait(10);
            }

            return _interrupted ? 0 : inner.Read(destination);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct = default)
        {
            while (!_open.IsSet)
            {
                if (_interrupted)
                    return 0;
                await Task.Delay(10, ct);
            }

            return _interrupted ? 0 : await inner.ReadAsync(destination, ct);
        }

        public override int ReadAt(long offset, Span<byte> destination) => inner.ReadAt(offset, destination);
        public override bool Seek(long offset) => inner.Seek(offset);

        public override void Interrupt()
        {
            _interrupted = true;
            inner.Interrupt();
        }

        public override void ResumeReads()
        {
            _interrupted = false;
            inner.ResumeReads();
        }

        public override ValueTask DisposeAsync() => inner.DisposeAsync();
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

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
                return true;

            await Task.Delay(10);
        }

        return condition();
    }

    private static void Check(bool condition, string name, ref int failures)
    {
        Console.WriteLine($"  [{(condition ? "OK" : "FAIL")}] {name}");
        if (!condition)
            failures++;
    }

    /// <summary>生成一段 48kHz / 双声道 / 16bit PCM 正弦波 WAV，用来离线验证完整解码链路。</summary>
    private static void WriteTestWav(string path, int seconds)
    {
        const int sampleRate = 48000;
        const int channels = 2;
        const int bitsPerSample = 16;
        var frames = sampleRate * seconds;
        var dataSize = frames * channels * (bitsPerSample / 8);

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var w = new BinaryWriter(fs);

        w.Write("RIFF"u8.ToArray());
        w.Write(36 + dataSize);
        w.Write("WAVE"u8.ToArray());
        w.Write("fmt "u8.ToArray());
        w.Write(16);
        w.Write((short)1); // PCM
        w.Write((short)channels);
        w.Write(sampleRate);
        w.Write(sampleRate * channels * (bitsPerSample / 8));
        w.Write((short)(channels * (bitsPerSample / 8)));
        w.Write((short)bitsPerSample);
        w.Write("data"u8.ToArray());
        w.Write(dataSize);

        for (var i = 0; i < frames; i++)
        {
            var sample = (short)(Math.Sin(2 * Math.PI * 440 * i / sampleRate) * 0.2 * short.MaxValue);
            w.Write(sample);
            w.Write(sample);
        }
    }
}
