using System;
using Avalonia.Controls;
using Avalonia.Input;
using IzumiUI.Controls;
using Lunote.Messaging;
using Lunote.Models;
using Lunote.Services.Runtime;
using Lunote.Views.Controls;

namespace Lunote.Views.Pages;

/// <summary>首页：横幅 + 排行榜 + 猜你喜欢 + 热门单曲 + 我的歌单。逻辑全在 ViewModel 上。</summary>
public partial class HomePage : UserControl
{
    public HomePage()
    {
        InitializeComponent();
    }

    private void OnAlsoListeningContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control { DataContext: TrackRow row } source)
            return;

        BuildAlsoListeningMenu(row).Open(source);
        e.Handled = true;
    }

    /// <summary>
    /// 「也在听」一行的右键菜单。
    ///
    /// 这些行不在曲目表里，借不到 TrackList 的菜单，但动作仍走同一套消息：
    /// 问外壳要一份歌单清单用于「添加到」二级菜单，其余点下去回发 TrackMenuInvokedMessage。
    /// 收藏项按当前索引显示「添加到我喜欢 / 从「我喜欢」移除」，和播放岛队列行一致。
    /// </summary>
    internal IzumiContextMenu BuildAlsoListeningMenu(TrackRow row)
    {
        var menu = RowMenu.Create();

        var request = new TrackMenuRequestMessage(row);
        AppMessage.Send(request);

        var liked = LikedCatalog.Current.IsLiked(row.Track.Mid);
        menu.Items.Add(RowMenu.Item(
            liked ? "从「我喜欢」移除" : "添加到我喜欢",
            () => AppMessage.Send(new ToggleLikeRequestMessage(row))));

        menu.Items.Add(RowMenu.BuildAddToSubmenu(request.PlaylistTargets, row));
        menu.Items.Add(new Separator());

        menu.Items.Add(RowMenu.Item("下一首播放",
            () => AppMessage.Send(new TrackMenuInvokedMessage(TrackMenuAction.PlayNext, row))));
        menu.Items.Add(RowMenu.Item("添加到播放列表",
            () => AppMessage.Send(new TrackMenuInvokedMessage(TrackMenuAction.AddToQueue, row))));
        menu.Items.Add(new Separator());

        menu.Items.Add(RowMenu.Item("复制歌名",
            () => RowMenu.CopyTextAsync(this, row.Title, "歌名")));
        menu.Items.Add(RowMenu.Item("复制歌名和歌手",
            () => RowMenu.CopyTextAsync(this, $"{row.Title} - {row.Artist}", "歌名和歌手")));
        menu.Items.Add(new Separator());

        menu.Items.Add(RowMenu.Item($"查看歌手 {row.Artist}",
            () => AppMessage.Send(new TrackMenuInvokedMessage(TrackMenuAction.ViewArtist, row))));
        menu.Items.Add(RowMenu.Item($"查看专辑 {row.Album}",
            () => AppMessage.Send(new TrackMenuInvokedMessage(TrackMenuAction.ViewAlbum, row))));

        return menu;
    }
}
