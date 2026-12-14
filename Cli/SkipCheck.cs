using System;
using System.Linq;
using System.Threading.Tasks;
using IzumiMusic.Models;
using IzumiMusic.ViewModels;

namespace IzumiMusic.Cli;

/// <summary>
/// 「一首放不出来就自动接上下一首」。
///
/// 拿一首 mid 根本不存在的歌排在队首, 后面跟一首能播的:
/// 取地址一定失败, 期望最终还是把后面那首放出来, 队列不会被卡在坏样本上。
/// 坏样本只活在这次队列里, 不进任何页面列表, 也不写配置。
/// </summary>
public static class SkipCheck
{
    public static async Task<int> RunAsync(MainViewModel vm)
    {
        for (var i = 0; i < 120 && vm.Tracks.Count == 0; i++)
            await Task.Delay(120);

        var good = vm.Tracks.FirstOrDefault(track => !track.NeedsVip);
        if (good is null)
        {
            Console.WriteLine("当前页没有可试听的歌, 没法验证。");
            return 1;
        }

        var bad = new TrackRow(1, new Track
        {
            Mid = "000SelfTestMissing000",
            Name = "自检: 这首放不出来",
            ArtistName = "自检",
            DurationMs = 180_000,
            PayPlay = 0,
        });

        Console.WriteLine($"队列: 「{bad.Title}」→「{good.Title}」");
        await vm.PlayListAsync([bad, good]);

        // 先等取地址失败 + 700ms 的缓冲, 再等下一首开播。
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(300);

            if (vm.NowPlayingTitle == good.Title)
            {
                Console.WriteLine($"已自动接上下一首: 「{vm.NowPlayingTitle}」(位置 {vm.PositionText})");
                return 0;
            }
        }

        Console.WriteLine($"超时: 仍是「{vm.NowPlayingTitle}」, 在放={vm.IsPlaying}");
        return 2;
    }
}
