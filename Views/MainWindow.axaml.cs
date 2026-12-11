using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using IzumiMusic.Models;
using IzumiMusic.Services;
using IzumiMusic.ViewModels;
using IzumiMusic.Views.Controls;
using IzumiMusic.Views.Dialogs;
using IzumiUI.Controls;
using IzumiUI.Icons;
using IzumiUI.Windowing;

namespace IzumiMusic.Views;

/// <summary>
/// 主窗口。继承 <see cref="IzumiWindow"/> 而不是裸 <see cref="Window"/>，
/// 这样标题栏、圆角、投影都由库统一绘制，三个平台的观感一致，
/// 也不会出现「内容区是 Fluent、标题栏还是系统老样式」的割裂。
///
/// 这里还管两件「视图才有资格管」的事：
/// <list type="bullet">
/// <item>侧栏是静态 XAML + 动态歌单子项，点击要翻成导航命令；</item>
/// <item>登录 / 新建歌单 / 改名 / 删除确认都是 ActionDialog，弹窗需要窗口实例。</item>
/// </list>
/// ViewModel 只暴露状态（IsLoginOpen 之类），开不开窗由这里决定——
/// 这样命令行自检（--login-panel）只要改状态就能把同一套弹窗调出来。
/// </summary>
public partial class MainWindow : IzumiWindow
{
    private MainViewModel? _vm;

    private ActionDialog? _loginDialog;
    private ActionDialog? _createDialog;
    private ActionDialog? _renameDialog;

    /// <summary>桌面歌词窗口。状态在 ViewModel 上，真正的窗口在这里开关。</summary>
    private DesktopLyricsWindow? _desktopLyrics;

    /// <summary>系统托盘图标。程序启动就建，和「关闭时收进托盘」这个设置无关。</summary>
    private TrayIcon? _tray;

    /// <summary>
    /// 系统媒体卡（Linux 的 MPRIS）。跟着 ViewModel 走：换 VM 就重建一份，
    /// 真退出时释放总线名——不然下次启动会和「上一个还没散干净的自己」抢名字。
    /// </summary>
    private Services.MediaSession.NowPlayingBridge? _mediaSession;

    /// <summary>托盘菜单正在准备重建（一次状态变化可能连发好几条通知，合并成一帧）。</summary>
    private bool _trayMenuQueued;

    /// <summary>这次关闭是真的退出，不是「收进托盘」。Closing 里靠它区分。</summary>
    private bool _exiting;

    private bool _isLyricsAnimating;

    /// <summary>整块歌词覆盖层的位移。XAML 里写 x:Name 不会生成字段，直接在这里建。</summary>
    private readonly TranslateTransform _lyricsShift = new();

    /// <summary>窗口还没 Loaded 时收到的「要开弹窗」请求，等 Opened 之后再补。</summary>
    private bool _pendingLogin;

    private bool _pendingCreate;
    private bool _pendingRename;

    /// <summary>重建侧栏子项是 Clear + 逐条 Add，合并到一帧里做，避免建 N 个歌单时重建 N 次。</summary>
    private bool _playlistRebuildQueued;

    /// <summary>本地目录列表重建同样合并到一帧（批量加目录时只重建一次）。</summary>
    private bool _localRebuildQueued;

    /// <summary>提示条宿主只在第一次 Loaded 时注册一次 manager。</summary>
    private bool _infoBarAttached;

    public MainWindow()
    {
        InitializeComponent();

        CreateTrayIcon();

        // 程序层面的退出请求（Cmd 的 Shutdown、系统注销）不该被「收进托盘」拦下：
        // 先把 _exiting 立起来，Closing 就会照正常流程走。
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.ShutdownRequested += OnShutdownRequested;

        InitializeLyricsOverlayTransitions();
        InitializeTitleBar();
        InitializeKeyBindings();
    }

