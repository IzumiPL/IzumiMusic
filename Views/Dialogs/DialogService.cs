using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using IzumiMusic.Views.Controls;
using IzumiUI.Controls;

namespace IzumiMusic.Views.Dialogs;

/// <summary>
/// 确认 / 输入这类「问一句就走」的小弹窗。
///
/// 统一用 <see cref="ActionDialog"/>，而不是自己拼一个 ContentDialog：
/// 库里的 ActionDialog 自带遮罩、打开动画、默认按钮（回车）和 Esc 取消，
/// 而且按钮的强调 / 次要层级由它按 <c>PrimaryButtonText / CancelButtonText</c> 自动排。
///
/// 这里只做一件事：把「标题 + 一句话 + 两个按钮」拼成控件树，等结果。
/// 调用方拿 bool / string?，不用关心对话框本身。
/// </summary>
public static class DialogService
{
    /// <summary>
    /// 问「要不要」。主按钮是确认动作（删除 / 移除），取消为默认按钮时才安全。
    /// </summary>
    /// <param name="cancelText">传 null 就只留一个确认按钮（用于「知道了」这种纯提示）。</param>
    public static async Task<bool> ConfirmAsync(
        Visual anchor,
        string title,
        string message,
        string primaryText,
        string? cancelText = "取消")
    {
        var text = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Foreground = Brush("ForegroundSecondaryBrush"),
        };

        var dialog = new ActionDialog
        {
            Title = title,
            Content = text,
            ContentWidth = 400,
            PrimaryButtonText = primaryText,
            CancelButtonText = cancelText,
            // 默认停在主按钮上。ActionDialog 会把「默认按钮」标成强调色，
            // 所以这里必须选真正要执行的那个——反过来标成强调色的会是「取消」，
            // 一眼看上去像「取消才是主要动作」。
            DefaultButton = ActionDialogButton.Primary,
            CloseButtonIsVisible = true,
        };

        var result = await dialog.ShowAsync(TopLevelOf(anchor));
        return result == ActionDialogResult.Primary;
    }

    /// <summary>
    /// 问一句话（目录名这类）。取消 / 关窗返回 null，确定返回去掉首尾空白的文本。
    /// </summary>
    public static async Task<string?> PromptAsync(
        Visual anchor,
        string title,
        string hint,
        string initialValue,
        string primaryText = "确定",
        string placeholder = "")
    {
        var box = new TextBox
        {
            Text = initialValue,
            Watermark = placeholder,
            FontSize = 13,
            MaxLength = 40,
        };

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = hint,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = Brush("ForegroundSecondaryBrush"),
        });
        panel.Children.Add(box);

        var dialog = new ActionDialog
        {
            Title = title,
            Content = panel,
            ContentWidth = 400,
            PrimaryButtonText = primaryText,
            CancelButtonText = "取消",
            DefaultButton = ActionDialogButton.Primary,
            CloseButtonIsVisible = true,
        };

        // 打开就选中原文：用户多半只是改一两个字，直接覆盖比重打一遍省事。
        dialog.Opened += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };

        var result = await dialog.ShowAsync(TopLevelOf(anchor));
        if (result != ActionDialogResult.Primary)
            return null;

        var value = box.Text?.Trim() ?? "";
        return value.Length == 0 ? null : value;
    }

    /// <summary>
    /// 找宿主窗口。控件还没挂到窗口上时（构造期调用的极端情况）退回主窗口，
    /// 实在没有就让 ShowAsync 自己按「当前激活的窗口」挑。
    /// </summary>
    private static TopLevel? TopLevelOf(Visual anchor) =>
        TopLevel.GetTopLevel(anchor) ?? (Application.Current?.ApplicationLifetime as
            Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    /// <summary>按资源键取画刷；找不到就用次要前景色兜底，别让弹窗因为缺资源炸掉。</summary>
    private static IBrush Brush(string key) =>
        Application.Current?.TryGetResource(key, null, out var value) == true && value is IBrush brush
            ? brush
            : Brushes.Gray;
}
