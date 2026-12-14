using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using IzumiMusic.Models;
using IzumiMusic.ViewModels;

namespace IzumiMusic.Cli;

/// <summary>
/// 播放列表(队列)的增删与抽屉定位。
///
/// 验四件事:
/// 1) 右键「添加到播放列表」把歌追到队尾, 重复添加要被挡住;
/// 2) 抽屉里「从播放列表移除」能把歌摘掉;
/// 3) 移掉正在播的那一首时, 播放不被打断(它有自己的会话);
/// 4) 抽屉打开时滚到当前项——这里读真实的滚动偏移, 不是只算公式。
/// </summary>
public static class QueueCheck
{
    /// <summary>抽屉里一行的高度, 和 MainWindow 里算滚动偏移用的是同一个值。</summary>
    private const double RowStride = 44;

    public static async Task<int> RunAsync(Window window, MainViewModel vm)
    {
        // 首页改成纯歌单墙之后就没有曲目表了，自检得自己找一个有列表的页面：
        // 登录了用每日推荐，否则用榜单（榜单不看账号）。
        if (vm.Tracks.Count == 0)
        {
            await vm.SwitchToAsync(vm.IsLoggedIn ? vm.DailyPage : vm.ToplistPage);
            for (var i = 0; i < 120 && vm.Tracks.Count == 0; i++)
                await Task.Delay(120);
        }

        for (var i = 0; i < 120 && vm.Tracks.Count == 0; i++)
            await Task.Delay(120);

        if (vm.Tracks.Count < 10)
        {
            Console.WriteLine($"列表只有 {vm.Tracks.Count} 首, 不够验证队列。");
            return 1;
        }

        // 从中间偏后挑一首能播的: 队列里的位置靠后, 抽屉才有得滚。
        var start = vm.Tracks.Skip(10).FirstOrDefault(t => !t.NeedsVip) ?? vm.Tracks[0];
        Console.WriteLine($"开播「{start.Title}」(第 {vm.Tracks.IndexOf(start) + 1} 首)…");
        await vm.PlayCommand.ExecuteAsync(start);

        for (var i = 0; i < 150 && vm.NowPlayingTitle != start.Title; i++)
            await Task.Delay(120);

        if (vm.NowPlayingTitle != start.Title)
        {
            Console.WriteLine($"没播起来, 当前「{vm.NowPlayingTitle}」, 在放={vm.IsPlaying}");
            return 2;
        }

        Console.WriteLine($"队列 {vm.QueueItems.Count} 首, 抬头「{vm.QueuePositionText}」");

        // 行首那三根律动条：在放要跳，暂停要冻住。
        // 页面列表的行不在队列里，靠 MarkNowPlaying 维护，最容易漏掉暂停那一下。
        if (!start.IsPlayingNow)
        {
            Console.WriteLine("正在播的那一行 IsPlayingNow 没打开（律动条不会跳）。");
            return 10;
        }

        vm.TogglePlayCommand.Execute(null);
        await Task.Delay(500);
        if (start.IsPlayingNow)
        {
            Console.WriteLine("暂停之后律动条还在跳。");
            return 11;
        }

        vm.TogglePlayCommand.Execute(null);
        await Task.Delay(500);

        // 用自己的假行验证增删: 真实列表里的行本来就在队列里, 一加就会撞上「已经在列表里」。
        var extra = new TrackRow(0, new Track
        {
            Name = "队列自检曲目",
            ArtistName = "自检",
            DurationMs = 60_000,
        });

        await vm.AddToQueueAsync(extra);
        if (!vm.QueueItems.Contains(extra))
        {
            Console.WriteLine("添加到播放列表失败: 队尾没找到这一行。");
            return 3;
        }

        var afterAdd = vm.QueueItems.Count;
        Console.WriteLine($"添加后 {afterAdd} 首, 抬头「{vm.QueuePositionText}」");

        // 重复添加应该被挡下, 队列长度不变。
        await vm.AddToQueueAsync(extra);
        if (vm.QueueItems.Count != afterAdd)
        {
            Console.WriteLine("同一首歌被加了两次。");
            return 4;
        }

        vm.RemoveFromQueueCommand.Execute(extra);
        if (vm.QueueItems.Contains(extra))
        {
            Console.WriteLine("从播放列表移除失败: 这一行还在。");
            return 5;
        }

        Console.WriteLine($"移除后 {vm.QueueItems.Count} 首");

        // 抽屉打开时应该滚到正在播的那一首。
        var index = vm.CurrentTrack is { } current ? vm.QueueItems.IndexOf(current) : -1;
        Console.WriteLine($"当前项在队列第 {index + 1} 位, 期望滚动约 {Math.Max(0, index * RowStride - 60):F0}px");

        vm.IsQueueOpen = true;
        await Task.Delay(900);
        var offset = window.FindControl<ScrollViewer>("QueueScroller")?.Offset.Y ?? -1;
        vm.IsQueueOpen = false;

        Console.WriteLine($"抽屉打开后滚动位置 {offset:F0}px");
        if (index > 3 && offset <= 0)
        {
            Console.WriteLine("抽屉没有滚到当前项。");
            return 6;
        }

        // 移掉正在播的那一首: 歌还在放, 只是队列里没有它了。
        var playing = vm.CurrentTrack;
        if (playing is null)
        {
            Console.WriteLine("取不到当前播放项。");
            return 7;
        }

        vm.RemoveFromQueueCommand.Execute(playing);
        if (vm.QueueItems.Contains(playing))
        {
            Console.WriteLine("正在播的那首没被移出队列。");
            return 8;
        }

        if (!ReferenceEquals(vm.CurrentTrack, playing) || !vm.IsPlaying)
        {
            Console.WriteLine("移出队列把正在播的歌也停了。");
            return 9;
        }

        Console.WriteLine("正在播的那首已移出队列, 播放没有中断。");
        Console.WriteLine("OK");
        return 0;
    }
}
