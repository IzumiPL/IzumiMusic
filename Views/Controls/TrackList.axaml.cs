using System;
using System.Collections;
using System.Collections.Specialized;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using IzumiMusic.Messaging;
using IzumiMusic.Models;
using IzumiMusic.Services.Runtime;
using IzumiUI.Controls;
using IzumiUI.Windowing;

namespace IzumiMusic.Views.Controls;

/// <summary>
/// 曲目表视图。
///
/// 除了画列表，还负责一件事：**切页回来时滚到正在播放的那一行**。
/// 页面切走再切回来时列表控件会被重建（行对象也是新的一批），
/// 所以「选中当前曲目」不能靠保引用，只能按 key 重新找下标，再把虚拟列表滚过去。
///
/// **它不认识任何 ViewModel**：列表内容取自自己那个 <see cref="ItemsControl"/> 的
/// <c>ItemsSource</c>（绑定给的），播放状态取自 <see cref="PlaybackSnapshot"/>，
/// 要翻页就发一条 <see cref="LoadMoreTracksMessage"/> 让列表的主人自己认领。
/// </summary>
public partial class TrackList : UserControl
{
    /// <summary>
    /// 一行占的高度：XAML 里行高 48 + 上下各 1px 间距。
    /// 视图用它算「滚到正在播放那一行」的偏移，不必等容器实测。
    /// </summary>
    public const double RowStride = 50;

    private bool _scrollQueued;
    private bool _hooked;

    /// <summary>列表里的那个滚动条。滚动到底要触发「加载下一页」，所以得握着它。</summary>
    private ScrollViewer? _scroller;

    /// <summary>当前正在显示的列表。整份换掉（Reset）时才滚回正在播的那一行。</summary>
    private INotifyCollectionChanged? _items;

    public TrackList()
    {
        InitializeComponent();

        AttachedToVisualTree += (_, _) => Hook();
        DetachedFromVisualTree += (_, _) => Unhook();
    }

    private void Hook()
    {
        if (_hooked)
            return;

        _hooked = true;
        HookItems();

        // 模板可能还没套上，等这一帧布局完再找滚动条 / 再看一眼列表。
        Dispatcher.UIThread.Post(
            () =>
            {
                HookItems();
                HookScroller();
            },
            DispatcherPriority.Loaded);

        // 页面本身是 IsVisible=false 隐藏的，子控件的 IsVisible 属性不会变，
        // 所以要看「生效可见性」——它才是跟着祖先联动的那一个（普通 CLR 属性，没有 AvaloniaProperty）。
        ((INotifyPropertyChanged)this).PropertyChanged += OnSelfPropertyChanged;

        // 页面是复用的：切回来时列表里已经有内容，不会再有 CollectionChanged，
        // 所以挂上去的时候自己滚一次（没在播时下面会直接返回）。
        QueueScroll();
    }

    private void Unhook()
    {
        if (!_hooked)
            return;

        _hooked = false;
        if (_items is not null)
            _items.CollectionChanged -= OnItemsChanged;
        _items = null;

        ((INotifyPropertyChanged)this).PropertyChanged -= OnSelfPropertyChanged;
        UnhookScroller();
    }

    /// <summary>
    /// 盯上列表控件现在显示的那份集合。
    /// 页面实例是单例、集合也是长命的，正常情况下只会挂一次；
    /// 这里仍按引用比对，重新挂载时不会重复订阅也不会漏。
    /// </summary>
    private void HookItems()
    {
        var source = TrackItems.ItemsSource as INotifyCollectionChanged;
        if (ReferenceEquals(source, _items))
            return;

        if (_items is not null)
            _items.CollectionChanged -= OnItemsChanged;

        _items = source;

        if (_items is not null)
            _items.CollectionChanged += OnItemsChanged;
    }

