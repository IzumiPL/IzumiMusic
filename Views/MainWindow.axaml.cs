using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using IzumiUI.Controls;
using IzumiUI.Icons;
using IzumiUI.Windowing;
using Lunote.Messaging;
using Lunote.Models;
using Lunote.Services;
using Lunote.Services.Runtime;
using Lunote.Views.Controls;
using Lunote.Views.Dialogs;

namespace Lunote.Views;

/// <summary>
/// 主窗口。继承 <see cref="IzumiWindow"/> 而不是裸 <see cref="Window"/>，
/// 这样标题栏、圆角、投影都由库统一绘制，三个平台的观感一致，
/// 也不会出现「内容区是 Fluent、标题栏还是系统老样式」的割裂。
///
/// 这里管的是「视图才有资格管」的事：侧栏、弹窗、覆盖层动画、托盘、桌面歌词窗口。
/// **窗口不持有任何 ViewModel**：它订阅消息，知道「要开登录框」「歌词要滑出来」，
/// 但不知道是谁发的；需要状态时读共享服务（<see cref="PlaybackSnapshot"/> /
/// <see cref="PlaylistCatalog"/> / <see cref="LocalCatalog"/>），需要别人做事就发消息。
/// </summary>
public partial class MainWindow : IzumiWindow
{
    private ActionDialog? _loginDialog;
    private ActionDialog? _createDialog;
    private ActionDialog? _renameDialog;

    /// <summary>桌面歌词窗口。状态在外壳上，真正的窗口在这里开关。</summary>
    private DesktopLyricsWindow? _desktopLyrics;

    /// <summary>
    /// 播放岛: 无边框置顶的小窗, 和主窗口共用同一份 DataContext.
    ///
    /// 由主窗口管生死: 主窗口一开它浮上来, 主窗口一关它跟着收.
    /// 以前归 App 管, 结果主窗口关掉之后它还在, "最后一个窗口关闭就退出"永远等不到.
    /// </summary>
    private PlayIslandWindow? _playIslandWindow;

    /// <summary>系统托盘图标。程序启动就建，和「关闭时收进托盘」这个设置无关。</summary>
    private TrayIcon? _tray;

    /// <summary>托盘菜单正在准备重建（一次状态变化可能连发好几条通知，合并成一帧）。</summary>
    private bool _trayMenuQueued;

    /// <summary>这次关闭是真的退出，不是「收进托盘」。Closing 里靠它区分。</summary>
    private bool _exiting;

    private bool _isLyricsAnimating;

    /// <summary>歌词层当前是不是打开着。Esc 要用它判断，等不到 ViewModel 的属性变化。</summary>
    private bool _lyricsOpen;

    /// <summary>整块歌词覆盖层的位移。XAML 里写 x:Name 不会生成字段，直接在这里建。</summary>
    private readonly TranslateTransform _lyricsShift = new();

    /// <summary>窗口还没 Loaded 时收到的「要开弹窗」请求，等 Opened 之后再补。</summary>
    private readonly Queue<DialogKind> _pendingDialogs = new();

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
        RegisterMessages();

        // 程序层面的退出请求（Cmd 的 Shutdown、系统注销）不该被「收进托盘」拦下：
        // 先把 _exiting 立起来，Closing 就会照正常流程走。
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.ShutdownRequested += OnShutdownRequested;

        InitializeLyricsOverlayTransitions();
        InitializeTitleBar();
        InitializeKeyBindings();

