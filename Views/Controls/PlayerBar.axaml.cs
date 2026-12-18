using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using IzumiUI.Controls;
using IzumiUI.Styling;
using Lunote.Messaging;
using Lunote.Models;
using Lunote.Services;
using Lunote.Services.Runtime;

namespace Lunote.Views.Controls;

/// <summary>
/// 底部播放条。主窗口和歌词页共用这一个控件，DataContext 都是外壳状态，
/// 所以两处的进度、播放状态、收藏状态天然是同一份，不需要中间再同步一层。
/// code-behind 只处理纯视图交互，需要改播放状态就发消息。
/// </summary>
public partial class PlayerBar : UserControl
{
    private readonly Border? _mask;
    private readonly PathIcon? _maskIcon;
    private readonly MenuItem? _addToPlaylistMenu;

    public PlayerBar()
    {
        InitializeComponent();

        _mask = this.FindControl<Border>("Mask");
        _maskIcon = this.FindControl<PathIcon>("MaskIcon");
        _addToPlaylistMenu = this.FindControl<MenuItem>("AddToPlaylistMenu");

        BuildAddToPlaylistItems();

        // 登录 / 退出 / 新建歌单之后，这条子菜单的内容要跟着换。
        PlaylistCatalog.Current.Items.CollectionChanged += (_, _) =>
            Dispatcher.UIThread.Post(BuildAddToPlaylistItems);
        IzumiTheme.Instance.ThemeChanged += UpdateMoreButtonResources;
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private void OnMuteClicked(object? sender, PointerReleasedEventArgs e)
        => AppMessage.Send(new VolumeMessage(0));

    /// <summary>
    /// 按 <see cref="PlaylistCatalog"/> 重建「添加到」的子项。
    ///
    /// 每条子项直接挂一个 <see cref="MenuItem"/>：歌单是运行期数据，
    /// XAML 里既写不出条数，也没法给生成的容器塞命令，索性在这里建干净的。
    /// </summary>
    private void BuildAddToPlaylistItems()
    {
        if (_addToPlaylistMenu is not { } menu)
            return;

        menu.Items.Clear();

        foreach (var playlist in PlaylistCatalog.Current.Items)
        {
            var item = new MenuItem
            {
                Header = playlist.Name,
                Tag = playlist,
            };

            item.Click += OnAddToPlaylistClicked;
            menu.Items.Add(item);
        }

        if (menu.Items.Count == 0)
            menu.Items.Add(new MenuItem { Header = "登录后可加到歌单", IsEnabled = false });
    }

    private void OnAddToPlaylistClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: PlaylistRow playlist })
            return;

        // 正在播的那一行以共享快照为准：播放条不认识 ViewModel。
        if (PlaybackSnapshot.Current.Track is not { } row)
            return;

        AppMessage.Send(new TrackMenuInvokedMessage(TrackMenuAction.AddToPlaylist, row, playlist));
    }

    /// <summary>「复制歌手」：当前曲目为空时菜单项已置灰，这里只做写剪贴板。</summary>
    private void OnCopyArtistClicked(object? sender, RoutedEventArgs e)
    {
        if (PlaybackSnapshot.Current.Track is not { } row)
            return;

        if (string.IsNullOrWhiteSpace(row.Artist))
        {
            InfoBarService.Warn("这一首没有歌手信息可复制");
            return;
        }

        _ = RowMenu.CopyTextAsync(this, row.Artist, "歌手");
    }

    /// <summary>「复制歌名和歌手」：和曲目表右键的「复制歌名和歌手」保持同一格式。</summary>
    private void OnCopyTitleAndArtistClicked(object? sender, RoutedEventArgs e)
    {
        if (PlaybackSnapshot.Current.Track is not { } row)
            return;

        _ = RowMenu.CopyTextAsync(this, $"{row.Title} - {row.Artist}", "歌名和歌手");
    }

    /// <summary>
    /// 自检用：把「更多」菜单真的打开一次，把里面已经建出来的条目交出来。
    ///
    /// 菜单是 Flyout，平时截图拍不到，绑定错了也不会有任何报错——
    /// 所以自检只能真开一次，看看几项是不是都在、命令有没有接上。
    /// </summary>
    internal IReadOnlyList<MenuItem> OpenMoreMenu()
    {
        if (this.FindControl<ToolButton>("MoreButton") is not { Flyout: MenuFlyout flyout } button)
            return [];

        // 已经开着就先关掉，免得连开两次拿到旧的可视树。
        flyout.Hide();
        flyout.ShowAt(button);

        return flyout.Popup.Child is Visual presenter
            ? presenter.GetVisualDescendants().OfType<MenuItem>().ToList()
            : [];
    }

    /// <summary>自检用完把菜单收起来。</summary>
    internal void CloseMoreMenu()
    {
        if (this.FindControl<ToolButton>("MoreButton") is { Flyout: { } flyout })
            flyout.Hide();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TagProperty)
        {
            var tag = Tag?.ToString();
            if (tag != null && tag == "mask_icon_down")
            {
                _maskIcon?.RenderTransform = new RotateTransform(180);
                UpdateMoreButtonResources(null, ThemeVariant.Default);
                this.FindControl<Button>("TransparentButton")?.IsVisible = true;
            }
        }
    }

    private void UpdateMoreButtonResources(object? sender, ThemeVariant theme)
    {
        var tb = this.FindControl<ToolButton>("MoreButton");
        if (tb != null)
        {
#if DEBUG      
            Debug.WriteLine("update more tb resources");
#endif
            SolidColorBrush foreground1;
            SolidColorBrush foreground2;
            SolidColorBrush border;
            if (IzumiTheme.Instance.IsDarkTheme)
            {
                foreground1 = SolidColorBrush.Parse("#F2F2F2");
                foreground2 = SolidColorBrush.Parse("#8C8C8C");
                border = SolidColorBrush.Parse("#2B2B2B");
            }
            else
            {
                foreground1 = SolidColorBrush.Parse("#0B0B0B");
                foreground2 = SolidColorBrush.Parse("#585858");
                border = SolidColorBrush.Parse("#E9E9E9");
            }

            tb.Resources["ForegroundBrush"] = foreground1;
            tb.Resources["ForegroundTertiaryBrush"] = foreground2;
            tb.Resources["BorderBrush"] = border;
        }
    }

    private void OnRootBorderPointerEntered(object? sender, PointerEventArgs e)
    {
        if (_mask is null || _maskIcon is null)
            return;

        _mask.IsVisible = true;
        _maskIcon.IsVisible = true;
        _mask.Opacity = 1;
        _maskIcon.Opacity = 1;
    }

    private void OnRootBorderPointerExited(object? sender, PointerEventArgs e)
    {
        if (_mask is null || _maskIcon is null)
            return;

        _mask.Opacity = 0;
        _maskIcon.Opacity = 0;
        _mask.IsVisible = false;
        _maskIcon.IsVisible = false;
    }

    private void OnUnlockDesktopLyrics(object? sender, PointerPressedEventArgs e)
    {
        if (e.Properties.IsRightButtonPressed)
        {
            AppMessage.Send(new UnlockDesktopLyricsMessage());
            AppSettings.Current.DesktopLyricsIsLock = false;
            AppSettings.Current.Save();
            Console.WriteLine("Unlock Desktop Lyrics");
        }
    }
}
