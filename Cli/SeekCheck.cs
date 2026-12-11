using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using IzumiMusic.ViewModels;
using IzumiMusic.Views.Controls;

namespace IzumiMusic.Cli;

/// <summary>
/// 验证进度条跳转：播一首，跳到一半，再跳回开头，看播放位置有没有真的跟过去。
///
/// 只比较 PositionText 不够——它是根据解码器的帧数算的，seek 成功后会直接改写它，
/// 所以这里还要求跳过去之后位置仍在正常往前走、而且没有落到「已播完」。
/// </summary>
public static class SeekCheck
{
    public static async Task<int> RunAsync(Window window, MainViewModel vm, string query)
    {
        vm.Query = query;
        Console.WriteLine($"搜索「{query}」…");
        await vm.SearchCommand.ExecuteAsync(null);
        await Task.Delay(400);

        var rows = vm.Tracks;
        if (rows.Count == 0)
        {
            for (var i = 0; i < 200 && vm.IsBusy; i++)
                await Task.Delay(200);

            await vm.ShowPageAsync(Models.MusicPage.Home);
            for (var i = 0; i < 200 && vm.IsBusy; i++)
                await Task.Delay(200);
            rows = vm.Tracks;
        }

        var row = rows.FirstOrDefault(r => !r.NeedsVip);
        if (row is null)
        {
            Console.WriteLine("没有可匿名试听的曲目。");
            return 1;
        }

        var duration = row.Track.DurationMs;
        Console.WriteLine($"播放：{row.Title}（{row.Duration}，{duration / 1000.0:F0}s）");
        await vm.PlayCommand.ExecuteAsync(row);

        for (var i = 0; i < 60 && vm.PositionText == "0:00"; i++)
            await Task.Delay(200);
        await Task.Delay(1200);

        Console.WriteLine($"起点：{vm.PositionText}（{vm.Progress:P0}）");

        // 直接调命令能过，不代表界面上那条进度条接上了命令——看一下绑定。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var bars = window.GetVisualDescendants().OfType<SeekBar>().ToList();
            foreach (var bar in bars)
                Console.WriteLine($"[seekbar] value={bar.Value:P0} width={bar.Bounds.Width:F0} " +
                                  $"command={(bar.SeekCommand is null ? "未绑定" : "已绑定")}");
            if (bars.Count == 0)
                Console.WriteLine("[seekbar] 播放条里没有找到 SeekBar");
        });

        // 跳到 60%
        var ok = await SeekAsync(vm, 0.6);
        await Task.Delay(1600);
        var afterFirst = vm.Progress;
        var firstText = vm.PositionText;
        Console.WriteLine($"跳到 60% 后：{firstText}（{afterFirst:P0}），Seek 返回 {ok}，状态 {vm.Status}");

        if (afterFirst < 0.5)
        {
            Console.WriteLine("跳转没有生效（位置没到 60% 附近）。");
            return 2;
        }

        // 再跳回 10%，验证往回也能跳
        var back = await SeekAsync(vm, 0.1);
        await Task.Delay(1200);
        var afterSecond = vm.Progress;
        Console.WriteLine($"跳回 10% 后：{vm.PositionText}（{afterSecond:P0}），Seek 返回 {back}");

        if (afterSecond > 0.25)
        {
            Console.WriteLine("往回跳失败。");
            return 3;
        }

        // 跳过去之后要继续出声：过一会儿位置还在涨。
        var before = vm.Progress;
        await Task.Delay(1200);
        Console.WriteLine($"继续播放：{vm.PositionText}（{vm.Progress:P0}）");

        if (vm.Progress <= before)
        {
            Console.WriteLine("跳转后播放没有继续推进。");
            return 4;
        }

        Console.WriteLine("进度条跳转通过。");
        return 0;
    }

    private static async Task<bool> SeekAsync(MainViewModel vm, double fraction)
    {
        var before = vm.PositionText;
        await vm.SeekCommand.ExecuteAsync(fraction);

        // 定位要顺着缓冲走，给几秒钟余量；位置变了就算有结果。
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(100);
            if (vm.PositionText != before || vm.Status.Contains("定位", StringComparison.Ordinal))
                break;
        }

        return vm.PositionText != before;
    }
}
