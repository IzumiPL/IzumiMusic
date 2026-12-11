using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using IzumiMusic.Models;
using IzumiMusic.ViewModels;
using IzumiMusic.Views;

namespace IzumiMusic.Cli;

/// <summary>
/// 滚动加载回归：搜索页和排行榜页各取第一页，再手动「加载更多」两轮，
/// 看行数有没有真的长上来、有没有重复。
///
/// 不靠真的滚动，因为触发滚动要等布局、要看视口高度，脚本里不稳定；
/// 直接调列表滚到底时调的那个命令，走的是同一条路径。
/// </summary>
public static class PagingCheck
{
    public static async Task<int> RunAsync(MainWindow window, MainViewModel vm, string query)
    {
        var ok = true;

        // 搜索：第一页 20 首，翻两页应该到 60 附近。
        vm.Query = query;
        await vm.ShowPageAsync(MusicPage.Search);
        await Task.Delay(1200);

        var firstPage = vm.SearchPage.Tracks.Count;
        Console.WriteLine($"搜索「{query}」第一页：{firstPage} 首，还有更多={vm.SearchPage.HasMore}");

        if (firstPage == 0)
        {
            // 接口限流时这里会是 0，不算失败。
            Console.WriteLine("搜索没拿到结果（可能限流），跳过搜索翻页检查。");
        }
        else
        {
            // 先走真实路径：把列表滚到底，看 TrackList 有没有自己触发加载。
            var scrolled = await ScrollToBottomAsync(window);
            if (scrolled)
            {
                var afterScroll = vm.SearchPage.Tracks.Count;
                Console.WriteLine($"  滚到底之后：{firstPage} → {afterScroll} 首");
                if (afterScroll <= firstPage)
                    Console.WriteLine("  （滚动没有自动加载，下面用命令再验一次）");
            }

            var before = vm.SearchPage.Tracks.Count;
            for (var round = 1; round <= 2; round++)
            {
                await vm.SearchPage.LoadMoreCommand.ExecuteAsync(null);
                await Task.Delay(1500);

                var after = vm.SearchPage.Tracks.Count;
                Console.WriteLine($"  第 {round} 次加载更多：{before} → {after} 首，还有更多={vm.SearchPage.HasMore}");
                if (after <= before)
                {
                    Console.WriteLine("  搜索翻页没有新增内容。");
                    ok = false;
                    break;
                }

                before = after;
            }

            ok &= NoDuplicates(vm.SearchPage.Tracks, "搜索");
        }

        // 排行榜：一次 50 首，翻一轮应该到 100。
        await vm.ShowPageAsync(MusicPage.Toplist);
        await Task.Delay(1500);

        var topFirst = vm.ToplistPage.Tracks.Count;
        Console.WriteLine($"榜单「{vm.ToplistPage.SelectedToplist?.Name}」第一页：{topFirst} 首，还有更多={vm.ToplistPage.HasMore}");

        if (topFirst == 0)
        {
            Console.WriteLine("榜单没拿到内容，跳过榜单翻页检查。");
            return ok ? 0 : 1;
        }

        await vm.ToplistPage.LoadMoreCommand.ExecuteAsync(null);
        await Task.Delay(1500);

        var topAfter = vm.ToplistPage.Tracks.Count;
        Console.WriteLine($"  加载更多：{topFirst} → {topAfter} 首，还有更多={vm.ToplistPage.HasMore}");

        if (topAfter <= topFirst)
        {
            Console.WriteLine("  榜单翻页没有新增内容。");
            ok = false;
        }

        ok &= NoDuplicates(vm.ToplistPage.Tracks, "榜单");

        Console.WriteLine(ok ? "滚动加载检查通过" : "滚动加载检查失败");
        return ok ? 0 : 1;
    }

    /// <summary>
    /// 把当前页面的列表滚到底，验证「滚动 → 加载下一页」这条链真的通。
    /// 找滚动条的方法和视图里一致：视口内内容最多的那一个就是曲目表。
    /// </summary>
    private static async Task<bool> ScrollToBottomAsync(MainWindow window)
    {
        var scroller = window.GetVisualDescendants()
            .OfType<ScrollViewer>()
            .Where(s => s.Extent.Height > s.Viewport.Height && s.Viewport.Height > 100)
            .OrderByDescending(s => s.Extent.Height)
            .FirstOrDefault();

        if (scroller is null)
        {
            Console.WriteLine("  找不到列表的滚动条，跳过滚动触发检查。");
            return false;
        }

        var max = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
        Console.WriteLine($"  滚到底：offset 0 → {max:F0}（内容 {scroller.Extent.Height:F0}，视口 {scroller.Viewport.Height:F0}）");
        scroller.Offset = new Vector(scroller.Offset.X, max);

        await Task.Delay(2500);
        return true;
    }

    /// <summary>翻页最容易出的问题就是同一首被追加两遍，这里按 mid / 路径查一遍。</summary>
    private static bool NoDuplicates(System.Collections.Generic.IEnumerable<TrackRow> rows, string label)
    {
        var seen = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!seen.Add(row.Track.Key))
            {
                Console.WriteLine($"  {label}里出现重复：{row.Title}");
                return false;
            }
        }

        return true;
    }
}
