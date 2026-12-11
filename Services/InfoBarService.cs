using IzumiUI.Controls;

namespace IzumiMusic.Services;

/// <summary>
/// 全局提示条服务：只持有 <c>IzumiWindow</c> 模板里那台管理器，不做任何包装。
///
/// 主窗口 Loaded 之后由 <c>MainWindow.AttachInfoBar</c> 注册宿主并赋值：
/// <code>
/// InfoBarHost.RegisterManager&lt;InfoBarManager&gt;();
/// InfoBarService.InfoBarManager = InfoBarHost.GetManager&lt;InfoBarManager&gt;();
/// </code>
/// 之后 View / ViewModel 直接调管理器自己的方法弹条，一律用「title + content」两段式：
/// <c>title</c> 是等级短标签（提示 / 成功 / 警告 / 错误），<c>content</c> 才是具体消息。
/// <code>
/// InfoBarService.InfoBarManager.Information("提示", "已复制");
/// InfoBarService.InfoBarManager.Error("错误", "播放失败：无权限", duration: 5200);
/// </code>
/// 其余参数库都有默认值（Top 位置、普通条 3000ms）。错误条库默认常驻，
/// 所以失败类调用点显式给时长。
/// </summary>
public static class InfoBarService
{
    /// <summary>全局唯一的管理器。注册前为 <c>null</c>，注册后整个应用共用这一台。</summary>
    public static InfoBarManager InfoBarManager { get; set; } = null!;
}
