using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using IzumiMusic.Models;
using IzumiMusic.ViewModels;
using IzumiMusic.ViewModels.Pages;
using IzumiUI.Controls;
using IzumiUI.Windowing;

namespace IzumiMusic.Views.Controls;

/// <summary>
/// 曲目表视图。
///
/// 除了画列表，还负责一件事：**切页回来时滚到正在播放的那一行**。
/// 页面切走再切回来时列表控件会被重建（行对象也是新的一批），
/// 所以「选中当前曲目」不能靠保引用，只能按 mid 重新找下标，再把虚拟列表滚过去。
/// </summary>
public partial class TrackList : UserControl
{
    private bool _scrollQueued;
    private bool _hooked;

    /// <summary>列表里的那个滚动条。滚动到底要触发「加载下一页」，所以得握着它。</summary>
    private ScrollViewer? _scroller;


    public TrackList()
    {
        InitializeComponent();

        AttachedToVisualTree += (_, _) => Hook();
        DetachedFromVisualTree += (_, _) => Unhook();
    }

    private PageViewModel? Vm => DataContext as PageViewModel;

    private MainViewModel? Shell => Vm?.Shell;

    private void Hook()
    {
        if (_hooked || Vm is not { } vm)
            return;

        _hooked = true;
        vm.Tracks.CollectionChanged += OnTracksChanged;

        // 模板可能还没套上，等这一帧布局完再找滚动条。
        Dispatcher.UIThread.Post(HookScroller, DispatcherPriority.Loaded);

        // 页面本身是 IsVisible=false 隐藏的，子控件的 IsVisible 属性不会变，
        // 所以要看「生效可见性」——它才是跟着祖先联动的那一个（普通 CLR 属性，没有 AvaloniaProperty）。
        ((INotifyPropertyChanged)this).PropertyChanged += OnSelfPropertyChanged;

        // 页面是复用的：切回来时列表里已经有内容，不会再有 CollectionChanged，
        // 所以挂上去的时候自己滚一次。
        if (vm.Tracks.Count > 0)
            QueueScroll();
    }

    private void Unhook()
    {
        if (!_hooked)
            return;

        _hooked = false;
        if (Vm is { } vm)
            vm.Tracks.CollectionChanged -= OnTracksChanged;
        ((INotifyPropertyChanged)this).PropertyChanged -= OnSelfPropertyChanged;
        UnhookScroller();
    }

