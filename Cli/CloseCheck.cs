using System;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using IzumiMusic.Services;
using IzumiMusic.ViewModels;
using IzumiMusic.ViewModels.Pages;
using IzumiMusic.Views;

namespace IzumiMusic.Cli;

/// <summary>
/// 验证关闭行为全链路：默认值必须是收进托盘；而「当前值」（可能被用户在设置页改过）
/// 必须与落盘配置、设置页下拉初值、Closing 的 Cancel 判定三处一致。
/// 两个取值都跑一遍，所以无论用户当前选的是哪一项都能回归。
///
/// 只改内存里的 CloseToTray（不调 Save），并备份/按字节还原 settings.json，
/// 免得构造设置页 VM 时把临时值写进用户配置。
/// </summary>
public static class CloseCheck
{
    public static async Task<int> RunAsync(Window window, MainViewModel vm)
    {
        var path = AppSettings.Path;
        var backup = File.Exists(path) ? File.ReadAllBytes(path) : null;
        var original = AppSettings.Current.CloseToTray;

        try
        {
            // 等 Opened 与首轮布局跑完，Closing handler 已经挂上。
            await Task.Delay(400);
            return await Dispatcher.UIThread.InvokeAsync(() => Check(window, vm));
        }
        finally
        {
            AppSettings.Current.CloseToTray = original;
            try
            {
                if (backup is not null)
                    File.WriteAllBytes(path, backup);
            }
            catch (Exception ex) { Console.WriteLine($"还原配置文件失败：{ex.Message}"); }
        }
    }

    private static int Check(Window window, MainViewModel vm)
    {
        // 1. 默认值的真相在「全新实例」上：没读盘、没被任何配置覆盖。
        if (!new AppSettings().CloseToTray)
            return Fail("AppSettings 默认值不是 true（bool 的隐式 false 又被捡回来了）");
        Console.WriteLine("默认值：new AppSettings().CloseToTray = true");

        // 2. 落盘配置与 Load 之后的内存值一致。用户显式选了「退出程序」是合法的，
        //    所以这里只验一致性，不硬编码 true / false。
        if (File.Exists(AppSettings.Path))
        {
            var saved = File.ReadAllText(AppSettings.Path);
            var expected = AppSettings.Current.CloseToTray
                ? "\"CloseToTray\": true"
                : "\"CloseToTray\": false";
            if (!saved.Contains(expected))
                return Fail($"配置与内存值不一致（内存 {AppSettings.Current.CloseToTray}）：{saved}");
            Console.WriteLine($"落盘配置：{expected.Trim()}");
        }

        // 3. 两个取值都验：设置页下拉初值 + 「这次关闭要不要拦下来」的判定。
        //    判定走 MainWindow.ShouldCancelClose()——WindowClosingEventArgs 的构造函数是 internal，
        //    自检造不出事件参数，硬要 Invoke OnClosing 只能反射去猜，容易一改签名就失效。
        var decision = window.GetType().GetMethod("ShouldCancelClose", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (decision is null)
            return Fail("找不到 MainWindow.ShouldCancelClose");
        if (window.GetType().GetField("_exiting", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(window) is true)
            return Fail("窗口一开始就在 _exiting 状态，关闭断言没意义");

        // 先测 true（真关一次：只 Hide，不动 VM），后测 false（只问判定，真退由 --exitcheck 验）。
        foreach (var tray in new[] { true, false })
        {
            AppSettings.Current.CloseToTray = tray;

            var page = new SettingsPageViewModel();
            var expectIndex = tray ? 1 : 0;
            if (page.CloseOptions.Count < 2 || page.CloseOptions[1] != "最小化到托盘")
                return Fail($"关闭选项文案/顺序异常：{string.Join(" / ", page.CloseOptions)}");
            if (page.CloseChoiceIndex != expectIndex)
                return Fail($"CloseToTray={tray} 时下拉初值应为 {expectIndex}，实际 {page.CloseChoiceIndex}");

            var cancel = decision.Invoke(window, null) is true;
            if (cancel != tray)
                return Fail($"CloseToTray={tray} 时应该{(tray ? "" : "不")}拦下关闭，实际判定 {cancel}");

            if (tray)
            {
                // 真走一遍关闭：窗口该收起来，但进程不能被结束（后面还要接着断言）。
                window.Close();
                if (window.IsVisible)
                    return Fail("选了收进托盘，点关闭之后窗口还在");

                // 播放岛归主窗口管, 得跟着一起收: 主界面没了, 桌面顶部还挂着一条
                // 光秃秃的胶囊, 看着就是"没关干净".
                if (IslandVisibility(window) is not false)
                    return Fail("收进托盘之后播放岛还挂在桌面上（或压根没建起来）");

                window.Show();
                if (IslandVisibility(window) is not true)
                    return Fail("主窗口回来了，播放岛没跟着回来");

                Console.WriteLine($"CloseToTray=true → 下拉「{page.CloseOptions[1]}」，关闭后窗口与播放岛都已收起");
            }
            else
            {
                Console.WriteLine($"CloseToTray=false → 下拉「{page.CloseOptions[0]}」，关闭不会被拦下" +
                                  "（真退由 --exitcheck 验）");
            }
        }

        Console.WriteLine("关闭行为检查通过（默认收托盘；当前值四处同步；两个方向均正确）。");
        return 0;
    }

    /// <summary>
    /// 播放岛现在可见吗; null 表示还没建 (主窗口的 <c>_playIsland</c> 为 null).
    /// 走反射读字段而不走 internal 属性: 那个属性是惰性建的, 读一下就把窗口造出来了.
    /// </summary>
    private static bool? IslandVisibility(Window window)
    {
        var field = window.GetType().GetField("_playIsland", BindingFlags.Instance | BindingFlags.NonPublic);
        return field?.GetValue(window) is PlayIslandWindow island ? island.IsVisible : null;
    }

    private static int Fail(string why)
    {
        Console.WriteLine($"关闭行为检查失败：{why}");
        return 1;
    }
}
