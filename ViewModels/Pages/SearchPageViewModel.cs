using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lunote.Messaging;
using Lunote.Models;
using Lunote.Services;
using Lunote.Services.QQMusic;
using Lunote.Services.Runtime;

namespace Lunote.ViewModels.Pages;

/// <summary>搜索页顶部的四段: 歌曲 / 专辑 / 歌单 / 歌手.</summary>
public enum SearchTab
{
    Song = 0,
    Album = 1,
    Playlist = 2,
    Singer = 3,
}

/// <summary>
/// 搜索结果页. 不在侧栏里, 输关键词按回车才会切过来.
///
/// 顶部用 SegmentedBar 切成四段: 歌曲 / 专辑 / 歌单 / 歌手.
/// 每段各自缓存当前关键词的结果, 切回来不重搜; 换关键词时全部清空并从歌曲段重新开始.
/// 四段都支持滚动到底翻页: 歌曲段走 TrackList 的 LoadMoreTracksMessage,
/// 其余三段走 LoadMoreSearchMessage, 共用基类 IsLoadingMore / HasMore.
/// </summary>
public sealed partial class SearchPageViewModel : PageViewModel
{
    /// <summary>接口单页上限就是 20, 要多了也不会给.</summary>
    private const int PageSize = 20;

    /// <summary>
    /// 最多翻多少页. 搜索接口很容易撞限流 (两次请求强制间隔 1 秒),
    /// 翻到 240 条以后基本没人再往下看, 继续翻只会换来一串 2001.
    /// </summary>
    private const int MaxPages = 12;

    /// <summary>当前关键词的生命周期, 换词 / 刷新时取消还在路上的加载更多.</summary>
    private CancellationTokenSource? _keywordCts;

    /// <summary>当前分段首屏加载的取消源, 切分段时取消上一段的首屏请求.</summary>
    private CancellationTokenSource? _loadCts;

    private string _keyword = "";

    /// <summary>换词时程序性把 SelectedTabIndex 拉回 0, 别让属性变更再去触发一次加载.</summary>
    private bool _suppressTabLoad;

    private int _songPage;
    private bool _songHasMore;
    private bool _songLoaded;

    private int _albumPage;
    private bool _albumHasMore;
    private bool _albumLoaded;

    private int _playlistPage;
    private bool _playlistHasMore;
    private bool _playlistLoaded;

    private int _singerPage;
    private bool _singerHasMore;
    private bool _singerLoaded;

    public SearchPageViewModel()
    {
        // 输入框的内容在共享状态里, 这里只跟它走, 不再回头去读外壳的 Query.
        SearchState.Current.Changed += (_, _) => OnPropertyChanged(nameof(Subtitle));

        AppMessage.Handle<LoadMoreSearchMessage>(this, _ =>
        {
            if (!IsLoadingMore && !IsBusy && HasMore)
                LoadMoreCommand.Execute(null);
        });
    }

    public override MusicPage Kind => MusicPage.Search;

    public override string Title => "搜索";

    public override string Subtitle
    {
        get
        {
            var query = SearchState.Current.Query;
            return string.IsNullOrWhiteSpace(query) ? "输入关键词" : $"关键词「{query}」";
        }
    }

    /// <summary>歌曲空状态由 TrackList 画; 其余三段各自画, 这里只管歌曲那一栏.</summary>
    public override bool IsEmptyVisible => IsSongTab && Tracks.Count == 0 && !IsBusy;

    // ---------------------------------------------------------------- 分段

    [ObservableProperty]
    public partial int SelectedTabIndex { get; set; }

    public SearchTab CurrentTab => (SearchTab)Math.Clamp(SelectedTabIndex, 0, 3);

    public bool IsSongTab => SelectedTabIndex == 0;

    public bool IsAlbumTab => SelectedTabIndex == 1;

    public bool IsPlaylistTab => SelectedTabIndex == 2;

    public bool IsSingerTab => SelectedTabIndex == 3;

