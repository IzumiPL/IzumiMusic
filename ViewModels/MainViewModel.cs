using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IzumiMusic.Models;
using IzumiMusic.Services;
using IzumiMusic.Services.QQMusic;
using IzumiMusic.ViewModels.Pages;
using IzumiMusic.Views;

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
/// </summary>
public partial class MainViewModel : ViewModelBase, IDisposable
{
    /// <summary>曲目行占的高度（行高 48 + 上下各 1px 间距）。虚拟列表按它算滚动偏移。</summary>
    public const double TrackRowStride = 50;

    private readonly DispatcherTimer _ticker;

    private readonly Dictionary<MusicPage, PageViewModel> _pages = [];

    /// <summary>已经收进「我喜欢」的歌曲 mid。跨页面共用一份，行上的心形都读它。</summary>
    private readonly HashSet<string> _likedMids = new(StringComparer.Ordinal);

    [ObservableProperty]
    public partial bool ContentIsBack { get; set; }

    public MainViewModel()
    {
        _ticker = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _ticker.Tick += (_, _) => Tick();
        _ticker.Start();

        Home = new HomePageViewModel(this);
        DailyPage = new DailyPageViewModel(this);
        RadioPage = new RadioPageViewModel(this);
        ToplistPage = new ToplistPageViewModel(this);
        PurchasedPage = new PurchasedPageViewModel(this);
        PlaylistsPage = new PlaylistsPageViewModel(this);
        LocalPage = new LocalPageViewModel(this);
        LoadLocalFolders();
        SettingsPage = new SettingsPageViewModel(this);
        SearchPage = new SearchPageViewModel(this);

        foreach (var page in AllPages)
            _pages[page.Kind] = page;

        // 侧栏高亮跟着「选了哪个歌单」走，所以歌单页的选中变化也要通知外壳。
        PlaylistsPage.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PlaylistsPageViewModel.SelectedPlaylist))
                OnPropertyChanged(nameof(NavKey));
        };

        CurrentPage = Home;
        // 配置和 VM 现在都是 0–100 整数，只需夹一次范围，防止手改配置文件写出界的值。
        Volume = Math.Clamp(AppSettings.Current.Volume, 0, 100);

        // 上次登录过就直接复用本地凭证，启动时顺手确认一下会员状态。
        QQMusicClient.RestoreAccount();
        ApplyAccount();

        if (IsLoggedIn)
        {
            _ = RefreshAccountAsync();
            _ = PlaylistsPage.PrefetchAsync();
            _ = EnsureLikedIndexAsync();
        }

        _ = LoadCurrentAsync();

        RegisterGlobalShortcutKey();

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

    public HomePageViewModel Home { get; }

    public DailyPageViewModel DailyPage { get; }

    public RadioPageViewModel RadioPage { get; }

    public ToplistPageViewModel ToplistPage { get; }

    public PurchasedPageViewModel PurchasedPage { get; }

    public PlaylistsPageViewModel PlaylistsPage { get; }

    public LocalPageViewModel LocalPage { get; }

    public SettingsPageViewModel SettingsPage { get; }

    public SearchPageViewModel SearchPage { get; }

    public IEnumerable<PageViewModel> AllPages =>
    [
        Home, DailyPage, RadioPage, ToplistPage, PurchasedPage, PlaylistsPage, LocalPage, SettingsPage, SearchPage,
    ];

    /// <summary>当前页面。绑定给 <c>StackContent.Content</c>，换对象就是一次转场。</summary>
    [ObservableProperty]
    public partial PageViewModel CurrentPage { get; set; }

    partial void OnCurrentPageChanged(PageViewModel value)
    {
        OnPropertyChanged(nameof(SelectedPlaylist));
        OnPropertyChanged(nameof(IsSettingsPage));
        OnPropertyChanged(nameof(IsPlaylistsPage));
        OnPropertyChanged(nameof(HasSelectedPlaylist));
        OnPropertyChanged(nameof(NavKey));
    }

    /// <summary>
    /// 换页时把原来那一页记进返回栈。
    ///
    /// 记在这里而不是 <see cref="SwitchToAsync"/> 里，是因为搜索是直接给
    /// <see cref="CurrentPage"/> 赋值的，别的入口以后也可能这么干——
    /// 只有「当前页真的换了」这一个点，是绕不过去的。
    /// </summary>
    partial void OnCurrentPageChanged(PageViewModel? oldValue, PageViewModel newValue)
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
    public bool IsSettingsPage => CurrentPage.Kind == MusicPage.Settings;

    public MusicPage Page
    {
        get => CurrentPage.Kind;
        set => CurrentPage = _pages[value];
    }

    // ---------------------------------------------------------------- 自检 / 截图用的直给入口
    //
    // 这些名字是老接口：命令行那几个自检脚本按「当前页面」读列表和状态，
    // 现在数据在页面上，这里只是把它们顺手转过去。

    public ObservableCollection<TrackRow> Tracks => CurrentPage.Tracks;

    public bool IsPlaylistsPage => CurrentPage.Kind == MusicPage.Playlists;

    public bool HasSelectedPlaylist => PlaylistsPage.HasSelectedPlaylist;

    public IRelayCommand RefreshPageCommand => RefreshCommand;

    /// <summary>给自检脚本用的直给入口：只切页，不拉数据。</summary>
    public MusicPage PageOverride
    {
        set => CurrentPage = _pages[value];
    }

    /// <summary>
    /// 侧栏当前高亮的键。
    ///
    /// 侧栏控件认的是字符串键，不认识 ViewModel；这里把「现在在哪一页 / 选了哪个歌单」
    /// 翻成一个键给它，反过来点击侧栏由窗口的代码后置翻译成导航命令。
    /// 搜索页不属于任何侧栏项，返回 null，整条导航都不高亮。
    /// </summary>
    public string? NavKey => CurrentPage.Kind switch
    {
        MusicPage.Home => "home",
        MusicPage.Daily => "daily",
        MusicPage.Radio => "radio",
        MusicPage.Toplist => "toplist",
        MusicPage.Purchased => "purchased",
        MusicPage.Local => LocalPage.ActiveFolderId is { Length: > 0 } folderId ? $"lf:{folderId}" : null,
        MusicPage.Settings => "settings",
        MusicPage.Playlists => SelectedPlaylist is { } p ? $"pl:{p.Brief.DissId}" : null,
        _ => null,
    };

    /// <summary>侧栏是否展开（收起来就是只留图标的窄条）。窗口的侧栏绑的是它。</summary>
    [ObservableProperty]
    public partial bool IsSidebarExpanded { get; set; } = true;

    /// <summary>我的歌单：侧栏展开后的子项、首页卡片和歌单页共用这一份。</summary>
    public ObservableCollection<PlaylistRow> Playlists { get; } = [];

    public PlaylistRow? SelectedPlaylist => PlaylistsPage.SelectedPlaylist;

    /// <summary>加号只在登录后出现——匿名建歌单没有意义。</summary>
    public bool CanAddPlaylist => IsLoggedIn;

    // ---------------------------------------------------------------- 导航

    [RelayCommand]
    private Task SelectPageAsync(MusicPage page)
    {
        var target = _pages[page];
        return ReferenceEquals(target, CurrentPage) ? Task.CompletedTask : SwitchToAsync(target);
    }

    /// <summary>
    /// 切到某一页并让它自己拉数据。已经拉过的页面不会再打接口（除非 force），
    /// 所以来回切页很快；当前正在播的那一行由 <see cref="MarkNowPlaying"/> 重新标出来。
    /// </summary>
    public async Task SwitchToAsync(PageViewModel page, bool force = false)
    {
        if (!ReferenceEquals(CurrentPage, page))
            CurrentPage = page;

        ContentIsBack = false;
        await page.LoadAsync(force);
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
            await SwitchToAsync(target);
        }
        finally
        {
            _restoringHistory = false;
        }

        OnPropertyChanged(nameof(CanGoBack));
    }

    [RelayCommand]
    private Task OpenSettingsAsync() => SwitchToAsync(SettingsPage);

    [RelayCommand]
    private Task RefreshAsync() => CurrentPage.LoadAsync(force: true);

    private Task LoadCurrentAsync() => CurrentPage.LoadAsync();

    /// <summary>给截图 / 自检脚本用：切到某一页并等它加载完。</summary>
    public Task ShowPageAsync(MusicPage page) => SwitchToAsync(_pages[page], force: true);

    // ---------------------------------------------------------------- 状态栏

    /// <summary>
    /// 当前页面的状态文案（列表在拉什么、加载到几首）。
    /// 界面上不再有常驻的状态栏：操作结果走 <see cref="InfoBarService"/> 弹提示条，
    /// 这里只剩「加载遮罩上那句说明」和自检脚本读的值，所以别再往这里塞操作结果。
    /// </summary>
    public string Status
    {
        get => CurrentPage.Status;
        set => CurrentPage.Status = value;
    }

    public bool IsBusy => CurrentPage.IsBusy;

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

    public bool IsLiked(string mid) => mid.Length > 0 && _likedMids.Contains(mid);

    /// <summary>
    /// 后台把「我喜欢」整份读一次，建成 mid 集合。
    /// 有了它，别的页面里同一首歌的心形就能显示成实心，不用逐页去比对列表。
    /// </summary>
    public async Task EnsureLikedIndexAsync()
    {
        if (!IsLoggedIn)
            return;

        try
        {
            var liked = await QQMusicClient.GetLikedAsync();
            _likedMids.Clear();
            foreach (var track in liked)
                _likedMids.Add(track.Mid);

            RefreshLikedFlags();
        }
        catch (Exception)
        {
            // 读不到就先按空集合走，点了心形会自己补上。
        }
    }

    /// <summary>把索引里的状态刷到所有页面的行上。</summary>
    public void RefreshLikedFlags()
    {
        foreach (var page in AllPages)
        {
            foreach (var row in page.Tracks)
                row.IsLiked = IsLiked(row.Track.Mid);
        }

        // 正在播的那一行和播放条上那颗心不一定属于某个页面（首页卡片、电台队列都会这样）。
        if (CurrentTrack is { } current)
            current.IsLiked = IsLiked(current.Track.Mid);
        if (Selected is { } selected)
            selected.IsLiked = IsLiked(selected.Track.Mid);

        OnPropertyChanged(nameof(IsCurrentLiked));
    }

    /// <summary>改一首歌的收藏状态：先改本地索引和所有页面上的行，再让调用方决定要不要发请求。</summary>
    public void SetLikedLocal(Track track, bool liked)
    {
        if (liked)
            _likedMids.Add(track.Mid);
        else
            _likedMids.Remove(track.Mid);

        foreach (var page in AllPages)
        {
            foreach (var row in page.Tracks)
            {
                if (row.Track.Mid == track.Mid)
                    row.IsLiked = liked;
            }
        }

        if (CurrentTrack is { } current && current.Track.Mid == track.Mid)
            current.IsLiked = liked;
        if (Selected is { } selected && selected.Track.Mid == track.Mid)
            selected.IsLiked = liked;

        OnPropertyChanged(nameof(IsCurrentLiked));
    }

    // ---------------------------------------------------------------- 当前行

    /// <summary>当前正在播的曲目 mid；没在播时是空串。视图用它定位要滚到哪一行。</summary>
    public string NowPlayingMid { get; private set; } = "";

    /// <summary>
    /// 有没有歌在播（<see cref="NowPlayingMid"/> 的非空版本）。
    /// 歌词页拿它决定底色：在播时跟着封面走，没在播时退回主题色。
    /// 通知由 <see cref="MarkNowPlaying"/> 统一发——播放、切歌、停止都会经过那里。
    /// </summary>
    public bool HasNowPlaying => NowPlayingMid.Length > 0;

    /// <summary>
    /// 按 <see cref="NowPlayingMid"/> 重新标记所有页面里的当前行。
    /// 切页、切歌、上一首 / 下一首之后都要调一次——行容器会被重建，靠引用比对是不可靠的。
    ///
    /// 顺手把 <see cref="TrackRow.IsPlayingNow"/> 也写掉：行首那三根律动条靠它决定
    /// 继续跳还是冻住。只写 IsCurrent 的话，按了暂停小条还在动，看着像没停下来。
    /// </summary>
    public void MarkNowPlaying()
    {
        TrackRow? current = null;

        foreach (var page in AllPages)
        {
            foreach (var row in page.Tracks)
            {
                var isCurrent = NowPlayingMid.Length > 0 && row.Track.Key == NowPlayingMid;
                row.IsCurrent = isCurrent;
                row.IsPlayingNow = isCurrent && IsPlaying;
                if (isCurrent && ReferenceEquals(page, CurrentPage))
                    current = row;
            }
        }

        Selected = current;
        OnPropertyChanged(nameof(HasNowPlaying));
        OnPropertyChanged(nameof(ShowNoLyricsHint));
    }

    /// <summary>正在播的那首在当前页面列表里的下标；不在列表里返回 -1。</summary>
    public int IndexOfNowPlaying()
    {
        if (NowPlayingMid.Length == 0)
            return -1;

        var tracks = CurrentPage.Tracks;
        for (var i = 0; i < tracks.Count; i++)
        {
            if (tracks[i].Track.Key == NowPlayingMid)
                return i;
        }

        return -1;
    }

    // ---------------------------------------------------------------- 搜索

    [ObservableProperty]
    public partial string Query { get; set; }

    partial void OnQueryChanged(string value) => SearchPage.NotifyQueryChanged();

    [RelayCommand]
    private async Task SearchAsync()
    {
        if (string.IsNullOrWhiteSpace(Query))
            return;

        CurrentPage = SearchPage;
        await SearchPage.SearchAsync(Query);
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
        _session?.Dispose();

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

    [ObservableProperty]
    public partial DesktopLyricsPosition DesktopLyricsPosition { get; set; }
}