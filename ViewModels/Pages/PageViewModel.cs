using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IzumiMusic.Messaging;
using IzumiMusic.Models;
using IzumiMusic.Services;
using IzumiMusic.Services.Runtime;
using IzumiMusic.Utils;

namespace IzumiMusic.ViewModels.Pages;

/// <summary>
/// 一个页面的 ViewModel。
///
/// **它不认识外壳，也不认识别的页面。** 页面之间以前靠 <c>Shell.SwitchToAsync</c>、
/// <c>Shell.DailyPage</c> 这类调用互相抓住，改一个构造函数要动半个工程；
/// 现在只剩两条通道：
/// <list type="bullet">
/// <item>要别人做事 → 发 <see cref="AppMessage"/> 的消息；</item>
/// <item>要读全局状态 → 读 <see cref="AccountState"/> / <see cref="LikedCatalog"/> /
/// <see cref="PlaylistCatalog"/> / <see cref="PlaybackSnapshot"/> 这几个共享服务。</item>
/// </list>
///
/// 页面自己持有它那一份曲目列表与加载状态，切页时互不干扰。
/// 切页动画由 <c>StackContent</c> 负责，它只认「Content 换了个对象」，
/// 所以页面对象创建一次就够了，<see cref="LoadAsync"/> 里带缓存。
/// </summary>
public abstract partial class PageViewModel : ObservableObject
{
    private CancellationTokenSource? _loadCts;

    /// <summary>这一批行封面下载的取消源。列表被换掉时一起作废。</summary>
    private CancellationTokenSource? _coverCts;

    private bool _loaded;