    partial void OnSelectedTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(CurrentTab));
        OnPropertyChanged(nameof(IsSongTab));
        OnPropertyChanged(nameof(IsAlbumTab));
        OnPropertyChanged(nameof(IsPlaylistTab));
        OnPropertyChanged(nameof(IsSingerTab));
        OnPropertyChanged(nameof(IsEmptyVisible));
        RaiseResultStateChanged();
        UpdateHasMore();

        if (_suppressTabLoad)
            return;

        _ = SwitchTabAsync();
    }

    // ---------------------------------------------------------------- 各段结果

    /// <summary>专辑: 和已购页共用 AlbumCard, 点一张切到专辑详情页.</summary>
    public ObservableCollection<AlbumCard> Albums { get; } = [];

    /// <summary>歌单: 和首页共用 DiscoverCard, 点开走推荐歌单页.</summary>
    public ObservableCollection<DiscoverCard> Playlists { get; } = [];

    /// <summary>歌手: 圆形头像卡, 点一下切到歌手详情页.</summary>
    public ObservableCollection<SingerCard> Singers { get; } = [];

    public bool HasAlbums => Albums.Count > 0;

    public bool HasPlaylists => Playlists.Count > 0;

    public bool HasSingers => Singers.Count > 0;

    public bool AlbumEmptyVisible => IsAlbumTab && _albumLoaded && Albums.Count == 0 && !IsBusy;

    public bool PlaylistEmptyVisible => IsPlaylistTab && _playlistLoaded && Playlists.Count == 0 && !IsBusy;

    public bool SingerEmptyVisible => IsSingerTab && _singerLoaded && Singers.Count == 0 && !IsBusy;

    // ---------------------------------------------------------------- 加载

    public override async Task LoadAsync(bool force = false)
    {
        if (Loaded && !force)
            return;

        await SearchAsync(SearchState.Current.Query);
    }

    /// <summary>换一个关键词重新搜. 新词会清空四段并回到歌曲段; 同一个词刷新时只重拉当前段.</summary>
    public async Task SearchAsync(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword))
            return;

        var trimmed = keyword.Trim();
        var keywordChanged = !string.Equals(trimmed, _keyword, StringComparison.Ordinal);
        _keyword = trimmed;

        _keywordCts?.Cancel();
        _keywordCts = new CancellationTokenSource();

        if (keywordChanged)
        {
            ResetAllResults();
            if (SelectedTabIndex != 0)
            {
                _suppressTabLoad = true;
                SelectedTabIndex = 0;
                _suppressTabLoad = false;
            }
        }

        await LoadFirstPageAsync(CurrentTab);
    }

    /// <summary>切分段: 这一段的当前关键词已经拉过就直接显示, 否则拉第一页.</summary>
    private async Task SwitchTabAsync()
    {
        if (_keyword.Length == 0)
            return;

        var tab = CurrentTab;
        if (IsTabLoaded(tab))
        {
            // 上一段的首屏请求还在路上的话停掉, 当前段直接显示缓存.
            _loadCts?.Cancel();
            _loadCts = null;
            IsBusy = false;
            UpdateHasMore();
            Status = CachedStatus(tab);
            RaiseResultStateChanged();
            return;
        }

        await LoadFirstPageAsync(tab);
    }

    private async Task LoadFirstPageAsync(SearchTab tab)
    {
        if (_keyword.Length == 0)
            return;

        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var ct = cts.Token;

        IsBusy = true;
        HasMore = false;
        Status = "搜索中…";
        EmptyText = "没有结果（接口可能限流，稍等再试）";

        try
        {
            switch (tab)
            {
                case SearchTab.Song:
                {
                    var tracks = await QQMusicClient.SearchSongsAsync(_keyword, PageSize, 1, ct);
                    if (ct.IsCancellationRequested)
                        return;

                    FillTracks(tracks);
                    _songPage = 1;
                    _songHasMore = tracks.Count >= PageSize && _songPage < MaxPages;
                    _songLoaded = true;
                    Status = tracks.Count == 0 ? "没有找到歌曲" : $"找到 {tracks.Count} 首，滚到底继续加载";
                    break;
                }
                case SearchTab.Album:
                {
                    var albums = await QQMusicClient.SearchAlbumsAsync(_keyword, PageSize, 1, ct);
                    if (ct.IsCancellationRequested)
                        return;

                    Albums.Clear();
                    foreach (var album in albums)
                        Albums.Add(ToAlbumCard(album));

                    _albumPage = 1;
                    _albumHasMore = albums.Count >= PageSize && _albumPage < MaxPages;
                    _albumLoaded = true;
                    Status = albums.Count == 0 ? "没有找到专辑" : $"找到 {albums.Count} 张专辑，滚到底继续加载";
                    break;
                }
                case SearchTab.Playlist:
                {
                    var playlists = await QQMusicClient.SearchPlaylistsAsync(_keyword, PageSize, 1, ct);
                    if (ct.IsCancellationRequested)
                        return;

                    Playlists.Clear();
                    foreach (var playlist in playlists)
                        Playlists.Add(new DiscoverCard(playlist));

                    _playlistPage = 1;
                    _playlistHasMore = playlists.Count >= PageSize && _playlistPage < MaxPages;
                    _playlistLoaded = true;
                    Status = playlists.Count == 0 ? "没有找到歌单" : $"找到 {playlists.Count} 个歌单，滚到底继续加载";
                    break;
                }
                case SearchTab.Singer:
                {
                    var singers = await QQMusicClient.SearchSingersAsync(_keyword, PageSize, 1, ct);
                    if (ct.IsCancellationRequested)
                        return;

                    Singers.Clear();
                    foreach (var singer in singers)
                        Singers.Add(new SingerCard(singer));

                    _singerPage = 1;
                    _singerHasMore = singers.Count >= PageSize && _singerPage < MaxPages;
                    _singerLoaded = true;
                    Status = singers.Count == 0 ? "没有找到歌手" : $"找到 {singers.Count} 位歌手，滚到底继续加载";
                    break;
                }
            }

            MarkLoaded();
        }
        catch (OperationCanceledException)
        {
            // 被切分段 / 换关键词取代, 什么都不用做.
        }
        catch (Exception ex)
        {
            MarkTabLoaded(tab);
            FailStatus($"{TabName(tab)}搜索失败：{ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                _loadCts = null;
                IsBusy = false;
                UpdateHasMore();
                RaiseResultStateChanged();
                OnPropertyChanged(nameof(Subtitle));
            }
        }
    }

    /// <summary>滚到底之后再来一页. 歌曲段由 TrackList 触发, 其余三段由 LoadMoreSearchMessage 触发.</summary>
    protected override async Task FetchMoreAsync()
    {
        if (_keyword.Length == 0)
            return;

        var tab = CurrentTab;
        if (!HasMoreFor(tab))
        {
            HasMore = false;
            return;
        }

        if (PageFor(tab) >= MaxPages)
        {
            SetHasMore(tab, false);
            UpdateHasMore();
            Status = AllLoadedStatus(tab);
            return;
        }

        var next = PageFor(tab) + 1;
        var ct = _keywordCts?.Token ?? CancellationToken.None;

        switch (tab)
        {
            case SearchTab.Song:
            {
                var tracks = await QQMusicClient.SearchSongsAsync(_keyword, PageSize, next, ct);
                if (ct.IsCancellationRequested)
                    return;

                if (tracks.Count == 0)
                {
                    _songHasMore = false;
                    Status = $"已显示全部 {Tracks.Count} 首";
                    UpdateHasMore();
                    return;
                }

                _songPage = next;
                AppendTracks(tracks);
                _songHasMore = tracks.Count >= PageSize && _songPage < MaxPages;
                Status = $"已加载 {Tracks.Count} 首，滚到底继续加载";
                break;
            }
            case SearchTab.Album:
            {
                var albums = await QQMusicClient.SearchAlbumsAsync(_keyword, PageSize, next, ct);
                if (ct.IsCancellationRequested)
                    return;

                if (albums.Count == 0)
                {
                    _albumHasMore = false;
                    Status = $"已显示全部 {Albums.Count} 张专辑";
                    UpdateHasMore();
                    return;
                }

                foreach (var album in albums)
                    Albums.Add(ToAlbumCard(album));

                _albumPage = next;
                _albumHasMore = albums.Count >= PageSize && _albumPage < MaxPages;
                Status = $"已加载 {Albums.Count} 张专辑，滚到底继续加载";
                break;
            }
            case SearchTab.Playlist:
            {
                var playlists = await QQMusicClient.SearchPlaylistsAsync(_keyword, PageSize, next, ct);
                if (ct.IsCancellationRequested)
                    return;

                if (playlists.Count == 0)
                {
                    _playlistHasMore = false;
                    Status = $"已显示全部 {Playlists.Count} 个歌单";
                    UpdateHasMore();
                    return;
                }

                foreach (var playlist in playlists)
                    Playlists.Add(new DiscoverCard(playlist));

                _playlistPage = next;
                _playlistHasMore = playlists.Count >= PageSize && _playlistPage < MaxPages;
                Status = $"已加载 {Playlists.Count} 个歌单，滚到底继续加载";
                break;
            }
            case SearchTab.Singer:
            {
                var singers = await QQMusicClient.SearchSingersAsync(_keyword, PageSize, next, ct);
                if (ct.IsCancellationRequested)
                    return;

                if (singers.Count == 0)
                {
                    _singerHasMore = false;
                    Status = $"已显示全部 {Singers.Count} 位歌手";
                    UpdateHasMore();
                    return;
                }

                foreach (var singer in singers)
                    Singers.Add(new SingerCard(singer));

                _singerPage = next;
                _singerHasMore = singers.Count >= PageSize && _singerPage < MaxPages;
                Status = $"已加载 {Singers.Count} 位歌手，滚到底继续加载";
                break;
            }
        }

        UpdateHasMore();
        RaiseResultStateChanged();
    }

    // ---------------------------------------------------------------- 动作

    /// <summary>点专辑卡片: 和点歌单一样切到详情页看曲目列表, 返回走标题栏的返回箭头.</summary>
    [RelayCommand]
    private void OpenAlbum(AlbumCard? card)
    {
        if (card is null)
            return;

        var info = card.Info;
        if (info.AlbumMid.Length == 0)
        {
            InfoBarService.Warn("这张专辑缺少标识，打不开详情");
            return;
        }

        AppMessage.Send(new OpenAlbumDetailMessage(
            new AlbumSearchResult(0, info.AlbumMid, info.Name, info.Artist, info.CoverUrl, info.SongCount, "")));
    }

    /// <summary>点歌单卡片: 和首页歌单卡一样, 跳到歌单页打开这张歌单.</summary>
    [RelayCommand]
    private void OpenPlaylist(DiscoverCard? card)
    {
        if (card is null)
            return;

        var brief = new PlaylistBrief(card.DissId, card.Name, 0, card.CoverUrl, IsFavorite: false);
        AppMessage.Send(new OpenRecommendedPlaylistMessage(brief));
    }

    /// <summary>点歌手卡片: 和点歌单一样切到详情页看这位歌手的歌曲, 返回走标题栏的返回箭头.</summary>
    [RelayCommand]
    private void OpenSinger(SingerCard? card)
    {
        if (card is null)
            return;

        if (card.Info.Mid.Length == 0)
        {
            InfoBarService.Warn("这位歌手缺少标识，打不开详情");
            return;
        }

        AppMessage.Send(new OpenSingerDetailMessage(card.Info));
    }

    // ---------------------------------------------------------------- 状态小工具

    private void ResetAllResults()
    {
        _loadCts?.Cancel();
        _loadCts = null;

        ClearTracks();
        Albums.Clear();
        Playlists.Clear();
        Singers.Clear();

        _songPage = _albumPage = _playlistPage = _singerPage = 0;
        _songHasMore = _albumHasMore = _playlistHasMore = _singerHasMore = false;
        _songLoaded = _albumLoaded = _playlistLoaded = _singerLoaded = false;
        HasMore = false;

        RaiseResultStateChanged();
    }

    // ---------------------------------------------------------------- 闲置释放

    /// <summary>除曲目表外, 三段卡片也算缓存数据.</summary>
    protected override bool HasCachedData =>
        Loaded || Albums.Count > 0 || Playlists.Count > 0 || Singers.Count > 0;

    /// <summary>长时间不在搜索页时把四段状态一起清干净, 下次重新按关键词搜索.</summary>
    protected override void ReleasePageData()
    {
        _loadCts?.Cancel();
        _loadCts = null;
        _keywordCts?.Cancel();
        _keywordCts = null;

        Albums.Clear();
        Playlists.Clear();
        Singers.Clear();
        _keyword = "";
        _songPage = _albumPage = _playlistPage = _singerPage = 0;
        _songHasMore = _albumHasMore = _playlistHasMore = _singerHasMore = false;
        _songLoaded = _albumLoaded = _playlistLoaded = _singerLoaded = false;
        HasMore = false;

        RaiseResultStateChanged();
    }

    private static AlbumCard ToAlbumCard(AlbumSearchResult album) =>
        new(new PurchasedAlbum(album.Mid, album.Name, album.Artist, album.CoverUrl, album.SongCount));

    private bool IsTabLoaded(SearchTab tab) => tab switch
    {
        SearchTab.Song => _songLoaded,
        SearchTab.Album => _albumLoaded,
        SearchTab.Playlist => _playlistLoaded,
        SearchTab.Singer => _singerLoaded,
        _ => false,
    };

    private void MarkTabLoaded(SearchTab tab)
    {
        switch (tab)
        {
            case SearchTab.Song:
                _songLoaded = true;
                break;
            case SearchTab.Album:
                _albumLoaded = true;
                break;
            case SearchTab.Playlist:
                _playlistLoaded = true;
                break;
            case SearchTab.Singer:
                _singerLoaded = true;
                break;
        }
    }

    private bool HasMoreFor(SearchTab tab) => tab switch
    {
        SearchTab.Song => _songHasMore,
        SearchTab.Album => _albumHasMore,
        SearchTab.Playlist => _playlistHasMore,
        SearchTab.Singer => _singerHasMore,
        _ => false,
    };

    private void SetHasMore(SearchTab tab, bool value)
    {
        switch (tab)
        {
            case SearchTab.Song:
                _songHasMore = value;
                break;
            case SearchTab.Album:
                _albumHasMore = value;
                break;
            case SearchTab.Playlist:
                _playlistHasMore = value;
                break;
            case SearchTab.Singer:
                _singerHasMore = value;
                break;
        }
    }

    private int PageFor(SearchTab tab) => tab switch
    {
        SearchTab.Song => _songPage,
        SearchTab.Album => _albumPage,
        SearchTab.Playlist => _playlistPage,
        SearchTab.Singer => _singerPage,
        _ => 0,
    };

    private void UpdateHasMore()
    {
        HasMore = CurrentTab switch
        {
            SearchTab.Song => _songHasMore,
            SearchTab.Album => _albumHasMore,
            SearchTab.Playlist => _playlistHasMore,
            SearchTab.Singer => _singerHasMore,
            _ => false,
        };
    }

    private void RaiseResultStateChanged()
    {
        OnPropertyChanged(nameof(HasAlbums));
        OnPropertyChanged(nameof(HasPlaylists));
        OnPropertyChanged(nameof(HasSingers));
        OnPropertyChanged(nameof(AlbumEmptyVisible));
        OnPropertyChanged(nameof(PlaylistEmptyVisible));
        OnPropertyChanged(nameof(SingerEmptyVisible));
        OnPropertyChanged(nameof(IsEmptyVisible));
    }

    /// <summary>切回已经拉过的分段时, 右上角状态文案按那一栏当前的数量重算.</summary>
    private string CachedStatus(SearchTab tab) => tab switch
    {
        SearchTab.Song => Tracks.Count == 0
            ? "没有找到歌曲"
            : _songHasMore ? $"已加载 {Tracks.Count} 首，滚到底继续加载" : AllLoadedStatus(tab),
        SearchTab.Album => Albums.Count == 0
            ? "没有找到专辑"
            : _albumHasMore ? $"已加载 {Albums.Count} 张专辑，滚到底继续加载" : AllLoadedStatus(tab),
        SearchTab.Playlist => Playlists.Count == 0
            ? "没有找到歌单"
            : _playlistHasMore ? $"已加载 {Playlists.Count} 个歌单，滚到底继续加载" : AllLoadedStatus(tab),
        SearchTab.Singer => Singers.Count == 0
            ? "没有找到歌手"
            : _singerHasMore ? $"已加载 {Singers.Count} 位歌手，滚到底继续加载" : AllLoadedStatus(tab),
        _ => Status,
    };

    private string AllLoadedStatus(SearchTab tab) => tab switch
    {
        SearchTab.Song => $"已显示 {Tracks.Count} 首，换个更具体的关键词能搜得更准",
        SearchTab.Album => $"已显示 {Albums.Count} 张专辑，换个更具体的关键词能搜得更准",
        SearchTab.Playlist => $"已显示 {Playlists.Count} 个歌单，换个更具体的关键词能搜得更准",
        SearchTab.Singer => $"已显示 {Singers.Count} 位歌手，换个更具体的关键词能搜得更准",
        _ => Status,
    };

    private static string TabName(SearchTab tab) => tab switch
    {
        SearchTab.Song => "歌曲",
        SearchTab.Album => "专辑",
        SearchTab.Playlist => "歌单",
        SearchTab.Singer => "歌手",
        _ => "内容",
    };

    /// <summary>搜索词变了, 副标题跟着变 (此时还没有结果).</summary>
    public void NotifyQueryChanged() => OnPropertyChanged(nameof(Subtitle));
}
