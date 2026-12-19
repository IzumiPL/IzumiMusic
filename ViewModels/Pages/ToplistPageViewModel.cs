using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lunote.Messaging;
using Lunote.Models;
using Lunote.Services;
using Lunote.Services.QQMusic;

namespace Lunote.ViewModels.Pages;

/// <summary>
/// 排行榜：顶部四张巅峰榜精选卡 + 下方「全部榜单」海报墙，点任意卡片看那张榜的曲目表。
///
/// 目录只打一次 <c>musicToplist.ToplistInfoServer/GetAll</c>：分组、两种封面、播放量、
/// 日期和前三首都在回包里，所以卡片一渲染出来就是齐的，只有封面图异步解码。
/// 曲目表仍按 50 首一页滚动加载。点卡片只切换页内状态，列表上方那颗「全部榜单」
/// 退回卡片墙——榜单页在侧栏里始终是同一个页面，不走外壳的返回栈。
/// </summary>
public sealed partial class ToplistPageViewModel : PageViewModel
{
    private const int PageSize = 50;

    /// <summary>目录接口能拿到、但歌曲接口读不出曲目（视频 / 有声书）的两张榜，不往卡片墙上摆。</summary>
    private static readonly HashSet<int> ExcludedIds = [75, 201];

    public ToplistPageViewModel()
    {
        // 首页的榜单卡片只发一条「打开这张榜」，不用认识这一页。
        AppMessage.Handle<ToplistSelectRequestMessage>(this, message =>
        {
            if (_loadingDirectory)
            {
                _pendingTopId = message.TopId;
                return;
            }

            var row = Toplists.FirstOrDefault(item => item.Entry.Id == message.TopId);
            if (row is not null)
                _ = OpenToplistAsync(row);
            else
                _pendingTopId = message.TopId;
        });
    }

    /// <summary>当前正在看的榜。翻页要按它的 topid 去取，不能看 SelectedToplist 有没有被换掉。</summary>
    private ToplistRow? _activeRow;

    /// <summary>卡片封面的取消源；刷新 / 闲置释放时停掉上一批下载。</summary>
    private CancellationTokenSource? _coverCts;

    /// <summary>目录正在拉取时收到的「打开某张榜」请求，拉完再兑现，避免和列表填充抢跑。</summary>
    private int? _pendingTopId;

    private bool _loadingDirectory;

    public override MusicPage Kind => MusicPage.Toplist;

    public override string Title =>
        IsListVisible && SelectedToplist is { } t ? t.Name : "排行榜";

    public override string Subtitle
    {
        get
        {
            if (!IsListVisible || SelectedToplist is not { } t)
                return "巅峰榜 · 地区榜 · 特色榜 · 全球榜";

            var parts = new List<string>(3);
            if (t.Caption.Length > 0)
                parts.Add(t.Caption);
            if (t.UpdateText.Length > 0)
                parts.Add(t.UpdateText);
            if (t.PlayCountText.Length > 0)
                parts.Add($"{t.PlayCountText} 播放");
            return parts.Count > 0 ? string.Join(" · ", parts) : "每日更新";
        }
    }

    /// <summary>全部榜单（含顶部四张）。选中、刷新和自检遍历用。</summary>
    public ObservableCollection<ToplistRow> Toplists { get; } = [];

    /// <summary>顶部四张巅峰榜精选卡：飙升 / 热歌 / 新歌 / 流行指数。</summary>
    public ObservableCollection<ToplistRow> FeaturedToplists { get; } = [];

