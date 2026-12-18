using Avalonia.Controls;
using Lunote.Messaging;

namespace Lunote.Views.Pages;

/// <summary>搜索结果页: 顶栏搜索后落到这里, 四段结果各自滚动翻页.</summary>
public partial class SearchPage : UserControl
{
    /// <summary>离底这么远就喊加载下一页, 和 TrackList 用同一个阈值.</summary>
    private const double LoadMoreThreshold = 320;

    public SearchPage()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 专辑 / 歌单 / 歌手三段滚到接近底部时发消息翻页.
    /// 不在 View 里认 ViewModel, 和曲目表的 LoadMoreTracksMessage 走同一套消息机制.
    /// </summary>
    private void OnResultScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer viewer || viewer.Extent.Height <= 0)
            return;

        if (viewer.Offset.Y + viewer.Viewport.Height < viewer.Extent.Height - LoadMoreThreshold)
            return;

        AppMessage.Send(new LoadMoreSearchMessage());
    }
}
