using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IzumiMusic.Models;
using IzumiMusic.Services;
using IzumiMusic.Services.QQMusic;

namespace IzumiMusic.ViewModels.Pages;

/// <summary>
/// 首页。
///
/// 版面照 QQ 音乐桌面端的首页排，但**只放歌单**：
/// <list type="bullet">
/// <item>抬头：问候 + 日期，「换一批」在右边；</item>
/// <item>每日推荐：一张大卡，点进去看今天的 30 首；</item>
/// <item>今日为你推荐：推荐流（<c>get_recommend_feed</c>）里的歌单卡，按账号画像推；</item>
/// <item>精选歌单：歌单广场按热度排的那一段；</item>
/// <item>排行榜：固定目录，不发请求；</item>
/// <item>我的歌单：登录后才有，和侧栏共用一份缓存。</item>
/// </list>
///
/// 单曲模块（以前那行「大家都在听」）和电台横幅都搬走了：首页一屏扫过去都是歌单，
/// 想听单曲点歌单、想一直听去电台页——两种意图不该挤在同一屏里抢注意力。
///
/// 点哪张卡播的就是那个模块那一批，不会把别的模块混进来；
/// 卡片封面走 <c>DiscoverCard.Cover</c>（按 300 解码），列表行那份 72px 的小图摊到 142 会糊。
/// </summary>
public sealed partial class HomePageViewModel : PageViewModel
{
    /// <summary>每个歌单模块摆几张。</summary>
    private const int PlaylistTake = 10;

    private readonly (string Name, int TopId)[] _chartEntries =
    [
        ("热歌榜", 26),
        ("新歌榜", 27),
        ("飙升榜", 62),
        ("流行指数", 4),
    ];

    private CancellationTokenSource? _loadCts;

    /// <summary>
    /// 歌单广场的起始位次。「换一批」把它往后挪两段，精选歌单那一行才会跟着变——
    /// 广场接口没有分页游标，只能靠 sin 平移。
    /// </summary>
    private int _playlistStart;

    /// <summary>推荐流翻到第几页。「换一批」往后翻，今日为你推荐才会换人。</summary>
    private int _feedPage = 1;

    public HomePageViewModel(MainViewModel shell) : base(shell)
    {
        foreach (var (name, topId) in _chartEntries)
        {
            var entry = QQMusicClient.Toplists.FirstOrDefault(t => t.Id == topId)
                        ?? new ToplistEntry(topId, name, "巅峰榜");
            Charts.Add(new ChartCard(entry, Charts.Count));
        }

        Shell.Playlists.CollectionChanged += OnPlaylistsChanged;
    }

    public override MusicPage Kind => MusicPage.Home;

    public override string Title => "首页";

    public override string Subtitle => "今天想听点什么";

    /// <summary>
    /// 首页不是「一个列表」：曲目表永远是空的，空状态得按卡片模块来判断，
    /// 否则这一屏歌单全在、底下却挂一句「这里还没有内容」。
    /// </summary>
    public override bool IsEmptyVisible => ForYou.Count == 0 && Discover.Count == 0 && !IsBusy;

    // ---------------------------------------------------------------- 抬头

    /// <summary>「下午好，昵称」——昵称是 QQ 音乐里的用户名，未登录只留问候。</summary>
    public string GreetingText
    {
        get
        {
            var hour = DateTime.Now.Hour;
            var word = hour switch
            {
                < 6 => "夜深了",
                < 11 => "早上好",
                < 14 => "中午好",
                < 18 => "下午好",
                _ => "晚上好",
            };

            // 未登录时 Nickname 是「未登录」，拼进去会变成「下午好，未登录」。
            return Shell.IsLoggedIn && Shell.Nickname is { Length: > 0 } nick ? $"{word}，{nick}" : word;
        }
    }

    public string DateText => $"{DateTime.Now:M 月 d 日} · {WeekdayText}";

    private static string WeekdayText => DateTime.Now.DayOfWeek switch
    {
        DayOfWeek.Monday => "星期一",
        DayOfWeek.Tuesday => "星期二",
        DayOfWeek.Wednesday => "星期三",
        DayOfWeek.Thursday => "星期四",
        DayOfWeek.Friday => "星期五",
        DayOfWeek.Saturday => "星期六",
        _ => "星期日",
    };