    private void InitializeLyricsOverlayTransitions()
    {
        _lyricsShift.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = TranslateTransform.YProperty,
                Duration = TimeSpan.FromMilliseconds(380),
                Easing = new CubicEaseOut(),
            },
        };
        LyricsOverlay.RenderTransform = _lyricsShift;
    }

    private void InitializeTitleBar()
    {
        TitleBarTemplateSettings.Height = 50;
        TitleBarTemplateSettings.IconIsVisible = false;
        TitleBarTemplateSettings.TitleIsVisible = false;
    }

    private void InitializeKeyBindings()
    {
        KeyBindings.Add(new KeyBinding()
        {
            Gesture = new KeyGesture(Key.F, KeyModifiers.Control),
            Command = new RelayCommand(() => SearchTextBox.Focus())
        });
    }

    private void ShowMainContent()
    {
        NavSidebar.IsVisible = true;
        RootBackground.IsVisible = true;
        PlayerBar.IsVisible = true;
        TitleBarTemplateSettings.ContentIsVisible = true;
    }

    private void HideMainContent()
    {
        NavSidebar.IsVisible = false;
        RootBackground.IsVisible = false;
        PlayerBar.IsVisible = false;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (e.Key != Key.Escape || _vm is not { IsLyricsOpen: true } || _isLyricsAnimating)
            return;

        // 弹窗也吃 Esc：登录 / 新建歌单开着的时候让它先关，别把歌词页一起收掉。
        if (_vm.IsLoginOpen || _vm.IsAddPlaylistOpen || _vm.IsRenameOpen)
            return;

        _vm.CloseLyricsCommand.Execute(null);
        e.Handled = true;
    }

    protected override bool CustomComplexHitTest(InputElement? element)
    {
        if (element is SearchTextBox)
            return false;

        return base.CustomComplexHitTest(element);
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        UpdateTitleBarMargin();
        UpdateDrawerBounds();
        SyncLyricsOverlay();
        AttachInfoBar();
    }

    /// <summary>
    /// 把窗口模板自带的提示条宿主交给 <see cref="InfoBarService"/>。
    ///
    /// <see cref="InfoBarHost"/> 是 <see cref="IzumiWindow"/> 的模板部件，套完模板才有，
    /// 而且 Canvas 要等布局跑过才有真实尺寸（manager 按宿主宽度算消息条的最大宽，
    /// 早一步会算出 0），所以只能在 Loaded 之后注册。
    /// 只注册一次——Loaded 在窗口被重新挂回可视树时会再来一遍，
    /// 而 <c>RegisterManager</c> 对同一个类型会抛。
    /// </summary>
    private void AttachInfoBar()
    {
        if (_infoBarAttached || InfoBarHost is not { } host)
            return;

        _infoBarAttached = true;

        // 宿主这边只负责建那台管理器，剩下的全局调用都走服务持有的同一个实例。
        host.RegisterManager<InfoBarManager>();
        InfoBarService.InfoBarManager = host.GetManager<InfoBarManager>();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
            _vm.Playlists.CollectionChanged -= OnPlaylistsChanged;
            _vm.LocalFolders.CollectionChanged -= OnLocalFoldersChanged;
        }

        _vm = DataContext as MainViewModel;

        // 媒体卡挂在窗口上（而不是 VM 里）：将来 Windows 的 SMTC 要窗口句柄，
        // 而「把窗口抬到前台」也是窗口自己的事。VM 为空时先收掉旧的。
        _mediaSession?.Dispose();
        _mediaSession = _vm is null ? null : Services.MediaSession.NowPlayingBridge.Attach(_vm, ActivateFromExternalRequest);

        if (_vm is null)
            return;

        _vm.PropertyChanged += OnViewModelPropertyChanged;
        _vm.Playlists.CollectionChanged += OnPlaylistsChanged;
        _vm.LocalFolders.CollectionChanged += OnLocalFoldersChanged;
        RebuildPlaylistItems();
        RebuildLocalItems();
        RebuildTrayMenu();
        SyncLyricsOverlay();
    }

    /// <summary>
    /// 让覆盖层的可见性与 ViewModel 对齐。
    ///
    /// 正常流程是属性变化驱动（<see cref="ShowLyricsOverlay"/> / <see cref="HideLyricsOverlay"/>），
    /// 这里是给「窗口出现时歌词已经是打开状态」兜底——截图自检会先设 <c>IsLyricsOpen</c> 再截图，
    /// 不能指望那一下动画跑完。
    /// </summary>
    private void SyncLyricsOverlay()
    {
        // _lyricsHideCts?.Cancel();
        _lyricsShift.Y = 0;
        LyricsOverlay.IsVisible = _vm?.IsLyricsOpen == true;

        // 标题栏内容（搜索框）是画在内容之上的，背景盖不住它。
        // 素材页打开时直接收起标题栏内容，只留模板右上角那排窗口按钮。
        TitleBarTemplateSettings.ContentIsVisible = _vm?.IsLyricsOpen != true;
    }

    /// <summary>
    /// 从底部滑上来。两块底色（封面 / 主题色）由 LyricsView 自己按 HasNowPlaying 切，
    /// 这里只管整块面板的位移。
    /// </summary>
    private async void ShowLyricsOverlay()
    {
        if (_isLyricsAnimating)
            return;

        _isLyricsAnimating = true;

        try
        {
            LyricsOverlay.IsVisible = true;

            _lyricsShift.Y = Math.Max(Bounds.Height, 320);
            Dispatcher.UIThread.Post(() =>
            {
                _lyricsShift.Y = 0;
                Classes.Add("has_lyrics");
            }, DispatcherPriority.Loaded);

            TitleBarTemplateSettings.ContentIsVisible = false;
            await Task.Delay(320);
            HideMainContent();
        }
        finally
        {
            _isLyricsAnimating = false;
        }
    }

    /// <summary>
    /// 滑回窗口下方再撤掉可见性。
    /// 用延迟而不是等过渡回调：DoubleTransition 没有完成事件，
    /// 而这段时间里用户完全可能再点开一次，所以用可取消的 token 记着这一趟。
    /// </summary>
    private async void HideLyricsOverlay()
    {
        if (_isLyricsAnimating)
            return;

        _isLyricsAnimating = true;

        try
        {
            ShowMainContent();
            _lyricsShift.Y = Math.Max(LyricsOverlay.Bounds.Height, Bounds.Height);

            Classes.Remove("has_lyrics");
            await Task.Delay(380);

            if (_vm?.IsLyricsOpen == true)
                return;

            LyricsOverlay.IsVisible = false;
            _lyricsShift.Y = 0;
        }
        finally
        {
            _isLyricsAnimating = false;
        }
    }

    /// <summary>
    /// 侧栏点击。
    ///
    /// 键的格式在 ViewModel 那边定（见 <see cref="MainViewModel.NavKey"/>）：
    /// 固定页用 "home" / "daily" 这种短键，歌单用 "pl:&lt;dissId&gt;"。
    /// 这样侧栏不需要认识任何 ViewModel 类型。
    /// </summary>
    private void OnSidebarItemInvoked(object? sender, SidebarItemInvokedEventArgs e)
    {
        if (_vm is null || e.Item.Key is not { Length: > 0 } key)
            return;

        if (key.StartsWith("pl:", StringComparison.Ordinal))
        {
            if (long.TryParse(key[3..], out var dissId))
            {
                var row = _vm.Playlists.FirstOrDefault(p => p.Brief.DissId == dissId);
                if (row is not null)
                {
                    // 子项只在自己展开时才有行；收起状态下点了别处再选歌单，得先把树摊开，
                    // 否则新选中项在侧栏里没有对应的行可以高亮。
                    if (this.FindControl<SidebarItem>("PlaylistRoot") is { IsExpanded: false } root)
                        root.IsExpanded = true;

                    _vm.PlaylistsPage.SelectPlaylistCommand.Execute(row);
                }
            }

            return;
        }

        // 本地目录：一条目录一个键，点进去只看那一个目录的歌。
        if (key.StartsWith("lf:", StringComparison.Ordinal))
        {
            if (_vm.LocalPage.ActiveFolderId != key[3..])
                _vm.LocalPage.SelectFolder(key[3..]);

            _ = _vm.SwitchToAsync(_vm.LocalPage);
            return;
        }

        // 「我的歌单」是父级，点击只负责折叠 / 展开，本身不是一个页面入口。
        // 但没登录时它下面一条子项都没有，点下去毫无反应，所以这里改成引导登录。
        if (key == "playlists")
        {
            if (!_vm.IsLoggedIn)
                _vm.OpenLoginCommand.Execute(null);
            return;
        }

        var page = key switch
        {
            "home" => MusicPage.Home,
            "daily" => MusicPage.Daily,
            "radio" => MusicPage.Radio,
            "toplist" => MusicPage.Toplist,
            "purchased" => MusicPage.Purchased,
            "settings" => MusicPage.Settings,
            _ => (MusicPage?)null,
        };

        if (page is { } target)
            _vm.SelectPageCommand.Execute(target);
    }

    private void OnPlaylistsChanged(object? sender, EventArgs e)
    {
        if (_playlistRebuildQueued)
            return;

        _playlistRebuildQueued = true;
        Dispatcher.UIThread.Post(
            () =>
            {
                _playlistRebuildQueued = false;
                RebuildPlaylistItems();
            },
            DispatcherPriority.Background);
    }

    /// <summary>
    /// 按当前账号的歌单重建「我的歌单」的子项。
    ///
    /// Sidebar 监听子集合的变化后自己重排，所以这里只管把 <see cref="SidebarItem"/> 造出来，
    /// 不碰展开状态、也不碰行高：行的尺寸与过场都由控件负责。
    /// 子项不带图标（歌单太多时图标会变成噪音），只带首数徽标。
    /// 「新建歌单」不在这一串里——它是侧栏底部的独立按钮，点的是弹窗不是切页。
    /// </summary>
    private void RebuildPlaylistItems()
    {
        if (this.FindControl<SidebarItem>("PlaylistRoot") is not { } root || _vm is null)
            return;

        root.Items.Clear();

        foreach (var playlist in _vm.Playlists)
        {
            root.Items.Add(new SidebarItem
            {
                Header = playlist.Name,
                Key = $"pl:{playlist.Brief.DissId}",
                Badge = playlist.SongCount > 0 ? playlist.SongCount.ToString() : null,
            });
        }

        // 重建之后原来选中的那一行是新对象，绑定不会重新推一次（NavKey 没变），
        // 所以显式按键再认领一次，切页回来时高亮才不会丢。
        if (this.FindControl<Sidebar>("NavSidebar") is { } nav)
            nav.SelectedKey = _vm.NavKey;
    }

    private void OnLocalFoldersChanged(object? sender, EventArgs e)
    {
        if (_localRebuildQueued)
            return;

        _localRebuildQueued = true;
        Dispatcher.UIThread.Post(
            () =>
            {
                _localRebuildQueued = false;
                RebuildLocalItems();
            },
            DispatcherPriority.Background);
    }

    /// <summary>
    /// 让侧栏「本地」分组里的行与 <see cref="MainViewModel.LocalFolders"/> 对齐。
    ///
    /// 这一组里没有写死的行，全是目录：一条目录一行，点了就只看那个目录。
    /// 没有目录时整组隐藏（一个点不动的空标题比没有更糟）。
    /// </summary>
    /// <remarks>
    /// 按目录 id 增量对齐而不是整段清空重建：目录行对象被换掉后，选中的那一行就没了，
    /// 而 <c>SelectedKey</c> 的值没变，绑定不会重新推一次，高亮会一直丢着不回来。
    /// 键用 <c>lf:&lt;id&gt;</c> 而不是路径，目录改名 / 挪位置之后键还在。
    /// </remarks>
    private void RebuildLocalItems()
    {
        if (_vm is null || this.FindControl<Sidebar>("NavSidebar") is not { } nav)
            return;

        if (FindLocalSection(nav) is not { } section)
            return;

        section.IsVisible = _vm.HasLocalFolders;
        if (!section.IsVisible)
        {
            section.Items.Clear();
            return;
        }

        var byKey = new Dictionary<string, LocalFolder>(_vm.LocalFolders.Count, StringComparer.Ordinal);
        foreach (var folder in _vm.LocalFolders)
            byKey[$"lf:{folder.Id}"] = folder;

        // 先摘掉已经被删掉的目录行。
        for (var i = section.Items.Count - 1; i >= 0; i--)
        {
            if (section.Items[i] is SidebarItem { Key: { } key } &&
                key.StartsWith("lf:", StringComparison.Ordinal) &&
                !byKey.ContainsKey(key))
            {
                section.Items.RemoveAt(i);
            }
        }

        // 再补齐新增的，并让已经在的挂上可能改过的名字。
        var shown = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in section.Items.OfType<SidebarItem>())
        {
            if (row.Key is not { } key || !byKey.TryGetValue(key, out var folder))
                continue;

            row.Header = folder.Name;
            shown.Add(key);
        }

        // 按配置里的顺序补：新加的目录排在最后，和设置页里的顺序一致。
        foreach (var folder in _vm.LocalFolders)
        {
            var key = $"lf:{folder.Id}";
            if (!shown.Add(key))
                continue;

            section.Items.Add(new SidebarItem
            {
                Header = folder.Name,
                Key = key,
                Icon = IzumiIcon.MusicFolder
            });
        }

        nav.SelectedKey = _vm.NavKey;
    }

    /// <summary>
    /// 「本地」那一组。<see cref="SidebarSection"/> 不是控件、拿不到 Name，
    /// 只能按 XAML 里写的标题认。
    /// </summary>
    private static SidebarSection? FindLocalSection(Sidebar nav) =>
        nav.Sections.FirstOrDefault(section => section.Header == "本地");

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.IsLoginOpen):
                if (_vm!.IsLoginOpen)
                    ShowLoginDialog();
                else
                    CloseLoginDialog();
                break;

            case nameof(MainViewModel.IsAddPlaylistOpen):
                if (_vm!.IsAddPlaylistOpen)
                    ShowCreatePlaylistDialog();
                else
                    CloseDialog(_createDialog);
                break;

            case nameof(MainViewModel.IsRenameOpen):
                if (_vm!.IsRenameOpen)
                    ShowRenameDialog();
                else
                    CloseDialog(_renameDialog);
                break;

            case nameof(MainViewModel.IsDesktopLyricsOpen):
                if (_vm!.IsDesktopLyricsOpen)
                    ShowDesktopLyrics();
                else
                    CloseDesktopLyrics();
                QueueTrayMenuUpdate();
                break;

            case nameof(MainViewModel.IsLyricsOpen):
                if (_vm!.IsLyricsOpen)
                    ShowLyricsOverlay();
                else
                    HideLyricsOverlay();
                break;

            // 抽屉一打开就滚到正在播的那一首: 队列长起来之后, 用户第一眼该看到的是「现在这首」。
            case nameof(MainViewModel.IsQueueOpen):
                if (_vm!.IsQueueOpen)
                    ScrollQueueToCurrent();
                break;

            // 托盘菜单上的文字跟着播放状态走，这两项一有变化就重搭一次。
            // 音量不在这里：托盘菜单没有音量项（上一轮整块删掉了），跟着重搭纯属白做，
            // 拖一次 Slider 会连着触发几十次。
            case nameof(MainViewModel.IsPlaying):
            case nameof(MainViewModel.NowPlayingTitle):
                QueueTrayMenuUpdate();
                break;

            case nameof(MainViewModel.DesktopLyricsPosition):
            {
                var pos = _vm?.DesktopLyricsPosition;
                if (pos is DesktopLyricsPosition p)
                    UpdateDesktopLyricsPosition(p);
                break;
            }
        }
    }

    // ---------------------------------------------------------------- 播放列表抽屉

    /// <summary>队列里每一行占的高度: 行高 42 + 上下各 1px 间距。滚动定位按它算偏移。</summary>
    private const double QueueRowStride = 44;

    /// <summary>
    /// 抽屉打开时滚到正在播放的那一首。
    ///
    /// 抽屉是滑入的, 内容要等动画那一帧才有真实高度(在那之前 Extent 还是 0),
    /// 所以等一小会儿再算; 中途被关掉就直接放弃, 不做无用的滚动。
    /// </summary>
    private async void ScrollQueueToCurrent()
    {
        await Task.Delay(340);

        if (_vm is not { IsQueueOpen: true } vm || QueueScroller is not { } scroller)
            return;

        var index = vm.CurrentTrack is { } current ? vm.QueueItems.IndexOf(current) : -1;
        if (index < 0)
            return;

        // 让当前这首停在视口偏上的位置, 前后各有几首能看见。
        var target = Math.Max(0, index * QueueRowStride - 60);
        var max = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
        scroller.Offset = new Vector(scroller.Offset.X, Math.Min(target, max));
    }

    /// <summary>抽屉里右键一行: 立即播放 / 从播放列表移除。</summary>
    private void OnQueueRowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (_vm is not { } vm || sender is not Control { DataContext: TrackRow row } source)
            return;

        var menu = RowMenu.Create();
        menu.Items.Add(RowMenu.Item("立即播放", () => vm.PlayQueueRowCommand.ExecuteAsync(row)));
        menu.Items.Add(new Separator());
        menu.Items.Add(RowMenu.Item("从播放列表移除", () => vm.RemoveFromQueueCommand.Execute(row)));
        menu.Open(source);
        e.Handled = true;
    }

    private void ShowDesktopLyrics()
    {
        if (_vm is not { } vm)
            return;

        if (_desktopLyrics is null)
        {
            var window = new DesktopLyricsWindow { DataContext = vm };

            // 用户点窗口上的关闭（右键菜单）时，把 ViewModel 的状态收回去。
            window.Closed += (_, _) =>
            {
                if (!ReferenceEquals(_desktopLyrics, window))
                    return;

                _desktopLyrics = null;
                if (vm.IsDesktopLyricsOpen)
                    vm.IsDesktopLyricsOpen = false;
            };

            _desktopLyrics = window;
        }

        if (!_desktopLyrics.IsVisible)
        {
            // 不给 owner：有 owner 时最小化主窗口，桌面歌词会跟着一起被藏起来。
            // 关闭主窗口时另有 Closing 兜底，不会留下没人管的浮窗。
            // Show 之后读回上次关窗时的位置（没有记忆才底部居中），
            // 别再无条件 PlaceBottomCenter，否则用户拖过的位置会被盖掉。
            _desktopLyrics.Show();
            _desktopLyrics.RestorePosition();
        }
    }

    /// <summary>
    /// 关窗时先把字段摘掉再 Close：<c>Closed</c> 里会判断引用，
    /// 不摘掉的话它会把状态再写一遍，和这次主动关闭互相打回来。
    /// </summary>
    private void CloseDesktopLyrics()
    {
        var window = _desktopLyrics;
        _desktopLyrics = null;
        window?.Close();
    }

    public void UpdateDesktopLyricsPosition(DesktopLyricsPosition position)
    {
        _desktopLyrics?.LyricsPosition = position;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        if (_pendingLogin)
        {
            _pendingLogin = false;
            ShowLoginDialog();
        }

        if (_pendingCreate)
        {
            _pendingCreate = false;
            ShowCreatePlaylistDialog();
        }

        if (_pendingRename)
        {
            _pendingRename = false;
            ShowRenameDialog();
        }
    }

    private void ShowLoginDialog()
    {
        if (_loginDialog is not null || _vm is not { } vm)
            return;

        // 窗口还没挂到 TopLevel 上时 OverlayLayer 还不存在，开弹窗会抛；等 Opened 再补。
        if (!IsLoaded)
        {
            _pendingLogin = true;
            return;
        }

        // 统一用 ActionDialog：遮罩、开合动画、Esc 取消、焦点圈都由库里那套负责，
        // 不再自己派生 ContentDialog。
        var dialog = new ActionDialog
        {
            Content = new LoginDialogView { DataContext = vm },
            ContentWidth = 428,

            // 二维码占 216，加上说明与两行小字，内容按可用高度量会差半行，
            // 所以这里给一个明确的高度，让最后那行凭证说明不至于被圆角切掉。
            // 比原来的 ContentDialog 多 94：ActionDialog 上下各留 12 的边距，
            // 底部还多一行按钮区，这些都要从内容高度里扣。
            ContentHeight = 560,
            CancelButtonText = "关闭",
            CloseButtonIsVisible = true,
        };

        _loginDialog = dialog;
        dialog.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_loginDialog, dialog))
                return;

            _loginDialog = null;

            // 用户自己关的（右上角 / Esc）：把 ViewModel 的状态收回去，顺带停掉二维码轮询。
            if (vm.IsLoginOpen)
                vm.CloseLoginCommand.Execute(null);
        };

        _ = dialog.ShowAsync(this);
    }

    private void CloseLoginDialog() => CloseDialog(_loginDialog);

    private void ShowCreatePlaylistDialog()
    {
        if (_createDialog is not null || _vm is not { } vm)
            return;

        if (!IsLoaded)
        {
            _pendingCreate = true;
            return;
        }

        var dialog = new ActionDialog
        {
            Title = "新建歌单",
            ContentWidth = 380,
            PrimaryButtonText = "创建",
            CancelButtonText = "取消",
            DefaultButton = ActionDialogButton.Primary,
            Content = new CreatePlaylistDialogView { DataContext = vm },
        };

        _createDialog = dialog;

        // 创建是异步的：用 deferral 把对话框挂住，失败了就不关，错误文案留在框里。
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                await vm.CreatePlaylistCommand.ExecuteAsync(null);
                args.Cancel = vm.HasPlaylistError;
            }
            finally
            {
                deferral.Complete();
            }
        };

        dialog.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_createDialog, dialog))
                return;

            _createDialog = null;
            if (vm.IsAddPlaylistOpen)
                vm.IsAddPlaylistOpen = false;
        };

        _ = dialog.ShowAsync(this);
    }

    private void ShowRenameDialog()
    {
        if (_renameDialog is not null || _vm is not { } vm)
            return;

        if (!IsLoaded)
        {
            _pendingRename = true;
            return;
        }

        var dialog = new ActionDialog
        {
            Title = vm.RenameTitle,
            ContentWidth = 400,
            PrimaryButtonText = "保存",
            CancelButtonText = "取消",
            DefaultButton = ActionDialogButton.Primary,
            Content = new RenamePlaylistDialogView { DataContext = vm },
        };

        _renameDialog = dialog;

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                await vm.RenameCommand.ExecuteAsync(null);
                args.Cancel = vm.HasRenameError;
            }
            finally
            {
                deferral.Complete();
            }
        };

        dialog.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_renameDialog, dialog))
                return;

            _renameDialog = null;
            if (vm.IsRenameOpen)
                vm.IsRenameOpen = false;
        };

        _ = dialog.ShowAsync(this);
    }

    /// <summary>
    /// 关弹窗。全应用只有 ActionDialog 一种对话框（它自带公开的 Hide），
    /// IsVisible 判一下是为了幂等——ViewModel 和对话框自己都可能触发关闭。
    /// </summary>
    private static void CloseDialog(ActionDialog? dialog)
    {
        if (dialog is { IsVisible: true })
            dialog.Hide(ActionDialogResult.None);
    }

    private void OnLoginClick(object? sender, RoutedEventArgs e)
        => _vm?.OpenLoginCommand.Execute(null);

    private async void OnLogoutClick(object? sender, RoutedEventArgs e)
    {
        var dialog = new ActionDialog(){ Title = "你确认要退出登录吗?", PrimaryButtonText = "确定", CancelButtonText = "取消", DefaultButton = ActionDialogButton.Primary };

        if (await dialog.ShowAsync(TopLevel.GetTopLevel(this)) == ActionDialogResult.Primary)
        {
            _vm?.LogoutCommand.Execute(null);
        }
    }
    

    private void OnSidebarExpandedChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Sidebar.IsExpandedProperty)
        {
            UpdateTitleBarMargin();
        }
    }

    private void UpdateTitleBarMargin()
    {
        var width = NavSidebar.IsExpanded ? NavSidebar.SideBarExpandedWidth : NavSidebar.SideBarCollapsedWidth;
        var margin = TitleBarTemplateSettings.Margin;
        TitleBarTemplateSettings.Margin = new Thickness(width, margin.Top, margin.Right, margin.Bottom);
    }

    // ---------------------------------------------------------------- 系统托盘

    /// <summary>
    /// 建托盘图标。启动就建，和「关闭时收进托盘」这个设置无关——
    /// 用户随时可以从菜单点「显示主界面」把窗口叫回来。
    /// 图标文件就在 Assets 里，缺了也只是没有托盘，不该让程序起不来。
    /// </summary>
    private void CreateTrayIcon()
    {
        try
        {
            var icon = new WindowIcon(AssetLoader.Open(new Uri("avares://IzumiMusic/Assets/app.png")));
            _tray = new TrayIcon
            {
                Icon = icon,
                ToolTipText = "IzumiMusic",
                IsVisible = true,
            };

            // 左键点图标：窗口露着就收起来，收起来了就露出来。
            _tray.Clicked += OnTrayClicked;

            RebuildTrayMenu();

            if (Application.Current is { } app)
                TrayIcon.SetIcons(app, new TrayIcons { _tray });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"创建托盘图标失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 重搭托盘菜单。
    ///
    /// NativeMenu 的元素是 Win32 菜单项，不能绑定，只能每次按当前状态重新建一份；
    /// 「播放 / 暂停」的文案、桌面歌词的对勾都是这样来的。
    /// </summary>
    private void RebuildTrayMenu()
    {
        if (_tray is null || _vm is not { } vm)
            return;

        var menu = new NativeMenu();

        menu.Add(TrayItem("上一首", () => vm.PrevTrackCommand.Execute(null)));
        menu.Add(TrayItem(vm.IsPlaying ? "暂停" : "播放", () => vm.TogglePlayCommand.Execute(null)));
        menu.Add(TrayItem("下一首", () => vm.NextTrackCommand.Execute(null)));
        menu.Add(new NativeMenuItemSeparator());

        menu.Add(TrayItem("显示主界面", ShowMainWindow));

        // 文案直接说明「点了会发生什么」：已经开着就说「关闭桌面歌词」，
        // 比一个对勾更少歧义（对勾容易被看成「桌面歌词现在不可用」）。
        var lyrics = new NativeMenuItem
        {
            // Header = vm.IsDesktopLyricsOpen ? "关闭桌面歌词" : "显示桌面歌词",
            Header = "显示桌面歌词",
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = vm.IsDesktopLyricsOpen,
        };
        lyrics.Click += (_, _) => vm.ToggleDesktopLyricsCommand.Execute(null);
        menu.Add(lyrics);

        menu.Add(new NativeMenuItemSeparator());
        menu.Add(TrayItem("退出", ExitApplication));

        _tray.Menu = menu;
    }

    /// <summary>把托盘菜单的标题摊平成文本，给 <c>--traycheck</c> 打印用（原生菜单没法截图）。</summary>
    internal IReadOnlyList<string> DumpTrayHeaders()
    {
        var lines = new List<string>();

        void Walk(NativeMenu? menu, string indent)
        {
            if (menu is null)
                return;

            foreach (var item in menu.Items)
            {
                if (item is NativeMenuItemSeparator)
                {
                    lines.Add(indent + "——");
                    continue;
                }

                if (item is not NativeMenuItem entry)
                    continue;

                var check = entry.ToggleType == MenuItemToggleType.CheckBox
                    ? (entry.IsChecked ? "[x] " : "[ ] ")
                    : "";
                lines.Add($"{indent}{check}{entry.Header}");
                Walk(entry.Menu, indent + "    ");
            }
        }

        Walk(_tray?.Menu, "");
        return lines;
    }

    private static NativeMenuItem TrayItem(string header, Action action, bool enabled = true)
    {
        var item = new NativeMenuItem
        {
            Header = header,
            IsEnabled = enabled,
        };

        if (enabled)
            item.Click += (_, _) => action();

        return item;
    }

    /// <summary>
    /// 拖一下状态就重搭一次菜单，代价不大；但一次播放会连着改好几个属性，
    /// 所以合并到一帧里做，免得菜单被反复重建。
    /// </summary>
    private void QueueTrayMenuUpdate()
    {
        if (_trayMenuQueued || _tray is null)
            return;

        _trayMenuQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _trayMenuQueued = false;
            RebuildTrayMenu();
        }, DispatcherPriority.Background);
    }

    private void OnTrayClicked(object? sender, EventArgs e)
    {
        if (IsVisible && WindowState != WindowState.Minimized)
            Hide();
        else
            ShowMainWindow();
    }

    /// <summary>叫回主界面。隐藏过的窗口要先 Show 再用 Normal 拉回来，否则还是最小化状态。</summary>
    private void ShowMainWindow()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>
    /// 真的退出。先把托盘摘掉，再关窗口：
    /// 少了这一步，Closing 里会照着「收进托盘」把窗口又藏起来，程序永远退不掉。
    /// </summary>
    private void ExitApplication()
    {
        _exiting = true;
        Close();
    }

    private void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        _exiting = true;
        // 系统注销 / 程序级 Shutdown 不经过 Closing 的清理，这里也要停钩子。
        _vm?.Dispose();
        _mediaSession?.Dispose();
        _mediaSession = null;
        _desktopLyrics?.Close();
        _tray?.Dispose();
        _tray = null;
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);

        // 真退出：收掉托盘和桌面歌词，按正常流程关。
        if (!ShouldCancelClose())
        {
            if (_tray is not null)
            {
                _tray.Dispose();
                _tray = null;
            }

            if (Application.Current is { } app)
                TrayIcon.SetIcons(app, null);

            _desktopLyrics?.Close();

            // 媒体卡要在 VM 之前收：桥接层还订着 VM 的属性变化，顺序反了会读到已释放的会话。
            // 收进托盘那条分支不能走到这里——窗口藏起来时歌还在放，媒体卡也得留着。
            _mediaSession?.Dispose();
            _mediaSession = null;

            // 真退出必须收掉 VM：全局快捷键的钩子线程是前台常驻线程，
            // 只关窗口不停它的话，消息循环结束了进程仍在后台（点 ✕ 退不掉）。
            // Dispose 是幂等的，程序级 ShutdownRequested 和自检还会再调一次。
            _vm?.Dispose();
            return;
        }

        // 设置里选了「收进托盘」：拦下这次关闭，窗口藏起来但进程继续跑（歌也继续放）。
        e.Cancel = true;
        Hide();
    }

    /// <summary>
    /// 系统媒体卡上点「应用名 / 打开」时把窗口抬出来。
    ///
    /// 窗口可能正收在托盘里（Hide 过），所以先 Show 再 Activate；
    /// 最小化过还要还原一次，否则「显示」出来的是一格任务栏图标。
    /// </summary>
    /// <summary>
    /// 从外面要求「把窗口抬到前台」。两个来源共用：
    /// 系统媒体卡上的应用名（MPRIS 的 Raise），以及第二次启动被单实例挡下之后转发过来的请求。
    ///
    /// 收进托盘时窗口是 <c>Hide()</c> 掉的（不是最小化），所以不能只看 WindowState。
    /// </summary>
    public void ActivateFromExternalRequest()
    {
        if (!IsVisible)
            Show();

        // 只把最小化还原；最大化时点一下不该把窗口缩回去。
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        Activate();
    }

    /// <summary>
    /// 这一次关闭要不要拦下来（true = 收进托盘）。
    ///
    /// 抽成方法是为了让 <c>--closecheck</c> 能直接问这条判定：
    /// <see cref="WindowClosingEventArgs"/> 的构造函数是 internal，自检造不出来，
    /// 只能绕过事件参数；这也就是 OnClosing 里唯一的那处判断，别再各写一遍。
    /// </summary>
    internal bool ShouldCancelClose() => !_exiting && AppSettings.Current.CloseToTray;

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateDrawerBounds();
    }

    /// <summary>
    /// 把播放列表抽屉压进「标题栏下沿 → 播放条上沿」这一段。
    ///
    /// Overlay 模式下控件会跳出网格挂到 OverlayLayer，那块画布铺满整个客户区，
    /// 抽屉默认也就从窗口顶端一直拉到最底——既盖住自绘标题栏上的窗口按钮，
    /// 又把正在播放的进度条一起挡住。这里用 Margin 下移、用 Height 截短，
    /// 让它只在内容区那一块滑出。
    ///
    /// 歌词页不在这里：它是 ShellRoot 里的整窗覆盖层（要盖住播放条，只留窗口按钮），
    /// 走 OverlayLayer 反而会把按钮压住。
    /// </summary>
    private void UpdateDrawerBounds()
    {
        // var top = TitleBarTemplateSettings.Height;
        var bottom = PlayerBar.Bounds.Height > 0 ? PlayerBar.Bounds.Height : 84;

        // QueueDrawer.Margin = new Thickness(0, top, 0, 0);
        QueueDrawer.Height = Math.Max(0, ClientSize.Height - bottom);
    }
}
