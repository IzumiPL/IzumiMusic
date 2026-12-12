using System;
using System.Threading;
using System.Threading.Tasks;
using IzumiMusic.Models;
using IzumiMusic.Services.QQMusic;
using IzumiMusic.Services.Runtime;

namespace IzumiMusic.ViewModels.Pages;

/// <summary>
/// 搜索结果页。不在侧栏里，输关键词按回车才会切过来。
///
/// 搜索词存在外壳的 <c>Query</c> 上（那是标题栏输入框的状态），
/// 这里只负责「拿一个词去搜、把结果装进自己的列表」。
///
/// 结果是分页拿的：接口单页最多 20 条，一次给不了几百首。
/// 所以先取第一页，列表滚到底再取下一页，追加到尾部——
/// 用户感觉是「一边滚一边出来」，而不是等一个固定的条数。
/// </summary>
public sealed class SearchPageViewModel : PageViewModel
{
    public SearchPageViewModel()
    {
        // 输入框的内容在共享状态里，这里只跟它走，不再回头去读外壳的 Query。
        SearchState.Current.Changed += (_, _) => OnPropertyChanged(nameof(Subtitle));
    }

    /// <summary>接口单页上限就是 20，要多了也不会给。</summary>
    private const int PageSize = 20;

    /// <summary>
    /// 最多翻多少页。搜索接口很容易撞限流（两次请求强制间隔 1 秒），
    /// 翻到 240 首以后基本没人再往下看，继续翻只会换来一串 2001。
    /// </summary>
    private const int MaxPages = 12;

    private CancellationTokenSource? _searchCts;

    private string _keyword = "";

    private int _page;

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

    public override async Task LoadAsync(bool force = false)
    {
        if (Loaded && !force)
            return;

        await SearchAsync(SearchState.Current.Query);
    }

    /// <summary>换一个关键词重新搜。快速改词时会把上一次请求取消掉。</summary>
    public async Task SearchAsync(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword))
            return;

        _keyword = keyword.Trim();
        _page = 1;

        _searchCts?.Cancel();
        _searchCts = new CancellationTokenSource();
        var ct = _searchCts.Token;

        HasMore = false;
        IsBusy = true;
        Status = "搜索中…";
        EmptyText = "没有结果（接口可能限流，稍等再试）";

        try
        {
            var tracks = await QQMusicClient.SearchSongsAsync(_keyword, PageSize, 1, ct);
            if (ct.IsCancellationRequested)
                return;

            FillTracks(tracks);
            HasMore = tracks.Count >= PageSize && MaxPages > 1;
            Status = tracks.Count == 0
                ? "没有结果（接口可能限流，稍等再试）"
                : $"找到 {tracks.Count} 首，滚到底继续加载";
            MarkLoaded();
        }
        catch (OperationCanceledException)
        {
            // 被新的搜索取代，什么都不用做。
        }
        catch (Exception ex)
        {
            FailStatus($"搜索失败：{ex.Message}");
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(Subtitle));
        }
    }

    /// <summary>滚到底之后再来一页。</summary>
    protected override async Task FetchMoreAsync()
    {
        if (_keyword.Length == 0)
            return;

        if (_page >= MaxPages)
        {
            HasMore = false;
            Status = $"已显示 {Tracks.Count} 首，换个更具体的关键词能搜得更准";
            return;
        }

        var next = _page + 1;
        var ct = _searchCts?.Token ?? CancellationToken.None;
        var tracks = await QQMusicClient.SearchSongsAsync(_keyword, PageSize, next, ct);
        if (ct.IsCancellationRequested)
            return;

        if (tracks.Count == 0)
        {
            HasMore = false;
            Status = $"已显示全部 {Tracks.Count} 首";
            return;
        }

        _page = next;
        AppendTracks(tracks);
        HasMore = tracks.Count >= PageSize && _page < MaxPages;
        Status = $"已加载 {Tracks.Count} 首，滚到底继续加载";
    }

    /// <summary>搜索词变了，副标题跟着变（此时还没有结果）。</summary>
    public void NotifyQueryChanged() => OnPropertyChanged(nameof(Subtitle));
}
