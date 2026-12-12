using Avalonia.Threading;
using IzumiUI.Controls;

namespace IzumiMusic.Services;

/// <summary>
/// 全局提示条服务：只持有 <c>IzumiWindow</c> 模板里那台管理器，外加一组不带管理器的快捷方法。
///
/// 主窗口 Loaded 之后由 <c>MainWindow.AttachInfoBar</c> 注册宿主并赋值：
/// <code>
/// InfoBarHost.RegisterManager&lt;InfoBarManager&gt;();
/// InfoBarService.InfoBarManager = InfoBarHost.GetManager&lt;InfoBarManager&gt;();
/// </code>
/// 之后一律用「title + content」两段式：<c>title</c> 是等级短标签（提示 / 成功 / 警告 / 错误），
/// <c>content</c> 才是具体消息。
/// <code>
/// InfoBarService.Info("已复制");
/// InfoBarService.Error("播放失败：无权限");
/// </code>
/// 快捷方法替调用方处理两件事：宿主还没注册时静默丢弃（启动早期弹条没有地方放），
/// 以及调用线程不是 UI 线程时切回 UI 再弹（接口回调里弹条是常态）。
/// </summary>
public static class InfoBarService
{
    /// <summary>全局唯一的管理器。注册前为 <c>null</c>，注册后整个应用共用这一台。</summary>
    public static InfoBarManager InfoBarManager { get; set; } = null!;

    public static void Info(string content) => Show("提示", content, InfoBarSeverity.Informational);

    public static void Success(string content) => Show("成功", content, InfoBarSeverity.Success);

    public static void Warn(string content) => Show("警告", content, InfoBarSeverity.Warning);

    public static void Error(string content) => Show("错误", content, InfoBarSeverity.Error);

    /// <summary>弹一条指定等级的提示。只给少数需要自定义 title 的场合用。</summary>
    public static void Show(string title, string content, InfoBarSeverity severity)
    {
        // 主窗口 Loaded 之前没有管理器：这时弹条没有宿主，丢掉比抛异常好。
        if (InfoBarManager is not { } manager)
            return;

        void Push()
        {
            switch (severity)
            {
                case InfoBarSeverity.Success:
                    manager.Success(title, content);
                    break;
                case InfoBarSeverity.Warning:
                    manager.Warning(title, content);
                    break;
                case InfoBarSeverity.Error:
                    // 库的 Error 默认常驻（duration = -1），失败提示一直挂着会挡住列表。
                    manager.Error(title, content, duration: 5200);
                    break;
                default:
                    manager.Information(title, content);
                    break;
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
            Push();
        else
            Dispatcher.UIThread.Post(Push);
    }
}
