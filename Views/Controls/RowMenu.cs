using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using IzumiUI.Controls;
using IzumiUI.Styling;

namespace IzumiMusic.Views.Controls;

/// <summary>
/// 右键菜单的公共零件。曲目表、播放列表抽屉都用它搭菜单。
///
/// 菜单宽度的坑全在这里收口: 表头直接给字符串的话, 模板里的 SmoothScrollViewer
/// 会按无限宽去量内容, 一句「查看专辑 某张名字特别长的专辑」就能把菜单撑到上千像素,
/// 同一份菜单里再混几个短项, 看起来就是忽宽忽窄。
/// 统一换成限宽 + 省略号的 TextBlock 之后, 每一行都停在上限内, 菜单多长都不跳;
/// 完整文字塞进 ToolTip, 长标题仍然看得到。
/// </summary>
internal static class RowMenu
{
    /// <summary>表头文字的最大宽度。加上内边距正好落在下面那组 Min/MaxWidth 里。</summary>
    private const double HeaderWidth = 196;

    /// <summary>文字超过这个长度才挂 ToolTip, 短标题挂上去只是多一层浮层。</summary>
    private const int ToolTipThreshold = 12;

    /// <summary>新建一个宽度受控的菜单。</summary>
    public static IzumiContextMenu Create() => new()
    {
        MinWidth = 216,
        MaxWidth = 280,
    };

    /// <summary>一项能点的菜单。</summary>
    public static MenuItem Item(string text, Func<Task> action)
    {
        var item = new MenuItem { Header = Header(text) };
        item.Click += async (_, _) =>
        {
            try
            {
                await action();
            }
            catch (Exception ex)
            {
                // 菜单是即发即忘的, 不能让异常冒到 UI 线程外面去。
                Console.WriteLine($"菜单动作失败：{ex.Message}");
            }
        };
        return item;
    }

    public static MenuItem DangerItem(string text, Func<Task> action)
    {
        var item = Item(text, action);
        item.Foreground = Brush.Parse(IzumiTheme.Instance.IsDarkTheme ? "#FF736D" : "#CD1526");
        return item;
    }


    public static MenuItem Item(string text, Action action) =>
        Item(text, () =>
        {
            action();
            return Task.CompletedTask;
        });

    public static MenuItem DangerItem(string text, Action action) =>
        DangerItem(text, () =>
        {
            action();
            return Task.CompletedTask;
        });

    /// <summary>一项点不动的菜单(灰的), 用来说明「为什么没有」。</summary>
    public static MenuItem Disabled(string text) => new()
    {
        Header = Header(text),
        IsEnabled = false,
    };

    /// <summary>限宽表头。文字比上限长时补一个 ToolTip, 免得内容被省略号吃掉。</summary>
    public static TextBlock Header(string text)
    {
        var block = new TextBlock
        {
            Text = text,
            MaxWidth = HeaderWidth,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (text.Length > ToolTipThreshold)
            ToolTip.SetTip(block, text);

        return block;
    }
}
