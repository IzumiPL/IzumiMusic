using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IzumiMusic.Messaging;
using IzumiMusic.Models;
using IzumiMusic.Services;
using IzumiMusic.Services.QQMusic;
using IzumiMusic.Services.MediaSession;
using IzumiMusic.Services.Runtime;
using IzumiMusic.ViewModels.Pages;

namespace IzumiMusic.ViewModels;

/// <summary>
/// 界面外壳：导航、当前页面、播放、账号。
///
/// 页面本身的状态在 <see cref="ViewModels.Pages"/> 下的各个 PageViewModel 里，
/// 这里只做三件事：
/// <list type="bullet">
/// <item>决定现在显示哪个页面（<see cref="CurrentPage"/> 交给 StackContent 做转场）；</item>
/// <item>播放与队列——它要跨页面，所以只能在外壳；</item>
/// <item>账号与「我喜欢」的全局索引——每个页面的心形都要跟着一起变。</item>
/// </list>
///
/// **与页面的关系是单向的：** 外壳通过 <see cref="PageCatalog"/> 按 Kind 找页面，
/// 页面则完全不知道外壳的存在——它们只收发消息、读 <c>Services.Runtime</c> 里的共享状态。
/// 外壳也不会去调页面的业务方法，连「加载」都是发 <c>PageActivatedMessage</c> 让页面自己领。
/// </summary>
public partial class MainViewModel : ViewModelBase, IDisposable
{
    private readonly DispatcherTimer _ticker;

    /// <summary>系统媒体卡（Linux 的 MPRIS）。真退出时释放总线名，否则下次启动会撞名字。</summary>
    private NowPlayingBridge? _mediaSession;

    [ObservableProperty]
    public partial bool ContentIsBack { get; set; }

