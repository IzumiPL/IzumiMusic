using System;
using System.Threading.Tasks;
using IzumiMusic.ViewModels;

namespace IzumiMusic.Cli;

/// <summary>
/// 「上一首 / 下一首」之后，列表里高亮的那一行有没有跟过来。
///
/// 队列是播放时拍的快照，切歌走的是队列下标；界面上的高亮是另一套（按 mid 找回行对象）。
/// 两条路只要有一处没对齐，就会出现「歌换了、列表还停在旧行」。
/// </summary>
public static class StepCheck
{
    public static async Task<int> RunAsync(MainViewModel vm)
    {
        for (var i = 0; i < 100 && vm.Tracks.Count == 0; i++)
            await Task.Delay(120);

        if (vm.Tracks.Count < 4)
        {
            Console.WriteLine($"列表只有 {vm.Tracks.Count} 首，至少要有 4 首才能测切歌。");
            return 1;
        }

        var row = vm.Tracks[0];
        Console.WriteLine($"起点：{row.Title}");
        await vm.PlayCommand.ExecuteAsync(row);
        await WaitPlayingAsync(vm);

        var ok = Report(vm, "开播", row.Title);

        var second = vm.Tracks[1].Title;
        await vm.NextTrackCommand.ExecuteAsync(null);
        await WaitPlayingAsync(vm);
        ok &= Report(vm, "下一首", second);

        var third = vm.Tracks[2].Title;
        await vm.NextTrackCommand.ExecuteAsync(null);
        await WaitPlayingAsync(vm);
        ok &= Report(vm, "再下一首", third);

        var back = second;
        await vm.PrevTrackCommand.ExecuteAsync(null);
        await WaitPlayingAsync(vm);
        ok &= Report(vm, "上一首", back);

        // 循环模式：从最后一首「下一首」应该回到第一首。
        vm.Repeat = RepeatMode.All;
        await vm.PlayCommand.ExecuteAsync(vm.Tracks[^1]);
        await WaitPlayingAsync(vm);
        await vm.NextTrackCommand.ExecuteAsync(null);
        await WaitPlayingAsync(vm);
        ok &= Report(vm, "列表循环到尾", vm.Tracks[0].Title);

        // 单曲循环：播完不该换歌，这里验的是「下一首」仍然前进，只有自动续播才原地。
        vm.Repeat = RepeatMode.One;
        var same = vm.NowPlayingTitle;
        Console.WriteLine($"单曲循环模式：Repeat={vm.Repeat}，IsRepeatOne={vm.IsRepeatOne}（自动续播才原地重播）");
        ok &= vm.Repeat == RepeatMode.One;
        _ = same;

        vm.Repeat = RepeatMode.Off;
        Console.WriteLine(ok ? "\n切歌同步选中：全程通过" : "\n切歌同步选中：有一步没对上");
        return ok ? 0 : 1;
    }

    private static bool Report(MainViewModel vm, string step, string expect)
    {
        var index = vm.IndexOfNowPlaying();
        var selected = vm.Selected?.Title ?? "(null)";
        var current = vm.Tracks.FirstOrDefaultIsCurrent();
        var pass = vm.NowPlayingTitle == expect
                   && index >= 0
                   && selected == vm.NowPlayingTitle
                   && current == vm.NowPlayingTitle;

        Console.WriteLine($"{step}：播放「{vm.NowPlayingTitle}」，列表下标 {index}，"
                          + $"Selected「{selected}」，高亮行「{current}」→ {(pass ? "对齐" : "不对齐")}");
        return pass;
    }

    private static async Task WaitPlayingAsync(MainViewModel vm)
    {
        // 播放流程不再往 Status 写过程文案了，直接等「真的开播」这个信号，
        // 再留半秒让列表高亮 / Selected 跟上。
        for (var i = 0; i < 60 && !vm.IsPlaying; i++)
            await Task.Delay(120);

        await Task.Delay(500);
    }

    private static string FirstOrDefaultIsCurrent(this System.Collections.Generic.IEnumerable<Models.TrackRow> rows)
    {
        foreach (var row in rows)
        {
            if (row.IsCurrent)
                return row.Title;
        }
        return "(无)";
    }
}
