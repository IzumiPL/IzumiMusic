using System;
using System.Linq;
using System.Threading.Tasks;
using IzumiMusic.Models;
using IzumiMusic.ViewModels;

namespace IzumiMusic.Cli;

/// <summary>
/// 验证「播完自动下一首」。
///
/// 挑一对相邻、都能匿名试听、而且第一首够短（不到两分钟）的曲目，
/// 播第一首然后一直等到标题变成第二首。只看标题变化不够——
/// 失败时状态会写「中断」，所以要一起判。
/// </summary>
public static class AutoNextCheck
{
    public static async Task<int> RunAsync(MainViewModel vm, string query)
    {
        vm.Query = query;
        Console.WriteLine($"搜索「{query}」…");
        await vm.SearchCommand.ExecuteAsync(null);
        await Task.Delay(400);

        var tracks = vm.Tracks;
        Console.WriteLine($"拿到 {tracks.Count} 条");

        var pair = FindShortPair(tracks);

        // 搜索可能被限流（回 0 条）：退回首页那份推荐列表。
        // 队列是「当前页面列表」，所以要先切回首页，不然 PlayCommand 会拿空列表重建队列。
        if (pair is null)
        {
            for (var i = 0; i < 200 && vm.IsBusy; i++)
                await Task.Delay(200);

            await vm.ShowPageAsync(MusicPage.Home);
            for (var i = 0; i < 200 && vm.IsBusy; i++)
                await Task.Delay(200);

            Console.WriteLine($"搜索结果不足，改用首页列表 {vm.Tracks.Count} 首");
            pair = FindShortPair(vm.Tracks);
        }

        if (pair is null)
        {
            Console.WriteLine("没有找到「相邻两首都可试听、且第一首较短」的组合。");
            return 1;
        }

        var (first, second) = pair.Value;
        Console.WriteLine($"播放：{first.Title}（{first.Duration}）→ 期望下一首：{second.Title}");

        await vm.PlayCommand.ExecuteAsync(first);

        // 曲长本身可能不准，多给 20 秒余量；轮询而不是死等，播完就能立刻看到结果。
        var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(first.Track.DurationMs) + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(500);

            if (vm.NowPlayingTitle == second.Title)
            {
                Console.WriteLine($"已自动切到下一首：{vm.NowPlayingTitle}（位置 {vm.PositionText}）");
                return 0;
            }

            if (vm.Status.Contains("中断", StringComparison.Ordinal) ||
                vm.Status.Contains("失败", StringComparison.Ordinal))
            {
                Console.WriteLine($"播放异常，未到曲尾：{vm.Status}（位置 {vm.PositionText}）");
                return 2;
            }
        }

        Console.WriteLine($"超时：仍是「{vm.NowPlayingTitle}」，位置 {vm.PositionText}，状态 {vm.Status}");
        return 3;
    }

    /// <summary>找一对相邻的免费曲，优先挑第一首时长最短的。</summary>
    private static (TrackRow First, TrackRow Second)? FindShortPair(System.Collections.ObjectModel.ObservableCollection<TrackRow> rows)
    {
        (TrackRow, TrackRow)? best = null;
        var bestDuration = double.MaxValue;

        for (var i = 0; i + 1 < rows.Count; i++)
        {
            var a = rows[i];
            var b = rows[i + 1];

            if (a.NeedsVip || b.NeedsVip)
                continue;

            if (a.Track.DurationMs < 15_000 || a.Track.DurationMs > 120_000)
                continue;

            if (a.Track.DurationMs < bestDuration)
            {
                bestDuration = a.Track.DurationMs;
                best = (a, b);
            }
        }

        return best;
    }
}