    // ---------------------------------------------------------------- 每日推荐卡

    /// <summary>日历块里的大号日期，固定两位，视觉上不会一天宽一天窄。</summary>
    public string DayNumber => DateTime.Now.Day.ToString("00");

    public string MonthText => $"{DateTime.Now.Month} 月";

    /// <summary>日推已经拉过就报数量，没拉过就给一句固定的说明——首页不为它单独打接口。</summary>
    public string DailyMeta => Shell.DailyPage.Tracks.Count > 0
        ? $"今天为你挑了 {Shell.DailyPage.Tracks.Count} 首"
        : "每天 6 点更新，30 首只属于今天";

    // ---------------------------------------------------------------- 模块

    /// <summary>今日为你推荐：推荐流里的歌单。</summary>
    public ObservableCollection<DiscoverCard> ForYou { get; } = [];

    public bool HasForYou => ForYou.Count > 0;

    /// <summary>精选歌单：歌单广场。</summary>
    public ObservableCollection<DiscoverCard> Discover { get; } = [];

    public bool HasDiscover => Discover.Count > 0;

    /// <summary>排行榜卡片（热歌 / 新歌 / 飙升 / 流行指数）。</summary>
    public ObservableCollection<ChartCard> Charts { get; } = [];

    // ---------------------------------------------------------------- 我的歌单模块

    public bool HasPlaylists => Shell.IsLoggedIn && Shell.Playlists.Count > 0;

    private void OnPlaylistsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => OnPropertyChanged(nameof(HasPlaylists));

    // ---------------------------------------------------------------- 加载

    public override Task LoadAsync(bool force = false)
    {
        if (Loaded && !force)
            return Task.CompletedTask;

        EmptyText = "没有取到推荐，点右上角「刷新」再试一次";
        return LoadCoreAsync();
    }

    private async Task LoadCoreAsync()
    {
        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        IsBusy = true;
        Status = "正在挑歌单…";

        var start = _playlistStart;
        var feedPage = _feedPage;

        try
        {
            // 推荐流 + 两段歌单广场并发：三件事互不依赖，串起来会把首屏拖到三四秒。
            var forYou = QQMusicClient.GetRecommendedPlaylistsAsync(feedPage, cts.Token);
            var featured = QQMusicClient.GetDiscoverPlaylistsAsync(PlaylistTake, cts.Token, start);

            // 每日推荐卡右侧那张图是「今天第一首」的封面：日推页没被打开过就没人拉，
            // 卡片只能挂音符。首页加载时顺手把它补上（顺带把 30 首预取好）。
            var daily = Shell.DailyPage.EnsureHeroCoverAsync(cts.Token);

            await Task.WhenAll(forYou, featured);

            // 封面是装饰，不值得为它把首屏拖住：给 1.5 秒，慢就先渲染歌单，
            // 图到位后 DailyPage 会自己发通知，卡片上的音符就换成封面。
            await Task.WhenAny(daily, Task.Delay(1500, cts.Token));
            _ = RefreshDailyMetaAsync(daily);

            if (cts.Token.IsCancellationRequested)
                return;

            FillPlaylists(forYou.Result, ForYou, nameof(HasForYou));
            FillPlaylists(featured.Result, Discover, nameof(HasDiscover));

            Status = ForYou.Count == 0 && Discover.Count == 0
                ? "没有取到歌单"
                : $"已挑好 {ForYou.Count + Discover.Count} 张歌单";

            OnPropertyChanged(nameof(DailyMeta));
            MarkLoaded();
        }
        catch (OperationCanceledException)
        {
            // 切页 / 刷新的正常退出。
        }
        catch (Exception ex)
        {
            ForYou.Clear();
            Discover.Clear();
            OnPropertyChanged(nameof(HasForYou));
            OnPropertyChanged(nameof(HasDiscover));
            FailStatus($"加载失败：{ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                // 只解引用，不 Dispose：外面可能还握着它想 Cancel。
                _loadCts = null;
                IsBusy = false;
            }
        }
    }