    /// <summary>「全部榜单」海报墙：除顶部四张之外的所有榜。</summary>
    public ObservableCollection<ToplistRow> AllToplists { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    [NotifyPropertyChangedFor(nameof(Subtitle))]
    public partial ToplistRow? SelectedToplist { get; set; }

    /// <summary>true 显示某张榜的曲目表，false 显示卡片墙。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCardsVisible))]
    [NotifyPropertyChangedFor(nameof(Title))]
    [NotifyPropertyChangedFor(nameof(Subtitle))]
    public partial bool IsListVisible { get; set; }

    public bool IsCardsVisible => !IsListVisible;

    /// <summary>卡片和曲目都算页面的缓存；闲置释放时整份还回去。</summary>
    protected override bool HasCachedData =>
        Loaded || Tracks.Count > 0 || Toplists.Count > 0;

    public override async Task LoadAsync(bool force = false)
    {
        if (Loaded && !force)
            return;

        IsBusy = true;
        Status = "正在加载排行榜…";
        try
        {
            if (force || Toplists.Count == 0)
                await ReloadDirectoryAsync();

            // 目录拉取期间收到的「打开某张榜」请求在这里兑现（首页点榜单卡片走这条路）。
            if (_pendingTopId is { } pending)
            {
                _pendingTopId = null;
                var pendingRow = Toplists.FirstOrDefault(row => row.Id == pending);
                if (pendingRow is not null)
                {
                    IsListVisible = true;
                    await SelectToplistAsync(pendingRow);
                    return;
                }
            }

            var row = SelectedToplist ?? Toplists.FirstOrDefault();
            if (row is null)
            {
                EmptyText = "暂时没有榜单，点右上角「刷新」再试一次";
                MarkLoaded();
                return;
            }

            // 曲目表照旧先取第一张 / 上次看的那张，点开列表不用再等一轮；
            // 界面进来看的是卡片墙（IsListVisible 默认 false）。
            await SelectToplistAsync(row);
        }
        catch (Exception ex)
        {
            FailStatus($"读取排行榜失败：{ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ---------------------------------------------------------------- 目录与封面

    private async Task ReloadDirectoryAsync()
    {
        var selectedId = SelectedToplist?.Id;
        _loadingDirectory = true;
        _coverCts?.Cancel();
        _coverCts?.Dispose();
        _coverCts = null;

        try
        {
            IReadOnlyList<ToplistDirectoryGroup> groups;
            try
            {
                groups = await QQMusicClient.GetToplistDirectoryAsync();
            }
            catch (Exception)
            {
                groups = [];
            }

            var infos = new List<ToplistInfo>();
            foreach (var group in groups)
                infos.AddRange(group.Toplists);

            // 目录接口偶尔抽风时退回写死的九张榜：至少名字和曲目表还能用，封面留占位。
            if (infos.Count == 0)
            {
                infos.AddRange(QQMusicClient.Toplists.Select(entry => new ToplistInfo(
                    entry.Id, entry.Name, entry.Caption, "", "", 0, "",
                    Array.Empty<ToplistPreviewSong>())));
            }

            // 顶部四张巅峰榜：按目录顺序取巅峰榜组的前四张（飙升 / 热歌 / 新歌 / 流行指数）。
            var featuredIds = infos
                .Where(info => info.Group == "巅峰榜" && !ExcludedIds.Contains(info.Id) && info.Id != 67)
                .Take(4)
                .Select(info => info.Id)
                .ToHashSet();

            Toplists.Clear();
            FeaturedToplists.Clear();
            AllToplists.Clear();

            foreach (var info in infos)
            {
                if (ExcludedIds.Contains(info.Id))
                    continue;

                var row = new ToplistRow(info);
                row.PlayCountText = FormatListenCount(info.ListenCount);
                row.UpdateText = FormatUpdateText(info.UpdateDate);
                row.DateText = info.UpdateDate;
                foreach (var song in info.TopSongs.Take(3))
                    row.TopTracks.Add(new ToplistPreviewItem(row.TopTracks.Count + 1, song.Title, song.Artist));

                Toplists.Add(row);
                if (featuredIds.Contains(info.Id))
                    FeaturedToplists.Add(row);
                else
                    AllToplists.Add(row);
            }

            // force 刷新时尽量保住原来选中的那张榜；换了新行对象后旧引用要跟着换掉。
            SelectedToplist = selectedId is { } id
                ? Toplists.FirstOrDefault(row => row.Id == id)
                : null;
            if (SelectedToplist is not null)
                _activeRow = SelectedToplist;
            else
                _activeRow = null;

            StartCoverLoad();
        }
        finally
        {
            _loadingDirectory = false;
        }
    }

    private void StartCoverLoad()
    {
        _coverCts?.Cancel();
        _coverCts?.Dispose();
        var cts = new CancellationTokenSource();
        _coverCts = cts;
        _ = LoadCoversAsync(cts.Token);
    }

    private async Task LoadCoversAsync(CancellationToken ct)
    {
        try
        {
            await Task.WhenAll(Toplists.Select(row => LoadCoverAsync(row, ct)));
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// 每张榜按自己出现的位置只取对应那张封面：顶部精选卡用 frontPicUrl（300 小方图），
    /// 全部榜单海报用 headPicUrl（500 海报）。两张图片地址都在 <see cref="ToplistInfo"/> 里。
    /// </summary>
    private async Task LoadCoverAsync(ToplistRow row, CancellationToken ct)
    {
        try
        {
            var isFeatured = FeaturedToplists.Contains(row);
            var url = isFeatured ? row.ThumbUrl : row.PosterUrl;
            if (url.Length > 0)
            {
                var bitmap = await RemoteImage.LoadAsync(url, 300, ct);
                if (ct.IsCancellationRequested)
                    return;
                if (isFeatured)
                    row.Thumb = bitmap;
                else
                    row.Poster = bitmap;
            }

            if (!ct.IsCancellationRequested)
                row.IsPreviewLoaded = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // 单张封面拉不到就留着占位图标，其他卡片照常显示；刷新会再试一次。
            if (!ct.IsCancellationRequested)
                row.IsPreviewLoaded = true;
        }
    }

    private static string FormatListenCount(long count)
    {
        if (count <= 0)
            return "";
        if (count >= 100_000_000)
            return (count / 100_000_000d).ToString("0.0", CultureInfo.InvariantCulture) + "亿";
        if (count >= 10_000)
            return (count / 10_000d).ToString("0.0", CultureInfo.InvariantCulture) + "万";
        return count.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>接口给 "2026-12-18"，抬头副标题只留「12-18 更新」；卡片下面的日期保留原文。</summary>
    private static string FormatUpdateText(string updateDate)
    {
        if (updateDate.Length == 0)
            return "";
        return updateDate.Length >= 10
            ? $"{updateDate[5..10]} 更新"
            : $"{updateDate} 更新";
    }

    // ---------------------------------------------------------------- 卡片墙

    /// <summary>点卡片：切到列表状态并取这张榜的曲目。</summary>
    [RelayCommand]
    private async Task OpenToplistAsync(ToplistRow? row)
    {
        if (row is null)
            return;

        IsListVisible = true;
        await SelectToplistAsync(row);
    }

    /// <summary>列表上方的「全部榜单」：回到卡片墙。</summary>
    [RelayCommand]
    private void BackToCards() => IsListVisible = false;

    // ---------------------------------------------------------------- 曲目表

    [RelayCommand]
    private async Task SelectToplistAsync(ToplistRow? row)
    {
        if (row is null)
            return;

        foreach (var item in Toplists)
            item.IsSelected = ReferenceEquals(item, row);
        SelectedToplist = row;
        MarkLoaded();

        // 同一张榜已经取过就不再重拉：从列表退回再点开 / 重复点同一张都该秒开。
        if (ReferenceEquals(_activeRow, row) && Tracks.Count > 0)
            return;

        await LoadToplistAsync(row);
    }

    private async Task LoadToplistAsync(ToplistRow row)
    {
        _activeRow = row;
        HasMore = false;
        EmptyText = $"「{row.Name}」暂时取不到内容";

        await LoadTracksAsync($"正在加载「{row.Name}」…",
            ct => QQMusicClient.GetToplistSongsAsync(row.Entry.Id, PageSize, 0, ct));

        // 取满一页才可能有下一页；不满说明这张榜就到这儿了。
        if (ReferenceEquals(_activeRow, row))
            HasMore = Tracks.Count >= PageSize;
    }

    protected override async Task FetchMoreAsync()
    {
        if (_activeRow is not { } row)
            return;

        var begin = Tracks.Count;
        var more = await QQMusicClient.GetToplistSongsAsync(row.Entry.Id, PageSize, begin);

        if (!ReferenceEquals(_activeRow, row))
            return; // 翻页途中用户换了一张榜，这一批不要了

        if (more.Count == 0)
        {
            HasMore = false;
            Status = $"「{row.Name}」已经到底了（{Tracks.Count} 首）";
            return;
        }

        AppendTracks(more);
        HasMore = more.Count >= PageSize;
        Status = $"已加载 {Tracks.Count} 首，滚到底继续加载";
    }

    protected override void OnTracksAppended() => OnPropertyChanged(nameof(Subtitle));

    protected override void ReleasePageData()
    {
        _coverCts?.Cancel();
        _coverCts?.Dispose();
        _coverCts = null;

        Toplists.Clear();
        FeaturedToplists.Clear();
        AllToplists.Clear();
        SelectedToplist = null;
        _activeRow = null;
        _pendingTopId = null;
    }
}
