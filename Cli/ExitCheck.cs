using System;
using System.ComponentModel;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using IzumiMusic.Services;
using IzumiMusic.ViewModels;

namespace IzumiMusic.Cli;

/// <summary>
/// 真实复现「设置成退出程序 → 点标题栏 ✕」这条路径：
/// 先断言 Closing 不拦这次关闭，再真的 <c>window.Close()</c>，
/// 看应用是否随之结束。若两秒后代码还能继续执行，说明窗口关了但进程赖在后台。
///
/// 只改内存里的 CloseToTray（不调 Save），所以不会动用户的 settings.json。
/// </summary>
public static class ExitCheck
{
    public static async Task<int> RunAsync(Window window, MainViewModel vm,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        await Task.Delay(400);

        var code = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Console.WriteLine($"ShutdownMode = {desktop.ShutdownMode}");

            // 模拟用户在设置页把下拉切到「退出程序」。
            AppSettings.Current.CloseToTray = false;

            var type = window.GetType();
            var decision = type.GetMethod("ShouldCancelClose",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (decision is null)
            {
                Console.WriteLine("找不到 MainWindow.ShouldCancelClose");
                return 2;
            }

            // 直接问那条判定, 不硬造 WindowClosingEventArgs（它的构造函数是 internal）。
            var cancel = decision.Invoke(window, null) is true;
            Console.WriteLine($"CloseToTray=false → 拦截判定={cancel}");
            if (cancel)
            {
                Console.WriteLine("关闭被拦下了（应该退出却收进托盘）→ BUG");
                return 1;
            }

            // 等价于点自绘标题栏的 ✕（库的 OnCloseButtonClicked 就是 Close()）。
            window.Close();
            return 0;
        });

        // 正常退出时 Avalonia 会结束消息循环，下面的延时根本跑不完。
        await Task.Delay(2500);
        Console.WriteLine("窗口已 Close()，但应用仍在运行 → 没有真正退出（BUG）");
        return code == 0 ? 1 : code;
    }
}
