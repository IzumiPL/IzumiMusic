using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IzumiMusic.Models;
using IzumiMusic.Services;
using IzumiMusic.Services.QQMusic;
using IzumiMusic.Utils;

namespace IzumiMusic.ViewModels.Pages;

/// <summary>
/// 一个页面的 ViewModel。
///
/// 页面自己持有它那一份曲目列表和状态文案，切页时互不干扰；
/// 播放、收藏、账号这些跨页面的东西都通过 <see cref="Shell"/> 走，
/// 页面不直接碰播放器，也不自己发请求改别人的列表。
///
/// 切页动画由 <c>StackContent</c> 负责，它只认「Content 换了个对象」，
/// 所以页面对象创建一次就够了，<see cref="LoadAsync"/> 里带缓存。
/// </summary>
public abstract partial class PageViewModel : ObservableObject
{
    private CancellationTokenSource? _loadCts;

    /// <summary>这一批行封面下载的取消源。列表被换掉时一起作废。</summary>
    private CancellationTokenSource? _coverCts;

    private bool _loaded;

    protected PageViewModel(MainViewModel shell)
    {
        Shell = shell;

        Tracks.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsEmptyVisible));
        Shell.PropertyChanged += OnShellPropertyChanged;
    }

    public MainViewModel Shell { get; }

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
    /// 操作结果走 <see cref="InfoBarService"/> 弹提示条。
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
        InfoBarService.InfoBarManager.Error("错误", text, duration: 5200);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmptyVisible))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string EmptyText { get; set; } = "这里还没有内容，点右上角「刷新」再试一次";

    public bool IsGateVisible => NeedsLogin && !Shell.IsLoggedIn;

    /// <summary>
    /// 空状态要不要显示。默认按曲目表判断；首页这种「一屏卡片、没有曲目表」的页面会改写它。
    /// </summary>
    public virtual bool IsEmptyVisible => Tracks.Count == 0 && !IsBusy && !IsGateVisible;

    public virtual string GateText => "登录后读取你在 QQ 音乐里的内容";

    // ---------------------------------------------------------------- 转发给外壳

    public IAsyncRelayCommand<TrackRow?> PlayCommand => Shell.PlayCommand;

    public IAsyncRelayCommand<TrackRow?> ToggleLikeCommand => Shell.ToggleLikeCommand;

    public IRelayCommand OpenLoginCommand => Shell.OpenLoginCommand;

    public IRelayCommand RefreshCommand => Shell.RefreshCommand;

    public ObservableCollection<PlaylistRow> Playlists => Shell.Playlists;

    public bool IsLoggedIn => Shell.IsLoggedIn;

    // ---------------------------------------------------------------- 加载

    public abstract Task LoadAsync(bool force = false);

    /// <summary>登录态变了之后让页面下次进来重新拉一遍。</summary>
    public void Invalidate() => _loaded = false;

    /// <summary>页面是否已经拉过一次。切回来就不重复打接口了。</summary>
    protected bool Loaded => _loaded;

    protected void MarkLoaded() => _loaded = true;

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
            Tracks.Add(new TrackRow(++i, track, cts.Token) { IsLiked = Shell.IsLiked(track.Mid) });

        Shell.MarkNowPlaying();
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
            Tracks.Add(new TrackRow(++i, track, token) { IsLiked = Shell.IsLiked(track.Mid) });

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
        if (ReferenceEquals(Shell.CurrentPage, this))
            Shell.Selected = null;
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

    protected virtual void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.IsLoggedIn))
            return;

        OnPropertyChanged(nameof(IsLoggedIn));
        OnPropertyChanged(nameof(IsGateVisible));
        OnPropertyChanged(nameof(IsEmptyVisible));
    }
}
