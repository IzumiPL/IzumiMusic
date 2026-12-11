using System;
using System.Linq;
using System.Threading.Tasks;
using IzumiMusic.Models;
using IzumiMusic.Services;
using IzumiMusic.Utils;
using IzumiMusic.ViewModels;

namespace IzumiMusic.Cli;

/// <summary>
/// 内存账本: 反复切页之后, 封面缓存要守在预算里, 各页面的行数不能越滚越多。
///
/// 看三个数:
/// 1) <see cref="RemoteImage.TrackedBytes"/>: 超过预算说明 LRU 淘汰没生效;
/// 2) <see cref="RemoteImage.Count"/>: 失败记录也占条目, 只增不减会一直涨;
/// 3) 全部页面的行数: 每次刷新都新建一批行, 上一批要能被 GC 收走。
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

        Console.WriteLine("OK");
        return 0;
    }
}