        SubscribeSharedState();
        Dispatcher.UIThread.Post(InitializePlayIslandWindow, DispatcherPriority.Background);
    }

    private void InitializePlayIslandWindow()
    {
        if (!AppSettings.Current.PlayIslandWindowIsShow)
            return;
        
        SetIslandVisible(true);
    }

    /// <summary>
    /// 播放岛: 第一次用到才建, 之后一直复用.
    ///
    /// 惰性是给截图开关留的口子: 那边要先把 Opened 处理器挂上再 Show,
    /// 只能在主窗口 Opened 之前就把实例拿到手. 正常启动只有 OnOpened 会碰它一次.
    /// </summary>
    internal PlayIslandWindow Island => _playIslandWindow ??= new PlayIslandWindow { DataContext = DataContext };

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == WindowStateProperty)
        {
            if (WindowState == WindowState.FullScreen || WindowState == WindowState.Maximized)
            {
                NavSidebar.CornerRadius = new CornerRadius(0);
                PlayerBar.CornerRadius = new CornerRadius(0);
                LyricsOverlay.CornerRadius = new CornerRadius(0);
                QueueDrawer.CornerRadius = new CornerRadius(0);
            }
            else
            {
                NavSidebar.CornerRadius = new CornerRadius(8, 0, 0, 0);
                PlayerBar.CornerRadius = new CornerRadius(0, 0, 8, 8);
                LyricsOverlay.CornerRadius = new CornerRadius(8);
                QueueDrawer.CornerRadius = new CornerRadius(0, 8, 0, 0);
            }
        }
    }

    // ---------------------------------------------------------------- 消息

    /// <summary>
    /// 窗口要处理的所有请求都在这里。
    ///
    /// 一律只看消息名字，不看发送者：登录框可能是用户点的，也可能是自检脚本改状态触发的，
    /// 对窗口来说完全是同一件事。
    /// </summary>
    private void RegisterMessages()
    {
        AppMessage.Handle<DialogRequestMessage>(this, message => OpenDialog(message.Kind, message.Title));
        AppMessage.Handle<DialogCloseRequestMessage>(this, message => CloseDialog(message.Kind));

        AppMessage.Handle<LyricsOverlayRequestMessage>(this, message =>
        {
            _lyricsOpen = message.Open;

            if (message.Open)
                ShowLyricsOverlay();
            else
                HideLyricsOverlay();
        });

        AppMessage.Handle<DesktopLyricsVisibilityMessage>(this, message =>
        {
            if (message.Open)
                ShowDesktopLyrics();
            else
                CloseDesktopLyrics();

            QueueTrayMenuUpdate();
        });

        AppMessage.Handle<DesktopLyricsPositionRequestMessage>(this, message =>
        {
            Console.WriteLine("triggered pos req");
            if (_desktopLyrics == null)
            {
                try
                {
                    _desktopLyrics?.LyricsPosition = message.Position;
                }
                catch
                {
                    //
                }
                return;
            }
            _desktopLyrics.LyricsPosition = message.Position;
        });
        AppMessage.Handle<ScrollQueueToCurrentMessage>(this, _ => ScrollQueueToCurrent());
        AppMessage.Handle<ActivateWindowMessage>(this, _ => ActivateFromExternalRequest());
    }

    /// <summary>
    /// 订阅共享状态。窗口读的是服务，不是某个 ViewModel：
    /// 侧栏要跟着歌单 / 目录变，托盘菜单要跟着播放态变。
    /// </summary>
    private void SubscribeSharedState()
    {
        PlaylistCatalog.Current.Items.CollectionChanged += (_, _) => QueuePlaylistRebuild();
        PlaylistCatalog.Current.SelectionChanged += (_, _) => SyncSidebarSelection();

        // 目录行跟着集合本身走（不只看 Add / Remove 这两个方法）：
        // 谁要是直接改 LocalCatalog.Items，侧栏也得跟着变。切到某个目录不影响有哪些行，所以不用 Changed。
        LocalCatalog.Current.Items.CollectionChanged += (_, _) => QueueLocalRebuild();
        PlaybackSnapshot.Current.Changed += (_, _) => QueueTrayMenuUpdate();
        PageCatalog.Current.CurrentPageChanged += (_, _) => SyncSidebarSelection();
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
        KeyBindings.Add(new KeyBinding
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
        BackButton.IsVisible = true;
        SearchTextBox.IsVisible = true;
        // TitleBarTemplateSettings.ContentIsVisible = true;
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

        if (e.Key != Key.Escape || !_lyricsOpen || _isLyricsAnimating)
            return;

        // 弹窗也吃 Esc：登录 / 新建歌单开着的时候让它先关，别把歌词页一起收掉。
        if (IsAnyDialogOpen)
            return;

        AppMessage.Send(new CloseLyricsRequestMessage());
        e.Handled = true;
    }

    private bool IsAnyDialogOpen =>
        _loginDialog is { IsVisible: true } ||
        _createDialog is { IsVisible: true } ||
        _renameDialog is { IsVisible: true };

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

        // 共享状态是在窗口构造时才订阅的，而 LocalCatalog.Load() / 首份歌单都在那之前就跑完了：
        // 那次事件窗口没听见，侧栏就一直是空的（歌单能显示只是因为后面还有一次账户刷新）。
        // 挂完树补一次整表对齐，之后才交给 Changed / CollectionChanged。
        RebuildPlaylistItems();
        RebuildLocalItems();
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

    /// <summary>
    /// 让覆盖层的可见性与当前状态对齐。
    ///
    /// 正常流程是消息驱动（<see cref="ShowLyricsOverlay"/> / <see cref="HideLyricsOverlay"/>），
    /// 这里是给「窗口出现时歌词已经是打开状态」兜底——截图自检会先改状态再截图，
    /// 不能指望那一下动画跑完。
    /// </summary>
    private void SyncLyricsOverlay()
    {
        _lyricsShift.Y = 0;
        LyricsOverlay.IsVisible = _lyricsOpen;

        // 标题栏内容（搜索框）是画在内容之上的，背景盖不住它。
        // 歌词页打开时直接收起标题栏内容，只留模板右上角那排窗口按钮。
        // TitleBarTemplateSettings.ContentIsVisible = !_lyricsOpen;
        var visible = !_lyricsOpen;
        BackButton.IsVisible = visible;
        SearchTextBox.IsVisible = visible;
    }

    /// <summary>
    /// 从底部滑上来。两块底色（封面 / 主题色）由 LyricsView 自己按 HasNowPlaying 切，
    /// 这里只管整块面板的位移。
    /// </summary>
    private async void ShowLyricsOverlay()
    {
        if (_isLyricsAnimating || LyricsOverlay.IsVisible)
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

            // TitleBarTemplateSettings.ContentIsVisible = false;
            BackButton.IsVisible = false;
            SearchTextBox.IsVisible = false;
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
        if (_isLyricsAnimating || !LyricsOverlay.IsVisible)
            return;

        _isLyricsAnimating = true;

        try
        {
            ShowMainContent();
            _lyricsShift.Y = Math.Max(LyricsOverlay.Bounds.Height, Bounds.Height);

            Classes.Remove("has_lyrics");
            await Task.Delay(380);

            if (_lyricsOpen)
                return;

            LyricsOverlay.IsVisible = false;
            _lyricsShift.Y = 0;
        }
        finally
        {
            _isLyricsAnimating = false;
        }
    }

    // ---------------------------------------------------------------- 侧栏

    /// <summary>
    /// 侧栏点击。
    ///
    /// 键的格式在外面定：固定页用 "home" / "daily" 这种短键，歌单用 "pl:&lt;dissId&gt;"。
    /// 这样侧栏不需要认识任何页面，窗口也不需要。
    /// </summary>
    private void OnSidebarItemInvoked(object? sender, SidebarItemInvokedEventArgs e)
    {
        if (e.Item.Key is not { Length: > 0 } key)
            return;

        if (key.StartsWith("pl:", StringComparison.Ordinal))
        {
            if (long.TryParse(key[3..], out var dissId))
            {
                var row = PlaylistCatalog.Current.Items.FirstOrDefault(p => p.Brief.DissId == dissId);
                if (row is not null)
                {
                    // 子项只在自己展开时才有行；收起状态下点了别处再选歌单，得先把树摊开，
                    // 否则新选中项在侧栏里没有对应的行可以高亮。
                    if (this.FindControl<SidebarItem>("PlaylistRoot") is { IsExpanded: false } root)
                        root.IsExpanded = true;

                    AppMessage.Send(new PlaylistSelectedMessage(row));
                }
            }

            return;
        }

        // 本地目录：一条目录一个键，点进去只看那一个目录的歌。
        // 选中项交给本地页自己处理（它会作废已扫的列表），随后导航才会真的重扫；
        // 之前这里直接改 LocalCatalog 再导航，页面已经“加载过”就整个跳过，右侧一直不变。
        if (key.StartsWith("lf:", StringComparison.Ordinal))
        {
            AppMessage.Send(new LocalFolderSelectedMessage(key[3..]));
            AppMessage.Navigate(MusicPage.Local);
            return;
        }

        // 「我的歌单」是父级，点击只负责折叠 / 展开，本身不是一个页面入口。
        // 但没登录时它下面一条子项都没有，点下去毫无反应，所以这里改成引导登录。
        if (key == "playlists")
        {
            if (!AccountState.Current.IsLoggedIn)
                AppMessage.Send(new LoginRequestMessage());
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
            AppMessage.Navigate(target);
    }

    /// <summary>
    /// 侧栏当前该高亮哪一项。窗口自己按共享状态算，不去读 ViewModel 的 NavKey。
    /// </summary>
    private static string? ComputeNavKey() => PageCatalog.Current.CurrentKind switch
    {
        MusicPage.Home => "home",
        MusicPage.Daily => "daily",
        MusicPage.Radio => "radio",
        MusicPage.Toplist => "toplist",
        MusicPage.Purchased => "purchased",
        MusicPage.Local => LocalCatalog.Current.ActiveFolderId is { Length: > 0 } folderId ? $"lf:{folderId}" : null,
        MusicPage.Settings => "settings",
        MusicPage.Playlists => PlaylistCatalog.Current.Selected is { } p ? $"pl:{p.Brief.DissId}" : null,
        _ => null,
    };

    private void SyncSidebarSelection()
    {
        if (this.FindControl<Sidebar>("NavSidebar") is { } nav)
            nav.SelectedKey = ComputeNavKey();
    }

    private void QueuePlaylistRebuild()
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
    /// </summary>
    private void RebuildPlaylistItems()
    {
        if (this.FindControl<SidebarItem>("PlaylistRoot") is not { } root)
            return;

        root.Items.Clear();

        foreach (var playlist in PlaylistCatalog.Current.Items)
        {
            root.Items.Add(new SidebarItem
            {
                Header = playlist.Name,
                Key = $"pl:{playlist.Brief.DissId}",
                Badge = playlist.SongCount > 0 ? playlist.SongCount.ToString() : null,
            });
        }

        // 重建之后原来选中的那一行是新对象，绑定不会重新推一次，
        // 所以显式按键再认领一次，切页回来时高亮才不会丢。
        SyncSidebarSelection();
    }

    private void QueueLocalRebuild()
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
    /// 让侧栏「本地」分组里的行与 <see cref="LocalCatalog"/> 对齐。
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
        if (this.FindControl<Sidebar>("NavSidebar") is not { } nav)
            return;

        if (FindLocalSection(nav) is not { } section)
            return;

        section.IsVisible = LocalCatalog.Current.HasFolders;
        if (!section.IsVisible)
        {
            section.Items.Clear();
            return;
        }

        var byKey = new Dictionary<string, LocalFolder>(LocalCatalog.Current.Items.Count, StringComparer.Ordinal);
        foreach (var folder in LocalCatalog.Current.Items)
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
        foreach (var folder in LocalCatalog.Current.Items)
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

        SyncSidebarSelection();
    }

    /// <summary>
    /// 「本地」那一组。<see cref="SidebarSection"/> 不是控件、拿不到 Name，
    /// 只能按 XAML 里写的标题认。
    /// </summary>
    private static SidebarSection? FindLocalSection(Sidebar nav) =>
        nav.Sections.FirstOrDefault(section => section.Header == "本地");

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

        if (QueueScroller is not { } scroller)
            return;

        var current = PlaybackSnapshot.Current.Track;
        if (current is null)
            return;

        var index = -1;
        for (var i = 0; i < QueueList.Items.Count; i++)
        {
            if (ReferenceEquals(QueueList.Items[i], current))
            {
                index = i;
                break;
            }
        }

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
        if (sender is not Control { DataContext: TrackRow row } source)
            return;

        var menu = RowMenu.Create();
        menu.Items.Add(RowMenu.Item("立即播放", () => AppMessage.Play(row)));
        menu.Items.Add(new Separator());
        menu.Items.Add(RowMenu.Item("从播放列表移除", () => AppMessage.Send(new RemoveFromQueueMessage(row))));
        menu.Open(source);
        e.Handled = true;
    }

    // ---------------------------------------------------------------- 桌面歌词

    private void ShowDesktopLyrics()
    {
        if (_desktopLyrics is null)
        {
            // DataContext 交给窗口继承：桌面歌词的 XAML 绑定的是同一份外壳状态。
            var window = new DesktopLyricsWindow { DataContext = DataContext, LyricsPosition = AppSettings.Current.DesktopLyricsPosition};

            // 用户点窗口上的关闭（右键菜单）时，让外壳把状态收回去。
            window.Closed += (_, _) =>
            {
                if (!ReferenceEquals(_desktopLyrics, window))
                    return;

                _desktopLyrics = null;
                AppMessage.Send(new DesktopLyricsClosedMessage());
            };

            _desktopLyrics = window;
        }

        if (!_desktopLyrics.IsVisible)
        {
            // 不给 owner：有 owner 时最小化主窗口，桌面歌词会跟着一起被藏起来。
            // 关闭主窗口时另有 Closing 兜底，不会留下没人管的浮窗。
            // Show 之后读回上次关窗时的位置（没有记忆才底部居中），
            // 别再无条件 PlaceBottomCenter，否则用户拖过的位置会被盖掉。
            // _desktopLyrics.LyricsPosition = AppSettings.Current.DesktopLyricsPosition;
            _desktopLyrics.Show();
            _desktopLyrics.UpdateDesktopLyricsPosition();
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

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        while (_pendingDialogs.Count > 0)
            OpenDialog(_pendingDialogs.Dequeue(), null);
    }

    // ---------------------------------------------------------------- 弹窗

    private void OpenDialog(DialogKind kind, string? title)
    {
        // 窗口还没挂到 TopLevel 上时 OverlayLayer 还不存在，开弹窗会抛；等 Opened 再补。
        if (!IsLoaded)
        {
            _pendingDialogs.Enqueue(kind);
            return;
        }

        switch (kind)
        {
            case DialogKind.Login:
                ShowLoginDialog();
                break;
            case DialogKind.CreatePlaylist:
                ShowCreatePlaylistDialog();
                break;
            case DialogKind.RenamePlaylist:
                ShowRenameDialog(title);
                break;
        }
    }

    private void CloseDialog(DialogKind kind)
    {
        switch (kind)
        {
            case DialogKind.Login:
                CloseDialog(_loginDialog);
                break;
            case DialogKind.CreatePlaylist:
                CloseDialog(_createDialog);
                break;
            case DialogKind.RenamePlaylist:
                CloseDialog(_renameDialog);
                break;
        }
    }

    private void ShowLoginDialog()
    {
        if (_loginDialog is not null)
            return;

        // 统一用 ActionDialog：遮罩、开合动画、Esc 取消、焦点圈都由库里那套负责，
        // 不再自己派生 ContentDialog。
        var dialog = new ActionDialog
        {
            Content = new LoginDialogView { DataContext = DataContext },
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

            // 用户自己关的（右上角 / Esc）：让外壳把状态收回去，顺带停掉二维码轮询。
            AppMessage.Send(new DialogClosedMessage(DialogKind.Login));
        };

        _ = dialog.ShowAsync(this);
    }

    private void ShowCreatePlaylistDialog()
    {
        if (_createDialog is not null)
            return;

        var dialog = new ActionDialog
        {
            Title = "新建歌单",
            ContentWidth = 380,
            PrimaryButtonText = "创建",
            CancelButtonText = "取消",
            DefaultButton = ActionDialogButton.Primary,
            Content = new CreatePlaylistDialogView { DataContext = DataContext },
        };

        _createDialog = dialog;

        // 创建是异步的：用 deferral 把对话框挂住，失败了就不关，错误文案留在框里。
        // 具体怎么建、错在哪由外壳回填，窗口只决定「关不关」。
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                var submit = new SubmitCreatePlaylistMessage();
                AppMessage.Send(submit);
                await submit.Completion;
                args.Cancel = submit.Error.Length > 0;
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
            AppMessage.Send(new DialogClosedMessage(DialogKind.CreatePlaylist));
        };

        _ = dialog.ShowAsync(this);
    }

    private void ShowRenameDialog(string? title)
    {
        if (_renameDialog is not null)
            return;

        var dialog = new ActionDialog
        {
            Title = title ?? "重命名歌单",
            ContentWidth = 400,
            PrimaryButtonText = "保存",
            CancelButtonText = "取消",
            DefaultButton = ActionDialogButton.Primary,
            Content = new RenamePlaylistDialogView { DataContext = DataContext },
        };

        _renameDialog = dialog;

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                var submit = new SubmitRenamePlaylistMessage();
                AppMessage.Send(submit);
                await submit.Completion;
                args.Cancel = submit.Error.Length > 0;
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
            AppMessage.Send(new DialogClosedMessage(DialogKind.RenamePlaylist));
        };

        _ = dialog.ShowAsync(this);
    }

    /// <summary>
    /// 关弹窗。全应用只有 ActionDialog 一种对话框（它自带公开的 Hide），
    /// IsVisible 判一下是为了幂等——外壳和对话框自己都可能触发关闭。
    /// </summary>
    private static void CloseDialog(ActionDialog? dialog)
    {
        if (dialog is { IsVisible: true })
            dialog.Hide(ActionDialogResult.None);
    }

    // ---------------------------------------------------------------- 标题栏

    private void OnLoginClick(object? sender, RoutedEventArgs e)
        => AppMessage.Send(new LoginRequestMessage());

    private async void OnLogoutClick(object? sender, RoutedEventArgs e)
    {
        var dialog = new ActionDialog { Title = "你确认要退出登录吗?", PrimaryButtonText = "确定", CancelButtonText = "取消", DefaultButton = ActionDialogButton.Primary };

        if (await dialog.ShowAsync(TopLevel.GetTopLevel(this)) == ActionDialogResult.Primary)
            AppMessage.Send(new LogoutRequestMessage());
    }

    private void OnSidebarExpandedChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Sidebar.IsExpandedProperty)
            UpdateTitleBarMargin();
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
            var icon = new WindowIcon(AssetLoader.Open(new Uri("avares://Lunote/Assets/app.png")));
            _tray = new TrayIcon
            {
                Icon = icon,
                ToolTipText = "Lunote",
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
    /// 状态一律读共享服务，不读 ViewModel。
    /// </summary>
    private void RebuildTrayMenu()
    {
        if (_tray is null)
            return;

        var playing = PlaybackSnapshot.Current.IsPlaying;
        var desktopLyrics = AppSettings.Current.DesktopLyricsIsVisible;

        var menu = new NativeMenu();

        menu.Add(TrayItem("上一首", () => AppMessage.Command(PlaybackCommandKind.Previous)));
        menu.Add(TrayItem(playing ? "暂停" : "播放", () => AppMessage.Command(PlaybackCommandKind.Toggle)));
        menu.Add(TrayItem("下一首", () => AppMessage.Command(PlaybackCommandKind.Next)));
        menu.Add(new NativeMenuItemSeparator());

        menu.Add(TrayItem("显示主界面", ShowMainWindow));

        // 文案直接说明「点了会发生什么」：已经开着就说「关闭桌面歌词」，
        // 比一个对勾更少歧义（对勾容易被看成「桌面歌词现在不可用」）。
        var lyrics = new NativeMenuItem
        {
            Header = "显示桌面歌词",
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = desktopLyrics,
        };
        lyrics.Click += (_, _) => AppMessage.Send(new ToggleDesktopLyricsMessage());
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

    /// <summary>
    /// 岛跟着主窗口露出 / 收起. 只在已有实例上动手, 不主动建:
    /// 还没露过面的时候由 <see cref="OnOpened"/> 建.
    /// </summary>
    private void SetIslandVisible(bool visible)
    {
        if (_playIslandWindow is null)
        {
            Island.Show();
            return;
        }

        if (visible)
        {
            if (!_playIslandWindow.IsVisible)
                _playIslandWindow.Show();
        }
        else if (_playIslandWindow.IsVisible)
        {
            _playIslandWindow.Hide();
        }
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

        // 系统注销 / 程序级 Shutdown 不经过 Closing 的清理，这里也要收一遍。
        AppMessage.Send(new ShutdownMessage());
        _desktopLyrics?.Close();
        CloseIsland();
        _tray?.Dispose();
        _tray = null;
    }

    /// <summary>
    /// 关掉播放岛.
    ///
    /// 它是独立窗口, 不跟着主窗口一起关的话, "最后一个窗口关闭就退出"永远等不到,
    /// 用户点了 ✕ 进程还赖在后台(还在放歌, 听起来像没退干净).
    /// </summary>
    private void CloseIsland()
    {
        var island = _playIslandWindow;
        _playIslandWindow = null;
        island?.Close();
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
            CloseIsland();

            // 真退出必须收掉外壳：全局快捷键的钩子线程是前台常驻线程，
            // 只关窗口不停它的话，消息循环结束了进程仍在后台（点 ✕ 退不掉）。
            // 收进托盘那条分支不能走到这里——窗口藏起来时歌还在放。
            AppMessage.Send(new ShutdownMessage());
            return;
        }

        // 设置里选了「收进托盘」: 拦下这次关闭, 窗口藏起来但进程继续跑(歌也继续放).
        // 岛跟着一起藏(IsVisible 那条通路), 托盘叫回来时再一起回来.
        e.Cancel = true;
        Hide();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);

        // Closing 之外还有程序级 Shutdown 这类不走普通关闭流程的路径, 这里再兜一次.
        CloseIsland();
    }
    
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
        var bottom = PlayerBar.Bounds.Height > 0 ? PlayerBar.Bounds.Height : 84;
        QueueDrawer.Height = Math.Max(0, ClientSize.Height - bottom);
    }

    private void OnShowPlayIslandClicked(object? sender, RoutedEventArgs e)
    {
        SetIslandVisible(true);
        AppSettings.Current.PlayIslandWindowIsShow = true;
        AppSettings.Current.Save();
        this.Hide();
    }
}