    protected PageViewModel()
    {
        Tracks.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsEmptyVisible));

        // 页面实例是单例，跟着进程一起活，所以这几条订阅不需要反注册。
        AccountState.Current.Changed += (_, _) => OnAccountChanged();
        LikedCatalog.Current.Changed += (_, e) => OnLikedChanged(e);
        PlaybackSnapshot.Current.Changed += (_, _) => OnPlaybackChanged();

        // 取消收藏 / 从歌单移除之后，只有真正显示这一行的页面把它摘掉。
        AppMessage.Handle<DropTrackRowMessage>(this, message =>
        {
            if (!Tracks.Remove(message.Row))
                return;

            Renumber();
            OnPropertyChanged(nameof(IsEmptyVisible));
        });

        // 切页由外壳发消息，页面自己认领：只有 Kind 对得上的那一页才去加载。
        AppMessage.Handle<PageActivatedMessage>(this, message =>
        {
            if (Kind != message.Page)
                return;

            // 记下「最近一次被切到」，闲置释放按它判断这一页还能不能留着数据。
            _lastActiveUtc = DateTime.UtcNow;

            message.Completion = LoadAsync(message.Force);
        });

        // 曲目表滚到底会喊一声，带着它正在显示的那份集合；
        // 只有集合是自己的那一页才翻页（别的页面正显示着它自己的列表，不关这里的事）。
        AppMessage.Handle<LoadMoreTracksMessage>(this, message =>
        {
            if (!ReferenceEquals(message.Source, Tracks))
                return;

            // 该不该翻由命令自己判断（没下一页 / 正在翻 / 正在整体加载都会直接返回）。
            if (LoadMoreCommand.CanExecute(null))
                LoadMoreCommand.Execute(null);
        });

        PlayCommand = new AsyncRelayCommand<TrackRow?>(row =>
        {
            AppMessage.Play(row);
            return Task.CompletedTask;
        });
        ToggleLikeCommand = new AsyncRelayCommand<TrackRow?>(row =>
        {
            if (row is not null)
                AppMessage.ToggleLike(row);
            return Task.CompletedTask;
        });
        OpenLoginCommand = new RelayCommand(() => AppMessage.Send(new LoginRequestMessage()));
        RefreshCommand = new RelayCommand(() => _ = LoadAsync(force: true));
        PlayAllCommand = new RelayCommand(() => AppMessage.PlayList(Tracks));
        ShufflePlayCommand = new RelayCommand(() => AppMessage.Command(PlaybackCommandKind.ShufflePlay));
    }

    // ---------------------------------------------------------------- 页面身份

    public abstract MusicPage Kind { get; }

    public abstract string Title { get; }

    public virtual string Subtitle => "";

    /// <summary>要登录才有内容的页面；未登录时列表位置换成登录引导。</summary>
    public virtual bool NeedsLogin => false;

    /// <summary>设置页没有列表，页头那个「刷新」也就不该出现。</summary>
    public virtual bool CanRefresh => true;

    /// <summary>右键菜单里「从歌单移除」只在歌单页出现。</summary>
    public virtual bool CanRemoveFromPlaylist => false;

    /// <summary>右键菜单里「从列表中移除」只在本地音乐页出现。</summary>
    public virtual bool CanRemoveFromLocal => false;

    // ---------------------------------------------------------------- 列表状态

    public ObservableCollection<TrackRow> Tracks { get; } = [];

    /// <summary>
    /// 页面状态文案：列表在拉什么、加载到几首。
    /// 界面上只剩加载遮罩那句说明在用它（页头不再有状态胶囊），
    /// 操作结果走提示条。
    /// </summary>
    [ObservableProperty]
    public partial string Status { get; set; } = "";

    /// <summary>
    /// 失败时统一从这里报：状态照旧写进 <see cref="Status"/>，
    /// 另外弹一条错误提示——遮罩一收，用户就看不到「为什么是空的」了。
    /// </summary>
    protected void FailStatus(string text)
    {
        Status = text;
        InfoBarService.Error(text);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmptyVisible))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string EmptyText { get; set; } = "这里还没有内容，点右上角「刷新」再试一次";

    public bool IsLoggedIn => AccountState.Current.IsLoggedIn;

    public bool IsGateVisible => NeedsLogin && !IsLoggedIn;

    /// <summary>
    /// 空状态要不要显示。默认按曲目表判断；首页这种「一屏卡片、没有曲目表」的页面会改写它。
    /// </summary>
    public virtual bool IsEmptyVisible => Tracks.Count == 0 && !IsBusy && !IsGateVisible;

    public virtual string GateText => "登录后读取你在 QQ 音乐里的内容";

    // ---------------------------------------------------------------- 页面自己就能做的动作

    /// <summary>播放一行（双击、行首播放键）。真正的播放由外壳收到消息之后执行。</summary>
    public IAsyncRelayCommand<TrackRow?> PlayCommand { get; }

    public IAsyncRelayCommand<TrackRow?> ToggleLikeCommand { get; }

    public IRelayCommand OpenLoginCommand { get; }

    public IRelayCommand RefreshCommand { get; }

    /// <summary>页头的「播放全部」：把这一页的列表整份交给外壳。</summary>
    public IRelayCommand PlayAllCommand { get; }

    /// <summary>页头的「随机播放」：打乱的是外壳的播放队列，不是界面上的顺序。</summary>
    public IRelayCommand ShufflePlayCommand { get; }

    /// <summary>账号卡副标题（登录方式）。页面自己读共享状态，不经过外壳。</summary>
    public string AccountSubtitle => AccountState.Current.Subtitle;

    /// <summary>「我的歌单」那一份共享缓存。页面只读。</summary>
    public ObservableCollection<PlaylistRow> Playlists => PlaylistCatalog.Current.Items;

    // ---------------------------------------------------------------- 加载

    public abstract Task LoadAsync(bool force = false);

    /// <summary>登录态变了之后让页面下次进来重新拉一遍。</summary>
    public void Invalidate() => _loaded = false;

    /// <summary>页面是否已经拉过一次。切回来就不重复打接口了。</summary>
    protected bool Loaded => _loaded;

    protected void MarkLoaded() => _loaded = true;

    // ---------------------------------------------------------------- 闲置释放

    /// <summary>最后一次被切到的时间（UTC）。</summary>
    private DateTime _lastActiveUtc = DateTime.UtcNow;

    /// <summary>
    /// 多久没被切到过了。当前页一律算 0：用户正看着它，里面的图和数据都在用。
    /// </summary>
    public TimeSpan InactiveFor =>
        ReferenceEquals(PageCatalog.Current.CurrentPage, this)
            ? TimeSpan.Zero
            : DateTime.UtcNow - _lastActiveUtc;

    /// <summary>
    /// 这一页手上有没有值得放掉的东西。派生页面有卡片、大图的要一起算进来，
    /// 否则「曲目表是空的」会被当成「已经释放过」，卡片里的封面就一直留着。
    /// </summary>
    protected virtual bool HasCachedData => _loaded || Tracks.Count > 0;

    /// <summary>
    /// 闲置太久就把这一页的数据放掉：曲目行（连同封面）、派生页面自己的卡片，
    /// 并把「已加载」作废——下次切回来走正常加载路径重新取。
    ///
    /// 只在当前不显示的页面上调用（<see cref="PageCatalog.TrimIdlePages"/> 保证），
    /// 所以不会有「列表在用户眼前突然变空」的情况。
    /// </summary>
    public bool ReleaseIdleData(TimeSpan idle)
    {
        if (idle <= TimeSpan.Zero || InactiveFor < idle || !HasCachedData)
            return false;

        // 还在路上的加载 / 封面下载先停掉，否则刚放完又有一批行被塞回来。
        _loadCts?.Cancel();
        ClearTracks();

        ReleasePageData();
        Invalidate();
        Status = "";

        // 放完之后重置计时：免得同一份「已经空了的页面」每轮扫描都被判一次。
        _lastActiveUtc = DateTime.UtcNow;
        return true;
    }

    /// <summary>派生页面在这里放自己的卡片 / 大图（曲目行由基类统一清）。</summary>
    protected virtual void ReleasePageData()
    {
    }

    /// <summary>
    /// 统一的「取列表 → 换列表 → 报状态」。失败也走同一条路：
    /// 清空列表、把原因写进状态栏，界面显示空状态而不是一片红。
    /// </summary>
    protected async Task LoadTracksAsync(
        string loadingText, Func<CancellationToken, Task<IReadOnlyList<Track>>> fetch)
    {
        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        IsBusy = true;
        Status = loadingText;

        try
        {
            var tracks = await fetch(cts.Token);
            if (cts.Token.IsCancellationRequested)
                return;

            FillTracks(tracks);
            Status = tracks.Count == 0 ? "没有取到内容" : $"已加载 {tracks.Count} 首";
            _loaded = true;
        }
        catch (OperationCanceledException)
        {
            // 切页 / 刷新的正常退出。
        }
        catch (Exception ex)
        {
            FillTracks([]);
            FailStatus($"加载失败：{ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                // 只解引用，不 Dispose：外面可能还握着它想 Cancel，
                // 一 Dispose 就会在 Cancel 里撞上 ObjectDisposedException。
                _loadCts = null;
                IsBusy = false;
            }
        }
    }

    /// <summary>换掉列表内容, 顺手按「正在播放的那首」重新标记当前行。</summary>
    protected void FillTracks(IReadOnlyList<Track> tracks)
    {
        // 上一批行的封面还在路上就作废: 换列表之后它们谁都看不到了,
        // 继续下载只是白占带宽, 解码出来的位图还会立刻变成垃圾。
        _coverCts?.Cancel();
        var cts = new CancellationTokenSource();
        _coverCts = cts;

        Tracks.Clear();

        var i = 0;
        foreach (var track in tracks)
            Tracks.Add(new TrackRow(++i, track, cts.Token) { IsLiked = LikedCatalog.Current.IsLiked(track.Mid) });

        MarkNowPlayingLocal();
        OnTracksFilled();

        // 整份列表换掉之后, 上一页那几百行连同封面一起成了垃圾, 让回收器收一趟。
        MemoryTrim.Request();
    }

    // ---------------------------------------------------------------- 滚动加载

    /// <summary>还有没有下一页。列表滚到底时由视图看它决定要不要去取。</summary>
    [ObservableProperty]
    public partial bool HasMore { get; set; }

    /// <summary>正在取下一页。防止滚动时连续触发好几次。</summary>
    [ObservableProperty]
    public partial bool IsLoadingMore { get; set; }

    /// <summary>
    /// 取下一页。列表快滚到底时由 TrackList 触发。
    ///
    /// 页面自己决定「下一页」是什么：搜索是翻 page，榜单是挪 song_begin。
    /// 默认什么都不做——歌单、日推这类一次就给全的页面没有下一页。
    /// </summary>
    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (!HasMore || IsBusy || IsLoadingMore)
            return;

        IsLoadingMore = true;
        try
        {
            await FetchMoreAsync();
        }
        catch (OperationCanceledException)
        {
            // 切页 / 换关键词，正常退出。
        }
        catch (Exception ex)
        {
            FailStatus($"加载更多失败：{ex.Message}");
        }
        finally
        {
            IsLoadingMore = false;
        }
    }

    protected virtual Task FetchMoreAsync() => Task.CompletedTask;

    /// <summary>
    /// 往列表尾部追加。序号接着往下排，收藏状态按全局索引补上。
    ///
    /// 只在尾部 Add，不重建整个集合：虚拟列表靠 Reset 之外的动作才不会把视口弹回去，
    /// 用户正往下翻的时候列表突然跳回顶部是很糟的体验。
    /// </summary>
    protected void AppendTracks(IReadOnlyList<Track> tracks)
    {
        if (tracks.Count == 0)
            return;

        var token = _coverCts?.Token ?? CancellationToken.None;
        var i = Tracks.Count;
        foreach (var track in tracks)
            Tracks.Add(new TrackRow(++i, track, token) { IsLiked = LikedCatalog.Current.IsLiked(track.Mid) });

        MarkNowPlayingLocal();
        OnTracksAppended();
    }

    /// <summary>追加之后的钩子（副标题、状态栏之类）。</summary>
    protected virtual void OnTracksAppended()
    {
    }

    /// <summary>
    /// 列表换完之后的通知。首页、日推这类页面除了列表还有别的排版（卡片、横幅），
    /// 它们都由这份列表派生，所以统一在这里跟着重建，避免每个页面各写一遍「改完记得同步」。
    /// </summary>
    protected virtual void OnTracksFilled()
    {
    }

    protected void ClearTracks()
    {
        _coverCts?.Cancel();
        Tracks.Clear();
    }

    /// <summary>需要登录的页面：清空列表并写一句「为什么是空的」。</summary>
    protected void ShowGate(string status)
    {
        ClearTracks();
        Status = status;
    }

    /// <summary>序号从 1 重排（删行之后用）。</summary>
    protected void Renumber()
    {
        for (var i = 0; i < Tracks.Count; i++)
            Tracks[i].Index = i + 1;
    }

    // ---------------------------------------------------------------- 全局状态变化

    /// <summary>
    /// 按播放快照重新标记本页的行。
    ///
    /// 只扫自己这一份列表：以前是外壳遍历所有页面去写，页面换个排版就得改外壳，
    /// 现在谁的行谁自己管，外壳只负责发一条「变了」的信号。
    /// </summary>
    protected void MarkNowPlayingLocal()
    {
        var snapshot = PlaybackSnapshot.Current;
        var key = snapshot.NowPlayingKey;

        foreach (var row in Tracks)
        {
            var isCurrent = key.Length > 0 && row.Track.Key == key;
            row.IsCurrent = isCurrent;
            row.IsPlayingNow = isCurrent && snapshot.IsPlaying;
        }
    }

    /// <summary>账号变了。基类只管登录门禁那几个属性，页面自己的派生属性在重写里补。</summary>
    protected virtual void OnAccountChanged()
    {
        OnPropertyChanged(nameof(IsLoggedIn));
        OnPropertyChanged(nameof(IsGateVisible));
        OnPropertyChanged(nameof(IsEmptyVisible));
        OnPropertyChanged(nameof(AccountSubtitle));
    }

    /// <summary>某一首的收藏状态变了：只改显示它的行，不动列表本身。</summary>
    protected virtual void OnLikedChanged(LikedChangedEventArgs e)
    {
        var snapshot = PlaybackSnapshot.Current;

        foreach (var row in Tracks)
        {
            if (e.Mid.Length == 0 || row.Track.Mid == e.Mid)
                row.IsLiked = LikedCatalog.Current.IsLiked(row.Track.Mid);
        }

        // 整份索引换掉时，正在播的那一行也要跟着走一遍。
        if (e.Mid.Length == 0 && snapshot.Track is { } current)
            current.IsLiked = LikedCatalog.Current.IsLiked(current.Track.Mid);
    }

    /// <summary>播放状态变了：重标当前行。电台卡片这类页面在自己的重写里补派生属性。</summary>
    protected virtual void OnPlaybackChanged()
    {
        MarkNowPlayingLocal();
    }
}