    private void OnSelfPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IsEffectivelyVisible) && IsEffectivelyVisible)
            QueueScroll();
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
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
    /// 离底部不到 320px 就去取下一页。
    /// 提前取而不是等真滚到底，页面才不会出现「到头了停一下再冒出来」的空白。
    ///
    /// 该不该取、正在取没取过，由列表的主人判断（消息的处理方会先看自己的
    /// <c>LoadMoreCommand.CanExecute</c>），视图只管喊一声。
    /// </summary>
    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_scroller is not { } scroller)
            return;

        var remaining = scroller.Extent.Height - scroller.Viewport.Height - scroller.Offset.Y;
        if (remaining > 320)
            return;

        if (_items is null)
            return;

        AppMessage.Send(new LoadMoreTracksMessage(_items));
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
        // 正在播的哪一行由列表自己决定，不看外壳：换个页面、换份队列都不用同步。
        var key = PlaybackSnapshot.Current.NowPlayingKey;
        if (key.Length == 0 || TrackItems.ItemsSource is not IEnumerable items)
            return;

        var index = -1;
        var i = 0;
        foreach (var item in items)
        {
            if (item is TrackRow row && string.Equals(row.Track.Key, key, StringComparison.Ordinal))
            {
                index = i;
                break;
            }

            i++;
        }

        if (index < 0)
            return;

        var scroller = this.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (scroller is null)
            return;

        // 让正在播放的行停在视口上方 1/4 处，前后文都能看见。
        var target = Math.Max(0, index * RowStride - 80);
        var max = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
        scroller.Offset = new Vector(scroller.Offset.X, Math.Min(target, max));
    }

    // ---------------------------------------------------------------- 右键菜单

    private void OnRowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control source || source.DataContext is not TrackRow row)
            return;

        BuildRowMenu(row).Open(source);
        e.Handled = true;
    }

    /// <summary>
    /// 搭出一行的右键菜单。
    ///
    /// 用的是库里的 <see cref="IzumiContextMenu"/>（带滑入动画的 ContextMenu）。
    /// 菜单在代码里现搭而不是写在 DataTemplate 里：一来虚拟化下每行都挂一个
    /// <c>ContextFlyout</c> 太浪费，二来「添加到」的子项要按当前账号的歌单动态生成，
    /// 代码里直接握着 <see cref="MenuItem"/> 也更省事——菜单不在可视树里，
    /// <c>$parent</c> 那套绑定在 Flyout 里是不可靠的。
    ///
    /// 宽度统一走 <see cref="RowMenu"/>：长专辑名不会再把这个菜单撑成一条横贯屏幕的条子。
    /// </summary>
    internal IzumiContextMenu BuildRowMenu(TrackRow row)
    {
        var menu = RowMenu.Create();

        // 谁能提供哪些动作由 ViewModel 决定：View 发一条请求，收到的是一份「做什么」的清单，
        // 点下去再发回去执行。这里不认识任何 ViewModel 类型。
        var request = new TrackMenuRequestMessage(row);
        AppMessage.Send(request);

        // 「添加到」是一个一级入口，歌单全在它的二级菜单里。
        // 账号里有几十张歌单时，平铺会把菜单顶到屏幕外面，一级看上去也全是「歌单名」。
        // 位置固定跟在「添加到播放列表」后面（两项都是「这首 -> 加到哪儿」），
        // 那样即使哪天页面没给这一项，也不至于把子菜单漏掉。
        var addTo = BuildAddToMenu(request.PlaylistTargets, row);
        var addToPlaced = false;

        var group = 0;
        foreach (var command in request.Commands)
        {
            var next = command.Action switch
            {
                TrackMenuAction.CopyTitle or TrackMenuAction.CopyTitleAndArtist => 1,
                TrackMenuAction.ViewArtist or TrackMenuAction.ViewAlbum => 2,
                TrackMenuAction.AddToQueue or TrackMenuAction.AddToPlaylist => 3,
                _ => 4,
            };

            if (group != 0 && next != group)
                menu.Items.Add(new Separator());

            group = next;
            var captured = command;
            menu.Items.Add(command.IsDanger
                ? RowMenu.DangerItem(command.Header, () => InvokeAsync(captured, row))
                : RowMenu.Item(command.Header, () => InvokeAsync(captured, row)));

            if (command.Action == TrackMenuAction.AddToQueue)
            {
                menu.Items.Add(addTo);
                addToPlaced = true;
            }
        }

        if (!addToPlaced)
            menu.Items.Add(addTo);

        return menu;
    }

    /// <summary>
    /// 「添加到」子菜单：一级只露一行，歌单全在二级。
    ///
    /// 没登录 / 一张歌单都没有时也留着这个入口，里面放一条灰的说明——
    /// 直接不出现的话，看起来就像这个软件没有「加进歌单」这个功能。
    /// </summary>
    private static MenuItem BuildAddToMenu(IReadOnlyList<TrackMenuCommand> targets, TrackRow row)
    {
        var parent = new MenuItem { Header = RowMenu.Header("添加到") };

        foreach (var target in targets)
        {
            var captured = target;
            parent.Items.Add(RowMenu.Item(captured.Header, () => InvokeAsync(captured, row)));
        }

        if (parent.Items.Count == 0)
            parent.Items.Add(RowMenu.Disabled("登录后可加到歌单"));

        return parent;
    }

    private static Task InvokeAsync(TrackMenuCommand command, TrackRow row)
    {
        AppMessage.Send(new TrackMenuInvokedMessage(command.Action, row, command.Playlist));
        return Task.CompletedTask;
    }
}
