using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.VisualTree;
using IzumiMusic.ViewModels;
using IzumiMusic.Models;
using IzumiMusic.Views.Controls;

namespace IzumiMusic.Cli;

/// <summary>
/// 回归检查：切页回来还认不认得出「正在播的那首」。
///
/// 这件事没法靠截图确认（滚到第 41 行和第 1 行截出来都是几行歌），
/// 所以直接读可视树里的滚动偏移与已实例化的行数：
/// <list type="bullet">
/// <item>切页回来偏移应落在「当前曲目下标 × 行距」附近 → 说明确实滚过去了；</item>
/// <item>已实例化的行数远小于列表长度 → 说明虚拟化生效（否则整张歌单都会被建出来）。</item>
/// </list>
/// </summary>
public static class ScrollCheck
{
    public static async Task<int> RunAsync(Window window, MainViewModel vm)
    {
        await WaitIdleAsync(vm);

        Console.WriteLine("加载「我的歌单」…");
        await vm.ShowPageAsync(MusicPage.Playlists);
        await WaitIdleAsync(vm);

        if (vm.Tracks.Count < 20)
        {
            Console.WriteLine($"列表只有 {vm.Tracks.Count} 首，换一个歌单再试（需要 ≥ 20 首）。");
            return 2;
        }

        var index = Math.Min(40, vm.Tracks.Count - 1);
        var target = vm.Tracks[index];
        Console.WriteLine($"播放第 {index + 1} 首：{target.Title} — {target.Artist}");

        await vm.PlayCommand.ExecuteAsync(target);
        await Task.Delay(2200);

        Console.WriteLine($"播完开播检查：当前行「{vm.NowPlayingTitle}」，列表里下标 {vm.IndexOfNowPlaying()}");

        await vm.ShowPageAsync(MusicPage.Home);
        await Task.Delay(1200);
        await vm.ShowPageAsync(MusicPage.Playlists);
        await Task.Delay(2000);

        var scroller = VisibleTrackList(window)?.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var realized = VisibleTrackList(window)?.GetVisualDescendants().OfType<Button>()
                                     .Count(b => b.Classes.Contains("track")) ?? 0;
        var expect = Math.Max(0, index * MainViewModel.TrackRowStride - 80);

        var ic = VisibleTrackList(window)?.GetVisualDescendants().OfType<ItemsControl>()
                         .FirstOrDefault();
        var panel = ic is null
            ? "(没有 ItemsControl)"
            : $"panelRoot={ic.ItemsPanelRoot?.GetType().FullName ?? "null"} "
              + $"itemsPanel={ic.ItemsPanel?.GetType().Name ?? "null"} "
              + $"classes=[{string.Join(',', ic.Classes)}] count={ic.ItemCount}";
        Console.WriteLine($"切回歌单页：列表 {vm.Tracks.Count} 首，当前曲目下标 {vm.IndexOfNowPlaying()}，"
                          + $"已实例化 {realized} 行，面板 {panel}");
        Console.WriteLine(scroller is null
            ? "找不到滚动容器，虚拟化/滚动检查失败"
            : $"滚动偏移 {scroller.Offset.Y:F0}（期望约 {expect:F0}），视口 {scroller.Viewport.Height:F0}，内容 {scroller.Extent.Height:F0}");

        var scrolled = scroller is not null && Math.Abs(scroller.Offset.Y - expect) < 120;
        var virtualized = realized > 0 && realized < vm.Tracks.Count / 2;

        Console.WriteLine($"滚到当前曲目：{(scrolled ? "通过" : "失败")}；虚拟化：{(virtualized ? "通过" : "失败")}");
        return scrolled && virtualized ? 0 : 1;
    }

    private static async Task WaitIdleAsync(MainViewModel vm)
    {
        for (var i = 0; i < 200 && vm.IsBusy; i++)
            await Task.Delay(120);
    }

    private static TrackList? VisibleTrackList(Window window) =>
        window.GetVisualDescendants().OfType<TrackList>().FirstOrDefault(t => t.IsEffectivelyVisible);
}
