using System;
using System.Reflection;
using System.Threading.Tasks;
using IzumiMusic.Models;
using IzumiMusic.ViewModels;

namespace IzumiMusic.Cli;

/// <summary>
/// 验证电台「无限 + 分批」：
/// 开台只取一小批（10 首），之后每推一次队尾补一批，队列一直往后长。
///
/// 只推下标、不真的等到曲尾——一首三四分钟，靠等验证不了几轮。
/// 走的是播放结束同一条续播入口（<c>ContinueRadioAsync</c>），
/// 所以能验到补货链路，但不会验「播完能不能自动触发」那一步（那一步靠 Tick，跑起来才看得见）。
/// </summary>
public static class RadioCheck
{
    /// <summary>推几轮。三轮就能跨过「翻到底 → 回第一页重筛」那道坎。</summary>
    private const int Rounds = 5;

    /// <summary>一批最多几首，和 MainViewModel.RadioBatchSize 对齐。</summary>
    private const int BatchSize = 10;

    public static async Task<int> RunAsync(MainViewModel vm)
    {
        // 等窗口真正 Loaded：提示条的宿主是在 Loaded 之后才挂上的，
        // 开台会弹一条「电台已开」，早于那一刻就会撞上还没注册的 InfoBarManager。
        await Task.Delay(800);

        var queue = typeof(MainViewModel)
            .GetField("_queue", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(vm)
            as System.Collections.Generic.List<TrackRow>;
        var indexField = typeof(MainViewModel)
            .GetField("_queueIndex", BindingFlags.Instance | BindingFlags.NonPublic);
        var continueMethod = typeof(MainViewModel)
            .GetMethod("ContinueRadioAsync", BindingFlags.Instance | BindingFlags.NonPublic);

        if (queue is null || indexField is null || continueMethod is null)
            return Fail("找不到队列 / 下标 / 续播入口");

        Console.WriteLine("开台…");
        await vm.StartRadioAsync();
        if (!vm.IsRadioMode)
            return Fail("电台没开起来");

        var count = queue.Count;
        Console.WriteLine($"电台已开：队列 {count} 首（一批 {BatchSize} 首）");

        if (count > BatchSize)
            return Fail($"开台不该一次取这么多：{count} 首");

        // 起播必须是队列第一首。曾经为了绕开会员曲去「挑一首能放的」，
        // 结果会员自己也被跳过——用户看到的就是「点了电台，第一首没放，直接从第二首开始」，
        // 而且 _queueIndex 还停在 0，点「下一首」会原地重播第二首。
        if (vm.CurrentTrack is { } started)
        {
            if (!ReferenceEquals(started, queue[0]))
                return Fail($"起播不是第一首：正在放「{started.Title}」，队列首是「{queue[0].Title}」");

            if ((int?)indexField.GetValue(vm) != 0)
                return Fail($"起播是队列第一首，但下标不是 0（{indexField.GetValue(vm)}）");

            // 行首那三根律动条靠 IsPlayingNow 决定跳还是冻。
            if (!queue[0].IsPlayingNow)
                return Fail("第一首在放，但 IsPlayingNow 没打开（律动条不会跳）");
        }
        else
        {
            Console.WriteLine("（第一首没能播起来，跳过起播位置断言）");
        }

        for (var round = 1; round <= Rounds; round++)
        {
            // 推到「只剩几首」的位置，和真实播到队尾时的状态一致。
            var target = Math.Max(0, queue.Count - 3);
            indexField.SetValue(vm, target);

            var task = continueMethod.Invoke(vm, null) as Task;
            if (task is null)
                return Fail("续播入口没有返回 Task");
            await task;

            // 续播会真的去取播放地址，给它一点时间落定。
            for (var i = 0; i < 40 && vm.Status.Contains("取播放地址", StringComparison.Ordinal); i++)
                await Task.Delay(200);

            var now = queue.Count;
            Console.WriteLine(
                $"第 {round} 轮：队列 {count} → {now} 首（+{now - count}），正在放「{vm.NowPlayingTitle}」，电台模式 {vm.IsRadioMode}");

            if (!vm.IsRadioMode)
                return Fail("续播之后电台模式被关掉了");
            if (now <= count)
                return Fail("这一轮没有补到新歌");
            if (now - count > BatchSize)
                return Fail($"这一轮补得太多：+{now - count}，一批应该最多 {BatchSize} 首");

            count = now;
        }

        Console.WriteLine($"检查通过：连续 {Rounds} 轮都按批补到了新歌，队列一直往后长。");
        return 0;
    }

    private static int Fail(string why)
    {
        Console.WriteLine($"检查失败：{why}");
        return 1;
    }
}
