using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using IzumiMusic.Services;
using IzumiMusic.ViewModels;
using IzumiMusic.Views;

namespace IzumiMusic.Cli;

/// <summary>
/// 验证桌面歌词「记住最后显示位置」的完整链路：
/// 打开 → 拖到一个屏内坐标 → 关窗落盘 → 再开回到原处；
/// 旧坐标跑到屏幕外时退回底部居中。
///
/// 备份并按字节还原 settings.json，免得自检把用户真实的位置配置改掉。
/// 所有窗口操作都放回 UI 线程，和真实点击走的是同一条 Show / Close 流程。
/// </summary>
public static class LyricsPositionCheck
{
    public static async Task<int> RunAsync(Window window, MainViewModel vm)
    {
        var path = AppSettings.Path;
        var backup = File.Exists(path) ? File.ReadAllBytes(path) : null;
        var originalX = AppSettings.Current.DesktopLyricsX;
        var originalY = AppSettings.Current.DesktopLyricsY;

        try
        {
            await Task.Delay(600);
            return await CheckAsync(window, vm);
        }
        finally
        {
            AppSettings.Current.DesktopLyricsX = originalX;
            AppSettings.Current.DesktopLyricsY = originalY;
            try
            {
                if (backup is not null)
                    File.WriteAllBytes(path, backup);
                else if (File.Exists(path))
                    File.Delete(path); // 原来没有配置就别留一份自检产物
            }
            catch (Exception ex)
            {
                Console.WriteLine($"还原配置文件失败：{ex.Message}");
            }
        }
    }

    private static async Task<int> CheckAsync(Window window, MainViewModel vm)
    {
        var bounds = await Dispatcher.UIThread.InvokeAsync(() => window.Screens.Primary!.Bounds);
        var target = new PixelPoint(bounds.X + 240, bounds.Y + 160);

        // 1. 清掉记忆后第一次打开：走底部居中，不读旧坐标。
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            AppSettings.Current.DesktopLyricsX = null;
            AppSettings.Current.DesktopLyricsY = null;
            vm.IsDesktopLyricsOpen = true;
        });
        await Task.Delay(350);

        var first = await Dispatcher.UIThread.InvokeAsync(FindLyricsWindow);
        if (first is null)
            return Fail("vm.IsDesktopLyricsOpen=true 之后没有出现桌面歌词窗口");

        // 2. 模拟用户把窗口拖到屏内某处（真实拖动同样会触发 PositionChanged）。
        await Dispatcher.UIThread.InvokeAsync(() => first.Position = target);
        await Task.Delay(200);

        // 3. 关窗：位置应写进内存并落盘。
        await Dispatcher.UIThread.InvokeAsync(() => vm.IsDesktopLyricsOpen = false);
        await Task.Delay(250);

        if (AppSettings.Current.DesktopLyricsX != target.X || AppSettings.Current.DesktopLyricsY != target.Y)
            return Fail($"关窗后没记住位置：期望 ({target.X},{target.Y})，实际 " +
                        $"({AppSettings.Current.DesktopLyricsX},{AppSettings.Current.DesktopLyricsY})");

        if (!File.Exists(AppSettings.Path) ||
            !File.ReadAllText(AppSettings.Path).Contains($"\"DesktopLyricsX\": {target.X}"))
            return Fail("settings.json 里没有源生成序列化出来的 DesktopLyricsX");
        Console.WriteLine($"关窗落盘：DesktopLyricsX/Y = ({target.X},{target.Y})");

        // 4. 再开：窗口应回到刚才的坐标，而不是底部居中。
        await Dispatcher.UIThread.InvokeAsync(() => vm.IsDesktopLyricsOpen = true);
        await Task.Delay(350);

        var second = await Dispatcher.UIThread.InvokeAsync(FindLyricsWindow);
        if (second is null)
            return Fail("第二次打开桌面歌词失败");
        var restored = await Dispatcher.UIThread.InvokeAsync(() => second.Position);
        if (restored != target)
            return Fail($"再开没回到最后位置：期望 {target}，实际 {restored}");
        Console.WriteLine($"再次显示：Position = {restored}（与上次一致）");

        // 5. 屏幕配置变了 / 旧坐标跑到屏外：兜底居中，不能把窗口丢在看不见的地方。
        await Dispatcher.UIThread.InvokeAsync(() => vm.IsDesktopLyricsOpen = false);
        await Task.Delay(250);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            AppSettings.Current.DesktopLyricsX = 999999;
            AppSettings.Current.DesktopLyricsY = 999999;
            vm.IsDesktopLyricsOpen = true;
        });
        await Task.Delay(350);

        var third = await Dispatcher.UIThread.InvokeAsync(FindLyricsWindow);
        if (third is null)
            return Fail("越界兜底那次没有出现桌面歌词窗口");
        var fallback = await Dispatcher.UIThread.InvokeAsync(() => third.Position);
        if (fallback.X == 999999 || fallback.Y == 999999 ||
            fallback.X < bounds.X || fallback.Y < bounds.Y ||
            fallback.X > bounds.X + bounds.Width - 80 ||
            fallback.Y > bounds.Y + bounds.Height - 40)
            return Fail($"越界坐标没有兜底到屏内：{fallback}");
        Console.WriteLine($"越界兜底：Position = {fallback}（退回工作区底部居中）");

        await Dispatcher.UIThread.InvokeAsync(() => vm.IsDesktopLyricsOpen = false);
        await Task.Delay(200);

        Console.WriteLine("桌面歌词位置检查通过（拖动→落盘→恢复；越界坐标兜底居中）。");
        return 0;
    }

    private static DesktopLyricsWindow? FindLyricsWindow()
        => (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)
            ?.Windows.OfType<DesktopLyricsWindow>().FirstOrDefault();

    private static int Fail(string why)
    {
        Console.WriteLine($"桌面歌词位置检查失败：{why}");
        return 1;
    }
}