    /// <summary>
    /// 日推在后台读完之后，卡片那句「今天为你挑了 N 首」要跟着换成真实数量。
    /// 首页没有等它（等不起），所以在这里补一次通知。
    /// </summary>
    private async Task RefreshDailyMetaAsync(Task daily)
    {
        try
        {
            await daily;
        }
        catch (Exception)
        {
            return;
        }

        OnPropertyChanged(nameof(DailyMeta));
    }

    /// <summary>铺一段歌单。<paramref name="target"/> 是「今日为你推荐」或「精选歌单」。</summary>
    private void FillPlaylists(
        IReadOnlyList<DiscoverPlaylist> playlists, ObservableCollection<DiscoverCard> target, string changed)
    {
        // 两个模块各来自不同接口，偶尔还是会撞同一张（账号画像和热度榜本来就重叠），
        // 精选那边剔掉推荐已经用过的，免得一屏里出现两张一样的卡。
        HashSet<long> used = ReferenceEquals(target, Discover)
            ? ForYou.Select(c => c.DissId).ToHashSet()
            : [];

        target.Clear();
        foreach (var playlist in playlists)
        {
            if (used.Contains(playlist.DissId))
                continue;

            target.Add(new DiscoverCard(playlist));
        }

        OnPropertyChanged(changed);
    }

    // ---------------------------------------------------------------- 动作

    /// <summary>「换一批」：推荐流往后翻一页、歌单广场挪两段，两个模块一起换。</summary>
    [RelayCommand]
    private Task ShuffleAsync()
    {
        _playlistStart += PlaylistTake * 2;
        _feedPage++;
        return LoadAsync(force: true);
    }

    /// <summary>
    /// 点歌单卡（「今日为你推荐」「精选歌单」共用）：跳到歌单页看这张歌单的曲目，
    /// 不直接开播——卡片上写的是歌单，用户想看的是「里面有什么」。
    /// </summary>
    [RelayCommand]
    private Task OpenDiscoverAsync(DiscoverCard? card)
    {
        if (card is null)
            return Task.CompletedTask;

        // 首数要进去读完才知道，先按 0 摆着，读完由歌单页补上真实数字。
        var brief = new PlaylistBrief(card.DissId, card.Name, 0, card.CoverUrl, IsFavorite: false);
        return Shell.PlaylistsPage.ShowRecommendedAsync(brief);
    }

    /// <summary>点榜单卡片：切到排行榜页并选中这张榜。</summary>
    [RelayCommand]
    private async Task OpenChartAsync(ChartCard? card)
    {
        if (card is null)
            return;

        var page = Shell.ToplistPage;
        await Shell.SwitchToAsync(page);

        var row = page.Toplists.FirstOrDefault(t => t.Entry.Id == card.Entry.Id);
        if (row is not null)
            await page.SelectToplistCommand.ExecuteAsync(row);
    }

    /// <summary>点「我的歌单」卡片：切到歌单页并读这个歌单。</summary>
    [RelayCommand]
    private Task OpenPlaylistAsync(PlaylistRow? row)
        => row is null ? Task.CompletedTask : Shell.PlaylistsPage.SelectPlaylistCommand.ExecuteAsync(row);

    [RelayCommand]
    private Task OpenDailyAsync() => Shell.SwitchToAsync(Shell.DailyPage);

    [RelayCommand]
    private Task OpenToplistAsync() => Shell.SwitchToAsync(Shell.ToplistPage);

    [RelayCommand]
    private Task OpenPlaylistsAsync() => Shell.SwitchToAsync(Shell.PlaylistsPage);

    /// <summary>
    /// 登录态变化时「我的歌单」模块要跟着出现 / 消失，问候里的昵称也要换。
    /// 基类已经处理了登录门禁那几个属性，这里只补首页自己派生出来的。
    /// </summary>
    protected override void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        base.OnShellPropertyChanged(sender, e);

        switch (e.PropertyName)
        {
            case nameof(MainViewModel.IsLoggedIn):
                OnPropertyChanged(nameof(HasPlaylists));
                OnPropertyChanged(nameof(GreetingText));
                break;

            case nameof(MainViewModel.Nickname):
                OnPropertyChanged(nameof(GreetingText));
                break;
        }
    }
}