    public MainViewModel()
    {
        _ticker = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _ticker.Tick += (_, _) => Tick();
        _ticker.Start();

        // 页面在这里组装（组合根），之后彼此只通过消息与共享状态来往。
        PageCatalog.Current.Register(new HomePageViewModel());
        PageCatalog.Current.Register(new DailyPageViewModel());
        PageCatalog.Current.Register(new RadioPageViewModel());
        PageCatalog.Current.Register(new ToplistPageViewModel());
        PageCatalog.Current.Register(new PurchasedPageViewModel());
        PageCatalog.Current.Register(new PlaylistsPageViewModel());
        PageCatalog.Current.Register(new LocalPageViewModel());
        PageCatalog.Current.Register(new SettingsPageViewModel());
        PageCatalog.Current.Register(new SearchPageViewModel());

        LocalCatalog.Current.Load();
        LocalCatalog.Current.Changed += (_, _) => OnPropertyChanged(nameof(NavKey));

        PlaylistCatalog.Current.Items.CollectionChanged += (_, _) => OnPropertyChanged(nameof(CanAddPlaylist));
        PlaylistCatalog.Current.SelectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(NavKey));
            OnPropertyChanged(nameof(SelectedPlaylist));
            OnPropertyChanged(nameof(HasSelectedPlaylist));
        };

        // 正在播的那首的「喜欢」状态来自共享索引，索引可能被三个入口改掉
        // （心形按钮、曲目行右键、播放条 More 的「添加到」）。订阅一次，播放条的心跟着重画。
        LikedCatalog.Current.Changed += OnLikedCatalogChanged;

        // 切页的唯一出口：PageCatalog 换完对象之后通知这里，NavKey / 高亮跟着重算。
        PageCatalog.Current.CurrentPageChanged += (_, _) =>
        {
            CurrentPage = PageCatalog.Current.CurrentPage!;
            OnPropertyChanged(nameof(NavKey));
            OnPropertyChanged(nameof(Status));
            OnPropertyChanged(nameof(IsBusy));
        };

        RegisterMessages();

        CurrentPage = PageCatalog.Current.CurrentPage!;
        // 配置和 VM 现在都是 0–100 整数，只需夹一次范围，防止手改配置文件写出界的值。
        Volume = Math.Clamp(AppSettings.Current.Volume, 0, 100);

        // 标题栏那个全屏按钮的显隐存在配置里，窗口绑的就是这个属性；
        // 启动时不从配置读回来，界面上按钮会消失，而设置页的开关还显示着「开」。
        FullScreenButtonIsVisible = AppSettings.Current.FullScreenButtonIsVisible;

        // 上次退出的现场：队列 + 播到哪儿。只摆样子，出声要等用户按播放。
        RestorePlaybackMemory();

        // 上次登录过就直接复用本地凭证，启动时顺手确认一下会员状态。
        QQMusicClient.RestoreAccount();
        ApplyAccount();

        if (IsLoggedIn)
        {
            _ = RefreshAccountAsync();
            _ = PageOf<PlaylistsPageViewModel>().PrefetchAsync();
            _ = EnsureLikedIndexAsync();
        }

        _ = PageCatalog.Current.ActivateAsync(MusicPage.Home, force: false);

        RegisterGlobalShortcutKey();

        // 系统媒体卡挂在 ViewModel 上：它要的是播放真相，而真相只在这里。
        // 窗口只管「抬到前台」这件事——它订阅 ActivateWindowMessage，不参与媒体卡。
        _mediaSession = NowPlayingBridge.Attach(this, () => AppMessage.Send(new ActivateWindowMessage()));

        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            await Task.Delay(1000);
            IsDesktopLyricsOpen = AppSettings.Current.DesktopLyricsIsVisible;
        }, DispatcherPriority.Background);
    }

    // Title Bar
    [ObservableProperty]
    public partial bool FullScreenButtonIsVisible { get; set; }

    // ---------------------------------------------------------------- 页面

    /// <summary>
    /// 按类型取页面实例。
    ///
    /// 只给命令行自检与截图脚本用：业务代码一律走消息。
    /// 之所以留这个口子，是因为自检要读页面内部状态（加载到几首、选中了哪个），
    /// 而这些不属于「运行时协作」，不该为它再编一套消息协议。
    /// </summary>
    public T PageOf<T>() where T : PageViewModel => PageCatalog.Current.All.OfType<T>().Single();

    public IEnumerable<PageViewModel> AllPages => PageCatalog.Current.All;

    // 下面这几个是**内部自检入口**，不是生产路径：界面绑定与业务协作都不用它。
    // 命令行脚本要读页面内部状态（加载到几首、选中了哪个榜），又不想为此再编一套消息协议，
    // 所以留一份 internal 的强类型转发，出了这个程序集就看不到。
    internal HomePageViewModel Home => PageOf<HomePageViewModel>();
    internal DailyPageViewModel DailyPage => PageOf<DailyPageViewModel>();
    internal RadioPageViewModel RadioPage => PageOf<RadioPageViewModel>();
    internal ToplistPageViewModel ToplistPage => PageOf<ToplistPageViewModel>();
    internal PurchasedPageViewModel PurchasedPage => PageOf<PurchasedPageViewModel>();
    internal PlaylistsPageViewModel PlaylistsPage => PageOf<PlaylistsPageViewModel>();
    internal LocalPageViewModel LocalPage => PageOf<LocalPageViewModel>();
    internal SettingsPageViewModel SettingsPage => PageOf<SettingsPageViewModel>();
    internal SearchPageViewModel SearchPage => PageOf<SearchPageViewModel>();

    /// <summary>当前页面。绑定给 <c>StackContent.Content</c>，换对象就是一次转场。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedPlaylist))]
    [NotifyPropertyChangedFor(nameof(IsSettingsPage))]
    [NotifyPropertyChangedFor(nameof(IsPlaylistsPage))]
    [NotifyPropertyChangedFor(nameof(HasSelectedPlaylist))]
    [NotifyPropertyChangedFor(nameof(NavKey))]
    public partial PageViewModel CurrentPage { get; set; }

    /// <summary>
    /// 换页时把原来那一页记进返回栈。
    ///
    /// 记在这里而不是切换方法里，是因为搜索是直接给 <see cref="CurrentPage"/> 赋值的，
    /// 别的入口以后也可能这么干——只有「当前页真的换了」这一个点，是绕不过去的。
    /// </summary>
    partial void OnCurrentPageChanged(PageViewModel oldValue, PageViewModel newValue)
    {
        // 回退本身也会改 CurrentPage，那一次不能再记一笔，否则连点两次原地打转。
        if (_restoringHistory || oldValue is null || ReferenceEquals(oldValue, newValue))
            return;

        _history.Add(oldValue);
        if (_history.Count > HistoryLimit)
            _history.RemoveAt(0);

        OnPropertyChanged(nameof(CanGoBack));
    }

    /// <summary>侧栏「设置」那一项的高亮。</summary>
    public bool IsSettingsPage => PageCatalog.Current.CurrentKind == MusicPage.Settings;

    public MusicPage Page
    {
        get => PageCatalog.Current.CurrentKind;
        set => ShowPage(value);
    }

    // ---------------------------------------------------------------- 自检 / 截图用的直给入口
    //
    // 这些名字是老接口：命令行那几个自检脚本按「当前页面」读列表和状态。
    // 现在数据在页面上，这里只是把它们顺手转过去。

    public ObservableCollection<TrackRow> Tracks => CurrentPage.Tracks;

    public bool IsPlaylistsPage => PageCatalog.Current.CurrentKind == MusicPage.Playlists;

    public bool HasSelectedPlaylist => PlaylistCatalog.Current.HasSelected;

    public IRelayCommand RefreshPageCommand => RefreshCommand;

    /// <summary>给自检脚本用的直给入口：只切页，不拉数据。</summary>
    public MusicPage PageOverride
    {
        set => ShowPage(value);
    }

    /// <summary>
    /// 侧栏当前高亮的键。
    ///
    /// 侧栏控件认的是字符串键，不认识 ViewModel；这里把「现在在哪一页 / 选了哪个歌单」
    /// 翻成一个键给它，反过来点击侧栏由窗口发 <see cref="NavigationRequestMessage"/>。
    /// 搜索页不属于任何侧栏项，返回 null，整条导航都不高亮。
    /// </summary>
    public string? NavKey => PageCatalog.Current.CurrentKind switch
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

    /// <summary>侧栏是否展开（收起来就是只留图标的窄条）。窗口的侧栏绑的是它。</summary>
    [ObservableProperty]
    public partial bool IsSidebarExpanded { get; set; } = true;

    /// <summary>我的歌单：侧栏展开后的子项、首页卡片和歌单页共用这一份（共享状态里的那份）。</summary>
    public ObservableCollection<PlaylistRow> Playlists => PlaylistCatalog.Current.Items;

    public PlaylistRow? SelectedPlaylist => PlaylistCatalog.Current.Selected;

    /// <summary>加号只在登录后出现——匿名建歌单没有意义。</summary>
    public bool CanAddPlaylist => IsLoggedIn;

    // ---------------------------------------------------------------- 导航

    /// <summary>只切页、不加载。自检脚本用它把界面摆到某一页再断言。</summary>
    public void ShowPage(MusicPage page)
    {
        PageCatalog.Current.SetCurrent(page);
        CurrentPage = PageCatalog.Current.CurrentPage!;
    }

    /// <summary>
    /// 切到某一页并让它自己拉数据。已经拉过的页面不会再打接口（除非 force），
    /// 所以来回切页很快；当前正在播的那一行由各页面自己按播放快照重新标出来。
    /// </summary>
    public async Task SwitchToAsync(PageViewModel page, bool force = false)
    {
        ContentIsBack = false;
        await PageCatalog.Current.ActivateAsync(page, force);
    }

    public Task SwitchToAsync(MusicPage page, bool force = false)
    {
        ContentIsBack = false;
        return PageCatalog.Current.ActivateAsync(page, force);
    }

    // ---------------------------------------------------------------- 返回

    /// <summary>
    /// 返回栈：标题栏那个左箭头从这里取上一页。
    ///
    /// 只存页面对象——页面都是单例，切回来时它自己的列表、选中项、滚动位置都还在原处，
    /// 不用另外快照一份状态。代价是「同一页换个歌单」这种页内切换不算历史，
    /// 但那本来也不是「返回」该负责的事。
    /// </summary>
    private readonly List<PageViewModel> _history = [];

    /// <summary>最多记这么多步：再长只是白占内存，用户也不会连点五十次返回。</summary>
    private const int HistoryLimit = 50;

    /// <summary>这一步是回退自己触发的，别把它又记进历史。</summary>
    private bool _restoringHistory;

    /// <summary>返回箭头能不能点。没历史时显示成禁用而不是藏起来——藏掉会让搜索框左右跳。</summary>
    public bool CanGoBack => _history.Count > 0;

    [RelayCommand]
    private async Task GoBackAsync()
    {
        if (_history.Count == 0)
            return;

        var target = _history[^1];
        _history.RemoveAt(_history.Count - 1);

        _restoringHistory = true;
        try
        {
            ContentIsBack = true;
            await PageCatalog.Current.ActivateAsync(target, force: false);
        }
        finally
        {
            _restoringHistory = false;
        }

        OnPropertyChanged(nameof(CanGoBack));
    }

    [RelayCommand]
    private Task RefreshAsync() => PageCatalog.Current.ActivateAsync(PageCatalog.Current.CurrentKind, force: true);

    /// <summary>给截图 / 自检脚本用：切到某一页并等它加载完。</summary>
    public Task ShowPageAsync(MusicPage page) => PageCatalog.Current.ActivateAsync(page, force: true);

    // ---------------------------------------------------------------- 状态栏

    /// <summary>
    /// 当前页面的状态文案（列表在拉什么、加载到几首）。
    /// 界面上不再有常驻的状态栏：操作结果走提示条弹出来，
    /// 这里只剩「加载遮罩上那句说明」和自检脚本读的值，所以别再往这里塞操作结果。
    /// </summary>
    public string Status
    {
        get => PageCatalog.Current.CurrentPage?.Status ?? "";
        set
        {
            if (PageCatalog.Current.CurrentPage is { } page)
                page.Status = value;
        }
    }

    public bool IsBusy => PageCatalog.Current.CurrentPage?.IsBusy ?? false;

    /// <summary>
    /// 只写状态、不弹提示条。播放流程（取地址 → 缓冲 → 开播 → 定位 → 播完）全都走这里：
    /// 那是点了播放之后必然发生的一串事，弹条只会挡住列表，出问题才值得打断视线。
    /// 状态本身还得写，<c>--seekcheck</c> / <c>--autonextcheck</c> 靠读它判断流程走到哪一步。
    /// </summary>
    public void SetStatus(string status) => Status = status;

    /// <summary>
    /// 报一条普通操作结果（复制成功、切了随机、换了桌面歌词…）。写状态 + 弹提示条。
    /// title 是等级标签，具体消息放在 content，条子上呈现为「标题 + 正文」两行。
    /// </summary>
    public void Say(string status)
    {
        SetStatus(status);
        InfoBarService.InfoBarManager.Information("提示", status);
    }

    /// <summary>干成了：歌单建好、改名成功、退出登录。绿色那条。</summary>
    public void SaySuccess(string status)
    {
        SetStatus(status);
        InfoBarService.InfoBarManager.Success("成功", status);
    }

    /// <summary>提醒：用户还差一步才能得到他想要的结果（没登录、点了空的队列）。</summary>
    public void SayWarn(string status)
    {
        SetStatus(status);
        InfoBarService.InfoBarManager.Warning("警告", status);
    }

    /// <summary>失败：接口报错、播放中断这类，图标和颜色要一眼能分出来。</summary>
    public void SayError(string status)
    {
        SetStatus(status);
        // 库的 Error 默认 isClosable=true / duration=-1（常驻），给个时长让它自己走。
        InfoBarService.InfoBarManager.Error("错误", status, duration: 5200);
    }

    // ---------------------------------------------------------------- 我喜欢：全局索引

    /// <summary>
    /// 「我喜欢」的索引现在是一份共享状态（<see cref="LikedCatalog"/>）。
    /// 这里保留同名入口给自检与播放条用，内部读写都落到那份索引上。
    /// </summary>
    public bool IsLiked(string mid) => LikedCatalog.Current.IsLiked(mid);

    public async Task EnsureLikedIndexAsync()
    {
        if (!IsLoggedIn)
            return;

        try
        {
            var liked = await QQMusicClient.GetLikedAsync();
            LikedCatalog.Current.Replace(liked.Select(track => track.Mid));
        }
        catch (Exception)
        {
            // 读不到就先按空集合走，点了心形会自己补上。
        }
    }

    /// <summary>把索引里的状态刷到所有显示心形的行上（整份索引换了之后）。</summary>
    public void RefreshLikedFlags() => LikedCatalog.Current.Refresh();

    /// <summary>改一首歌的收藏状态：先改共享索引，再让所有显示它的行跟着换心形。</summary>
    public void SetLikedLocal(Track track, bool liked) => LikedCatalog.Current.Set(track.Mid, liked);

    // ---------------------------------------------------------------- 当前行

    /// <summary>当前正在播的曲目 key；没在播时是空串。视图用它定位要滚到哪一行。</summary>
    public string NowPlayingMid { get; private set; } = "";

    /// <summary>
    /// 有没有歌在播。
    /// 歌词页拿它决定底色：在播时跟着封面走，没在播时退回主题色。
    /// </summary>
    public bool HasNowPlaying => PlaybackSnapshot.Current.HasTrack;

    /// <summary>
    /// 按当前播放快照重新标记行上的「正在放」。
    ///
    /// 以前是外壳遍历所有页面去写，页面换个排版就得改外壳；现在每个页面自己订阅快照变化，
    /// 这里只负责把「变了」这件事发布出去（播放、切歌、暂停都会经过 <see cref="PublishPlayback"/>）。
    /// </summary>
    public void MarkNowPlaying()
    {
        PublishPlayback();
        OnPropertyChanged(nameof(HasNowPlaying));
        OnPropertyChanged(nameof(ShowNoLyricsHint));
    }

    /// <summary>正在播的那首在当前页面列表里的下标；不在列表里返回 -1。</summary>
    public int IndexOfNowPlaying()
    {
        var key = PlaybackSnapshot.Current.NowPlayingKey;
        if (key.Length == 0)
            return -1;

        var tracks = CurrentPage.Tracks;
        for (var i = 0; i < tracks.Count; i++)
        {
            if (tracks[i].Track.Key == key)
                return i;
        }

        return -1;
    }

    // ---------------------------------------------------------------- 搜索

    /// <summary>标题栏输入框里的字。真正的状态在 <see cref="SearchState"/>。</summary>
    public string Query
    {
        get => SearchState.Current.Query;
        set => SearchState.Current.Set(value);
    }

    /// <summary>标题栏回车 / 右键「查看歌手」。关键词要么来自参数，要么是输入框里现有的。</summary>
    [RelayCommand]
    private async Task SearchAsync(string? query)
    {
        query = string.IsNullOrWhiteSpace(query) ? Query : query;
        if (string.IsNullOrWhiteSpace(query))
            return;

        Query = query;
        await PageCatalog.Current.ActivateAsync(MusicPage.Search, force: true);
    }

    private bool _disposed;

    /// <summary>
    /// 收掉所有会跨窗口存活的资源。幂等：关闭窗口和程序级 Shutdown 都会走到这里，
    /// 命令行自检在 Environment.Exit 前也会再调一次。
    ///
    /// 最关键的是最后那句全局快捷键：<c>KeySubscriber.RunAsync()</c> 起的是常驻钩子线程，
    /// 不停掉的话窗口关了、Avalonia 消息循环也结束了，进程还会被它挂在后台
    /// （表现就是「设置里选了退出程序，点 ✕ 却没退出」）。
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _ticker.Stop();
        _qrCts?.Cancel();

        // 保存要在会话还活着的时候做：位置只能从解码器读出来。
        SavePlaybackMemory();

        _session?.Dispose();
        _mediaSession?.Dispose();
        _mediaSession = null;
        LikedCatalog.Current.Changed -= OnLikedCatalogChanged;
        AppMessage.UnregisterAll(this);

        // 钩子线程偶尔停不下来, SharpHook 会抛 HookException。
        // 退出路径上不该因为这一句把「关窗」变成异常: 进程马上就要结束, 线程跟着一起销毁。
        try
        {
            GlobalShortcutKeyService.KeySubscriber.Dispose();
        }
        catch (Exception)
        {
            // 没停掉也不影响退出。
        }
    }
}