    private void OnSelfPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IsEffectivelyVisible) && IsEffectivelyVisible)
            QueueScroll();
    }

    private void OnTracksChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // 只有「整份换掉」才滚回正在播放那一行。翻页是往尾部 Add，
        // 这时把视口拽回去，用户正看着的下一页就跑了。
        if (e.Action != NotifyCollectionChangedAction.Reset)
            return;

        if (IsEffectivelyVisible)
            QueueScroll();
    }

    // ---------------------------------------------------------------- 滚到底加载

    private void HookScroller()
    {
        if (_scroller is not null)
            return;

        _scroller = this.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (_scroller is not null)
            _scroller.ScrollChanged += OnScrollChanged;
    }

    private void UnhookScroller()
    {
        if (_scroller is null)
            return;

        _scroller.ScrollChanged -= OnScrollChanged;
        _scroller = null;
    }

    /// <summary>
    /// 离底部不到一屏的 1/3 就去取下一页。
    /// 提前取而不是等真滚到底，页面才不会出现「到头了停一下再冒出来」的空白。
    /// </summary>
    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_scroller is not { } scroller || Vm is not { } vm)
            return;

        if (!vm.HasMore || vm.IsLoadingMore || vm.IsBusy)
            return;

        var remaining = scroller.Extent.Height - scroller.Viewport.Height - scroller.Offset.Y;
        if (remaining > 320)
            return;

        vm.LoadMoreCommand.Execute(null);
    }

    /// <summary>
    /// 一帧内只滚一次。换列表是「Clear + 逐条 Add」，
    /// 每加一条都滚一次会白跑几百趟。
    /// </summary>
    private void QueueScroll()
    {
        if (_scrollQueued)
            return;

        _scrollQueued = true;
        Dispatcher.UIThread.Post(
            () =>
            {
                _scrollQueued = false;
                ScrollToNowPlaying();
            },
            DispatcherPriority.Loaded);
    }

    private void ScrollToNowPlaying()
    {
        if (Shell is not { } shell)
            return;

        var index = shell.IndexOfNowPlaying();
        if (index < 0)
            return;

        var scroller = this.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (scroller is null)
            return;

        // 让正在播放的行停在视口上方 1/4 处，前后文都能看见。
        var target = Math.Max(0, index * MainViewModel.TrackRowStride - 80);
        var max = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
        scroller.Offset = new Vector(scroller.Offset.X, Math.Min(target, max));
    }

    // ---------------------------------------------------------------- 右键菜单

    private void OnRowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control source || source.DataContext is not TrackRow row || Vm is null)
            return;

        BuildRowMenu(row).Open(source);
        e.Handled = true;
    }

    /// <summary>
    /// 搭出一行的右键菜单。
    ///
    /// 用的是库里的 <see cref="IzumiContextMenu"/>（带滑入动画的 ContextMenu）。
    /// 菜单在代码里现搭而不是写在 DataTemplate 里：一来虚拟化下每行都挂一个
    /// <c>ContextFlyout</c> 太浪费，二来「添加到歌单」的子项要按当前账号的歌单动态生成，
    /// 代码里直接握着 <see cref="MenuItem"/> 也更省事——菜单不在可视树里，
    /// <c>$parent</c> 那套绑定在 Flyout 里是不可靠的。
    ///
    /// 宽度统一走 <see cref="RowMenu"/>：长专辑名不会再把这个菜单撑成一条横贯屏幕的条子。
    /// </summary>
    internal IzumiContextMenu BuildRowMenu(TrackRow row)
    {
        var vm = Vm!;
        var shell = vm.Shell;
        var menu = RowMenu.Create();

        menu.Items.Add(RowMenu.Item("复制歌名", () => CopyAsync(row.Title)));
        menu.Items.Add(RowMenu.Item("复制歌名和歌手", () => CopyAsync($"{row.Title} - {row.Artist}")));
        menu.Items.Add(new Separator());
        menu.Items.Add(RowMenu.Item($"查看歌手 {row.Artist}", () => shell.ViewArtistAsync(row)));
        menu.Items.Add(RowMenu.Item($"查看专辑 {row.Album}", () => shell.ViewAlbumAsync(row)));
        menu.Items.Add(new Separator());

        // 加进正在播放的那一串：队列是开播时的快照，这条只是往末尾补一首。
        menu.Items.Add(RowMenu.Item("添加到播放列表", () => shell.AddToQueueAsync(row)));

        // 加到别的歌单：登录了才列得出来，没歌单时给一句说明，别弹个空子菜单。
        var addTo = new MenuItem { Header = RowMenu.Header("添加到歌单") };
        if (!shell.IsLoggedIn)
        {
            addTo.Items.Add(RowMenu.Disabled("登录后可用"));
        }
        else if (shell.Playlists.Count == 0)
        {
            addTo.Items.Add(RowMenu.Disabled("还没有歌单"));
        }
        else
        {
            foreach (var playlist in shell.Playlists)
            {
                var target = playlist;
                addTo.Items.Add(RowMenu.Item(target.Name, () => shell.AddToPlaylistAsync(row, target)));
            }
        }
        menu.Items.Add(addTo);

        // 「从歌单移除」只有正看着某个歌单时才有意义。
        if (vm.CanRemoveFromPlaylist && vm is PlaylistsPageViewModel { SelectedPlaylist: { } current })
            menu.Items.Add(RowMenu.DangerItem($"从「{current.Name}」移除", () => shell.RemoveFromCurrentPlaylistAsync(row)));

        // 本地页：把这条记录从列表里拿掉，磁盘上的文件不动。
        if (vm.CanRemoveFromLocal)
            menu.Items.Add(RowMenu.DangerItem("从列表中移除", () => shell.RemoveLocalTrackAsync(row)));

        return menu;
    }

    private async Task CopyAsync(string text)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
            return;

        try
        {
            await clipboard.SetTextAsync(text);
            Shell?.Say($"已复制：{text}");
        }
        catch (Exception ex)
        {
            Shell?.Say($"复制失败：{ex.Message}");
        }
    }
}
