using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using IzumiMusic.Messaging;
using IzumiMusic.Services;
using IzumiMusic.Services.QQMusic;
using IzumiMusic.ViewModels;
using IzumiUI.Controls;

namespace IzumiMusic.Cli;

/// <summary>
/// 验证提示条的几条规矩：
/// 1. 播放流程（取地址 → 缓冲 → 开播 → 定位 → 播完）不弹条，只有失败才打断用户；
/// 2. 换内容是「新建一条」，旧条的文本不会被改写（manager 每次 New 都是新实例）；
/// 3. 统一用「title + content」两段式：title 是等级标签，content 才是具体消息。
///
/// 判定都从可视树里数真实的 <see cref="InfoBar"/>，而不是问服务「你以为自己弹了几条」。
/// </summary>
public static class InfoBarCheck
{
    /// <summary>播放流程里那些不该弹的文案前缀。</summary>
    private static readonly string[] PlayNoise =
        ["正在播放", "缓冲中", "取播放地址", "打开本地文件", "播完了", "定位到", "已定位到"];

    /// <summary>自检期间别让条自己消失：所有测试条都给足时长。</summary>
    private const int HoldMs = 6000;

    public static async Task<int> RunAsync(Window window, MainViewModel vm, string query)
    {
        vm.Query = query;
        Console.WriteLine($"搜索「{query}」…");
        await vm.SearchCommand.ExecuteAsync(null);

        // 搜索是分页拉的，先等第一页落进列表再挑歌。
        for (var i = 0; i < 100 && (vm.IsBusy || vm.Tracks.Count == 0); i++)
            await Task.Delay(200);

        // 搜索接口偶尔 500（自检里不该因此整条挂掉），取不到就换成榜单——那里一定有歌。
        if (vm.Tracks.Count == 0)
        {
            Console.WriteLine($"搜索没结果（{vm.Status}），改用排行榜。");
            await vm.ShowPageAsync(Models.MusicPage.Toplist);
            for (var i = 0; i < 200 && (vm.IsBusy || vm.Tracks.Count == 0); i++)
                await Task.Delay(200);
        }

        // 登录了随便挑一首（会员也能播），匿名状态下只能挑免费的。
        var row = (QQMusicClient.IsLoggedIn ? null : vm.Tracks.FirstOrDefault(r => !r.NeedsVip))
                  ?? vm.Tracks.FirstOrDefault();
        if (row is null)
        {
            Console.WriteLine($"没有可播放的曲目（{vm.Tracks.Count} 行，页面 {vm.CurrentPage.Kind}，状态：{vm.Status}）。");
            return 1;
        }

        Console.WriteLine($"播放：{row.Title}");
        await vm.PlayCommand.ExecuteAsync(row);

        for (var i = 0; i < 60 && vm.PositionText == "0:00"; i++)
            await Task.Delay(200);
        await Task.Delay(500);

        var afterPlay = await BarsAsync(window);
        Console.WriteLine($"播放后提示条 {afterPlay.Count} 条：" +
                          (afterPlay.Count == 0 ? "（无）" : string.Join(" | ", afterPlay.Select(Describe))));

        // 播失败会有一条 Error，那是该弹的；除此之外不该出现播放流程里的句子。
        // 消息统一放在 content 里，所以按 content 判定。
        var noise = afterPlay
            .Where(b => PlayNoise.Any(p => Text(b).StartsWith(p, StringComparison.Ordinal)))
            .ToList();
        if (noise.Count > 0)
        {
            Console.WriteLine($"播放流程弹了不该弹的条：{string.Join(" | ", noise.Select(Describe))}");
            return 2;
        }

        // ---- 全局单例：主窗口必须已经把 manager 赋值过来
        if (InfoBarService.InfoBarManager is null)
        {
            Console.WriteLine("InfoBarManager 没有被主窗口赋值。");
            return 8;
        }

        var manager = InfoBarService.InfoBarManager;

        // ---- 换内容 = 新建一条，旧条仍在且文本没有被改写
        await Dispatcher.UIThread.InvokeAsync(() =>
            manager.Information("提示", "提示 A", duration: HoldMs));
        await Task.Delay(250);
        var firstBatch = await BarsAsync(window);
        var first = firstBatch.LastOrDefault(b => Text(b) == "提示 A");
        Console.WriteLine($"第一句：{firstBatch.Count} 条，{Describe(first)}");

        if (first is null || first.Title != "提示")
        {
            Console.WriteLine($"第一段没按「title + content」弹出：{Describe(first)}。");
            return 3;
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
            manager.Information("提示", "提示 B", duration: HoldMs));
        await Task.Delay(250);
        var secondBatch = await BarsAsync(window);
        var second = secondBatch.LastOrDefault(b => Text(b) == "提示 B");
        Console.WriteLine($"换句子后：{secondBatch.Count} 条，{Describe(second)}");

        if (second is null)
        {
            Console.WriteLine("提示条没弹出来。");
            return 3;
        }

        if (ReferenceEquals(first, second))
        {
            Console.WriteLine("换了内容还是原来那张卡片（只改了文字）。");
            return 4;
        }

        if (!string.Equals(Text(first), "提示 A", StringComparison.Ordinal))
        {
            Console.WriteLine($"旧条被改写了：{Describe(first)}。");
            return 4;
        }

        // ---- 同一句话再报一次：也是新条，不是改上一张的文字
        await Dispatcher.UIThread.InvokeAsync(() =>
            manager.Information("提示", "提示 B", duration: HoldMs));
        await Task.Delay(250);
        var third = (await BarsAsync(window)).LastOrDefault(b => Text(b) == "提示 B");
        if (third is null || ReferenceEquals(third, second))
        {
            Console.WriteLine("重报同一句没有新建一条。");
            return 6;
        }

        // ---- 等级变了也是独立的一条（播放失败弹的就是这条路径）
        await Dispatcher.UIThread.InvokeAsync(() =>
            manager.Error("错误", "播放失败：自检", duration: HoldMs));
        await Task.Delay(250);
        var error = (await BarsAsync(window)).LastOrDefault(b => b.Severity == InfoBarSeverity.Error);
        if (error is null || error.Title != "错误" || Text(error) != "播放失败：自检")
        {
            Console.WriteLine($"错误条不对：{Describe(error)}。");
            return 7;
        }

        // ---- 页面里直接写 InfoBarService 的那条路，等级 / 标题要对得上
        await Dispatcher.UIThread.InvokeAsync(() => InfoBarService.Success("来自页面"));
        await Task.Delay(250);
        var success = (await BarsAsync(window)).LastOrDefault(b => Text(b) == "来自页面");
        if (success?.Severity != InfoBarSeverity.Success || success.Title != "成功")
        {
            Console.WriteLine($"InfoBarService.Success 没按两段式弹出成功条：{Describe(success)}。");
            return 8;
        }

        // ---- 警告等级（页面报「先登录」这类）也得是「警告」标题
        await Dispatcher.UIThread.InvokeAsync(() => InfoBarService.Warn("来自页面·警告"));
        await Task.Delay(250);
        var warn = (await BarsAsync(window)).LastOrDefault(b => Text(b) == "来自页面·警告");
        if (warn?.Severity != InfoBarSeverity.Warning || warn.Title != "警告")
        {
            Console.WriteLine($"InfoBarService.Warn 没弹成「警告」条：{Describe(warn)}。");
            return 9;
        }

        // ---- 后台线程调也不能炸（接口回调里弹条是常态）：服务会自己切回 UI 线程
        await Task.Run(() => InfoBarService.Info("来自后台线程"));
        await Task.Delay(500);
        var posted = (await BarsAsync(window)).LastOrDefault(b => Text(b) == "来自后台线程");
        if (posted is null || posted.Title != "提示")
        {
            Console.WriteLine($"后台线程弹条没落到 UI 线程：{Describe(posted)}。");
            return 10;
        }

        Console.WriteLine("提示条行为通过（播放不打扰、换内容建新条且不改旧条、错误条独立、title + content 两段式）。");
        return 0;
    }

    /// <summary>数屏上真实的提示条。必须回 UI 线程读可视树。</summary>
    private static async Task<List<InfoBar>> BarsAsync(Window window) =>
        await Dispatcher.UIThread.InvokeAsync(() =>
            window.GetVisualDescendants().OfType<InfoBar>()
                .Where(b => b.IsVisible)
                .ToList());

    /// <summary>content 是 object，这里只放字符串；取不到就当空串。</summary>
    private static string Text(InfoBar? bar) =>
        bar?.Content as string ?? bar?.Content?.ToString() ?? "";

    private static string Describe(InfoBar? bar) =>
        bar is null ? "（没有）" : $"[{bar.Severity}] {bar.Title} / {Text(bar)}";
}
