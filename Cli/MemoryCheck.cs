using System;
using System.Linq;
using System.Threading.Tasks;
using IzumiMusic.Models;
using IzumiMusic.Services;
using IzumiMusic.Services.Runtime;
using IzumiMusic.Utils;
using IzumiMusic.ViewModels;
using IzumiMusic.ViewModels.Pages;

namespace IzumiMusic.Cli;

/// <summary>
/// 内存账本: 反复切页之后, 封面缓存要守在预算里, 各页面的行数不能越滚越多。
///
/// 看四个数:
/// 1) <see cref="RemoteImage.TrackedBytes"/>: 超过预算说明 LRU 淘汰没生效;
/// 2) <see cref="RemoteImage.Count"/>: 失败记录也占条目, 只增不减会一直涨;
/// 3) 全部页面的行数: 每次刷新都新建一批行, 上一批要能被 GC 收走;
/// 4) 闲置释放: 切走的页面要真把列表放掉, 封面缓存也要能被「太久没用」摘掉,
///    而当前页一根汗毛都不能动; 再切回来要重新取到内容。
/// </summary>
public static class MemoryCheck
{
    public static async Task<int> RunAsync(MainViewModel vm)
    {
        Console.WriteLine($"起始: 缓存 {RemoteImage.Count} 张 / {RemoteImage.TrackedBytes / 1024} KB, " +
                          $"托管 {GC.GetTotalMemory(false) / 1024 / 1024} MB");

        for (var round = 1; round <= 3; round++)
        {
            await vm.ShowPageAsync(MusicPage.Daily);
            await vm.ShowPageAsync(MusicPage.Toplist);
            await vm.ShowPageAsync(MusicPage.Home);
            Console.WriteLine($"第 {round} 轮切页后: 缓存 {RemoteImage.Count} 张 / {RemoteImage.TrackedBytes / 1024} KB");
        }

        // 封面是异步下的, 等它们落定再记账。
        await Task.Delay(2000);
        MemoryTrim.Request();
        await Task.Delay(1200);

        var bytes = RemoteImage.TrackedBytes;
        var entries = RemoteImage.Count;
        var rows = vm.AllPages.Sum(page => page.Tracks.Count);
        var heap = GC.GetTotalMemory(true) / 1024 / 1024;

        Console.WriteLine($"收尾: 缓存 {entries} 张 / {bytes / 1024} KB " +
                          $"(预算 {RemoteImage.Budget / 1024 / 1024} MB), 行数 {rows}, 托管 {heap} MB");

        if (bytes > RemoteImage.Budget)
        {
            Console.WriteLine("封面缓存超过预算, LRU 淘汰没生效。");
            return 2;
        }

        if (entries > 900)
        {
            Console.WriteLine("封面缓存条目过多。");
            return 3;
        }

        if (rows > 3000)
        {
            Console.WriteLine("页面行数异常增长, 旧列表没被释放。");
            return 4;
        }

        return await CheckIdleReleaseAsync(vm);
    }

    /// <summary>
    /// 闲置释放：榜单页读满之后切去首页（榜单不再是当前页），触发一次极短闲置的扫描。
    /// 要求三件事同时成立——非当前页的行被放掉、当前页的卡片没被碰、切回去又能取到内容。
    /// </summary>
    private static async Task<int> CheckIdleReleaseAsync(MainViewModel vm)
    {
        await vm.ShowPageAsync(MusicPage.Toplist);

        var toplist = vm.PageOf<ToplistPageViewModel>();
        if (toplist.Tracks.Count == 0)
        {
            Console.WriteLine("闲置释放：榜单没取到曲目（可能没网），跳过。");
            return 0;
        }

        await vm.ShowPageAsync(MusicPage.Home);

        var home = vm.PageOf<HomePageViewModel>();
        var cardsBefore = home.ForYou.Count + home.Discover.Count;
        var imagesBefore = RemoteImage.Count;
        var rowsBefore = toplist.Tracks.Count;

        // 让「最后一次被切到」真的成为过去时：扫描按墙钟比较，间隔太小会判成「刚用过」。
        await Task.Delay(120);

        var released = IdleRelease.Sweep(TimeSpan.FromMilliseconds(50));
        Console.WriteLine($"闲置释放：页面 {IdleRelease.LastReleasedPages} 个 / 封面 {IdleRelease.LastReleasedImages} 张" +
                          $"（此前缓存 {imagesBefore} 张，榜单 {rowsBefore} 行）");

        if (!released)
        {
            Console.WriteLine("闲置扫描什么都没放掉（判定没生效？）。");
            return 5;
        }

        if (toplist.Tracks.Count != 0)
        {
            Console.WriteLine($"榜单不是当前页却留着 {toplist.Tracks.Count} 行。");
            return 6;
        }

        // 当前页（首页）的卡片不能被动：清掉就是当着用户的面把内容抹了。
        if (home.ForYou.Count + home.Discover.Count != cardsBefore)
        {
            Console.WriteLine("当前页的数据被误放了。");
            return 7;
        }

        if (imagesBefore > 0 && IdleRelease.LastReleasedImages == 0)
        {
            Console.WriteLine("封面缓存里的闲置条目没被摘掉。");
            return 8;
        }

        // 再切回来：列表要重新取回来，而不是停在空页上。
        await vm.ShowPageAsync(MusicPage.Toplist);
        if (toplist.Tracks.Count == 0)
        {
            Console.WriteLine("放掉之后再切回来，榜单没重新加载。");
            return 9;
        }

        Console.WriteLine($"切回来重新加载了 {toplist.Tracks.Count} 行，闲置释放正常。");
        Console.WriteLine($"第 {IdleRelease.Sweeps} 次扫描 · OK");
        return 0;
    }
}
