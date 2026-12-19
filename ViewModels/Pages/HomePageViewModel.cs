using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lunote.Messaging;
using Lunote.Models;
using Lunote.Services.QQMusic;
using Lunote.Services.Runtime;

namespace Lunote.ViewModels.Pages;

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
/// 按账号推荐的 '听xxx的也在听' 单曲模块也在首页: 登录后异步拉取, 不阻塞歌单主内容,
/// 9 首一页 (3 列 x 3 行), 悬停在推荐区域上才露出翻页按钮.
/// 电台横幅搬走了: 想一直听去电台页.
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

    /// <summary>'也在听' 每页 3 列 x 3 行.</summary>
    private const int AlsoListeningPageSize = 9;

    /// <summary>'也在听' 的全部曲目 (接口一次给 36 首左右, 按页切出 9 首显示).</summary>
    private readonly List<TrackRow> _alsoListening = [];

    private CancellationTokenSource? _alsoListeningCts;

    /// <summary>当前这份 '也在听' 属于哪个账号 (uin, 未登录为空串). 用来忽略同一账号的资料刷新.</summary>
    private string _alsoListeningAccount = "";

    private int _alsoListeningPage;

    public HomePageViewModel()
    {
        foreach (var (name, topId) in _chartEntries)
        {
            var entry = QQMusicClient.Toplists.FirstOrDefault(t => t.Id == topId)
                        ?? new ToplistEntry(topId, name, "巅峰榜");
            Charts.Add(new ChartCard(entry, Charts.Count));
        }

        Playlists.CollectionChanged += OnPlaylistsChanged;

        // 日推页取回封面 / 首数之后，这张卡上的图与文案要跟着换。
        DailyHighlight.Current.Changed += (_, _) =>
        {
            OnPropertyChanged(nameof(DailyMeta));
            OnPropertyChanged(nameof(HeroCover));
            OnPropertyChanged(nameof(HasHeroCover));
        };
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
            return IsLoggedIn && AccountState.Current.Nickname is { Length: > 0 } nick and not "未登录"
                ? $"{word}，{nick}"
                : word;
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
    public string DailyMeta => DailyHighlight.Current.TrackCount > 0
        ? $"今天为你挑了 {DailyHighlight.Current.TrackCount} 首"
        : "每天 6 点更新，30 首只属于今天";

    /// <summary>日推卡右侧的图 = 日推第一首的专辑封面。由日推页取好之后放到共享状态里。</summary>
    public Bitmap? HeroCover => DailyHighlight.Current.Cover;

    public bool HasHeroCover => HeroCover is not null;

    // ---------------------------------------------------------------- 模块

    /// <summary>今日为你推荐：推荐流里的歌单。</summary>
    public ObservableCollection<DiscoverCard> ForYou { get; } = [];

    public bool HasForYou => ForYou.Count > 0;

    /// <summary>精选歌单：歌单广场。</summary>
    public ObservableCollection<DiscoverCard> Discover { get; } = [];

    public bool HasDiscover => Discover.Count > 0;

    // ---------------------------------------------------------------- 听 xxx 的也在听

    /// <summary>当前页的 9 首 '也在听'. 整份数据在 <see cref="_alsoListening"/> 里按页切片.</summary>
    public ObservableCollection<TrackRow> AlsoListeningItems { get; } = [];

    [ObservableProperty]
    public partial string AlsoListeningTitle { get; set; } = "";

    public bool HasAlsoListening => AlsoListeningItems.Count > 0;

    public bool CanAlsoListeningPrev => _alsoListeningPage > 0;

    public bool CanAlsoListeningNext => (_alsoListeningPage + 1) * AlsoListeningPageSize < _alsoListening.Count;

    /// <summary>排行榜卡片（热歌 / 新歌 / 飙升 / 流行指数）。</summary>
    public ObservableCollection<ChartCard> Charts { get; } = [];

    // ---------------------------------------------------------------- 闲置释放

    /// <summary>首页的数据都在两段卡片里，曲目表永远是空的，所以判断要按卡片来。</summary>
    protected override bool HasCachedData => Loaded || ForYou.Count > 0 || Discover.Count > 0 || _alsoListening.Count > 0;

    /// <summary>
    /// 闲置释放：两段歌单卡片连同它们的封面一起扔掉（每张卡一张 300px 的图，
    /// 一屏二十来张），下次切回来重新挑一批。榜单卡片是写死的渐变，留着不占内存。
    /// </summary>
    protected override void ReleasePageData()
    {
        ForYou.Clear();
        Discover.Clear();

        _alsoListeningCts?.Cancel();
        _alsoListeningCts = null;
        ResetAlsoListening();

        OnPropertyChanged(nameof(HasForYou));
        OnPropertyChanged(nameof(HasDiscover));
        OnPropertyChanged(nameof(IsEmptyVisible));
    }

    // ---------------------------------------------------------------- 我的歌单模块

    public bool HasPlaylists => IsLoggedIn && Playlists.Count > 0;

    [ObservableProperty]
    public partial Vector OffSet { get; set; }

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

        // 单曲推荐单独异步拉: 它要重试抽 '听xxx' 模块, 可能比歌单慢, 不阻塞首屏.
        StartAlsoListeningLoad();

        var start = _playlistStart;
        var feedPage = _feedPage;

        try
        {
            // 推荐流 + 两段歌单广场并发：三件事互不依赖，串起来会把首屏拖到三四秒。
            var forYou = QQMusicClient.GetRecommendedPlaylistsAsync(feedPage, cts.Token);
            var featured = QQMusicClient.GetDiscoverPlaylistsAsync(PlaylistTake, cts.Token, start);

            // 每日推荐卡右侧那张图是「今天第一首」的封面：日推页没被打开过就没人拉，
            // 卡片只能挂音符。请日推页顺手把它补上（顺带把 30 首预取好）。
            var daily = WaitDailyHighlightAsync(cts.Token);
            AppMessage.Send(new DailyHighlightRequestMessage());

            await Task.WhenAll(forYou, featured);

            // 封面是装饰，不值得为它把首屏拖住：给 1.5 秒，慢就先渲染歌单，
            // 图到位后共享状态会发通知，卡片上的音符就换成封面。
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
    /// 等日推页把封面准备好。已经有图就直接完成；还没有就挂一次通知，
    /// 超时也照常放行——首页不该为一张装饰图卡住。
    /// </summary>
    private static Task WaitDailyHighlightAsync(CancellationToken ct)
    {
        if (DailyHighlight.Current.Cover is not null)
            return Task.CompletedTask;

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnChanged(object? sender, EventArgs e)
        {
            if (DailyHighlight.Current.Cover is null)
                return;

            DailyHighlight.Current.Changed -= OnChanged;
            tcs.TrySetResult();
        }

        DailyHighlight.Current.Changed += OnChanged;

        // 取消时把订阅摘掉，别留一个永远不会完成的闭包挂在长命服务上。
        ct.Register(() =>
        {
            DailyHighlight.Current.Changed -= OnChanged;
            tcs.TrySetResult();
        });

        return tcs.Task;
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
        OnPropertyChanged(nameof(HeroCover));
        OnPropertyChanged(nameof(HasHeroCover));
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

    // ---------------------------------------------------------------- 听 xxx 的也在听

    /// <summary>开始 / 重新拉取 '也在听'; 不 await, 拉回来自己通知界面.</summary>
    private void StartAlsoListeningLoad()
    {
        _alsoListeningAccount = IsLoggedIn ? QQMusicClient.Account?.Uin ?? "" : "";
        _alsoListeningCts?.Cancel();
        var cts = new CancellationTokenSource();
        _alsoListeningCts = cts;
        _ = LoadAlsoListeningAsync(cts);
    }

    private async Task LoadAlsoListeningAsync(CancellationTokenSource cts)
    {
        var ct = cts.Token;
        try
        {
            if (!IsLoggedIn)
            {
                ResetAlsoListening();
                return;
            }

            var result = await QQMusicClient.GetAlsoListeningAsync(ct);
            if (ct.IsCancellationRequested)
                return;

            if (result is null || result.Tracks.Count == 0)
            {
                ResetAlsoListening();
                return;
            }

            _alsoListening.Clear();
            foreach (var track in result.Tracks)
            {
                _alsoListening.Add(new TrackRow(_alsoListening.Count + 1, track, ct)
                {
                    IsLiked = LikedCatalog.Current.IsLiked(track.Mid),
                });
            }

            _alsoListeningPage = 0;
            AlsoListeningTitle = BuildAlsoListeningTitle(result.Seed);
            MarkAlsoListeningNowPlaying();
            ShowAlsoListeningPage();
        }
        catch (OperationCanceledException)
        {
            // 刷新 / 切账号 / 闲置释放的取消, 新的一轮会接管显示.
        }
        catch (Exception)
        {
            // 推荐只是首页的一个模块: 拉不到就把这块收起来, 不影响歌单主内容.
            ResetAlsoListening();
        }
        finally
        {
            if (ReferenceEquals(_alsoListeningCts, cts))
                _alsoListeningCts = null;
        }
    }

    private static string BuildAlsoListeningTitle(string seed)
    {
        if (seed.Length > 0)
            return $"听「{seed}」的也在听";

        var snapshot = PlaybackSnapshot.Current;
        if (snapshot.Track is not null && snapshot.Title.Length > 0)
            return $"听「{snapshot.Title}」的也在听";

        return "你可能也在听";
    }

    private void ShowAlsoListeningPage()
    {
        AlsoListeningItems.Clear();
        var start = _alsoListeningPage * AlsoListeningPageSize;
        var end = Math.Min(start + AlsoListeningPageSize, _alsoListening.Count);
        for (var i = start; i < end; i++)
            AlsoListeningItems.Add(_alsoListening[i]);

        RaiseAlsoListeningChanged();
    }

    private void ResetAlsoListening()
    {
        _alsoListening.Clear();
        AlsoListeningItems.Clear();
        _alsoListeningPage = 0;
        AlsoListeningTitle = "";
        RaiseAlsoListeningChanged();
    }

    private void RaiseAlsoListeningChanged()
    {
        OnPropertyChanged(nameof(HasAlsoListening));
        OnPropertyChanged(nameof(CanAlsoListeningPrev));
        OnPropertyChanged(nameof(CanAlsoListeningNext));
    }

    /// <summary>'也在听' 的行不在 Tracks 里, 当前播放高亮得自己标.</summary>
    private void MarkAlsoListeningNowPlaying()
    {
        var snapshot = PlaybackSnapshot.Current;
        var key = snapshot.NowPlayingKey;
        foreach (var row in _alsoListening)
        {
            var isCurrent = key.Length > 0 && row.Track.Key == key;
            row.IsCurrent = isCurrent;
            row.IsPlayingNow = isCurrent && snapshot.IsPlaying;
        }
    }

    protected override void OnPlaybackChanged()
    {
        base.OnPlaybackChanged();
        MarkAlsoListeningNowPlaying();
    }

    [RelayCommand]
    private void PreviousAlsoListeningPage()
    {
        if (!CanAlsoListeningPrev)
            return;

        _alsoListeningPage--;
        ShowAlsoListeningPage();
    }

    [RelayCommand]
    private void NextAlsoListeningPage()
    {
        if (!CanAlsoListeningNext)
            return;

        _alsoListeningPage++;
        ShowAlsoListeningPage();
    }

    /// <summary>点一首: 队列换成整份 '也在听', 从点的这首开始放.</summary>
    [RelayCommand]
    private void PlayAlsoListening(TrackRow? row)
    {
        if (row is not null && _alsoListening.Count > 0)
            AppMessage.PlayList(_alsoListening, row);
    }

    [RelayCommand]
    private void PlayAllAlsoListening()
    {
        if (_alsoListening.Count > 0)
            AppMessage.PlayList(_alsoListening);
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
    private void OpenDiscover(DiscoverCard? card)
    {
        if (card is null)
            return;

        // 首数要进去读完才知道，先按 0 摆着，读完由歌单页补上真实数字。
        var brief = new PlaylistBrief(card.DissId, card.Name, 0, card.CoverUrl, IsFavorite: false);
        AppMessage.Send(new OpenRecommendedPlaylistMessage(brief));
    }

    /// <summary>点榜单卡片：切到排行榜页并选中这张榜。</summary>
    [RelayCommand]
    private void OpenChart(ChartCard? card)
    {
        if (card is null)
            return;

        AppMessage.Navigate(MusicPage.Toplist, force: true);
        AppMessage.Send(new ToplistSelectRequestMessage(card.Entry.Id));
    }

    /// <summary>点「我的歌单」卡片：切到歌单页并读这个歌单。</summary>
    [RelayCommand]
    private void OpenPlaylist(PlaylistRow? row)
    {
        if (row is not null)
            AppMessage.Send(new PlaylistSelectedMessage(row));
    }

    [RelayCommand]
    private void OpenDaily() => AppMessage.Navigate(MusicPage.Daily);

    [RelayCommand]
    private void OpenToplist() => AppMessage.Navigate(MusicPage.Toplist);

    [RelayCommand]
    private void OpenPlaylists() => AppMessage.Navigate(MusicPage.Playlists);

    /// <summary>
    /// 登录态变化时「我的歌单」模块要跟着出现 / 消失，问候里的昵称也要换。
    /// 基类已经处理了登录门禁那几个属性，这里只补首页自己派生出来的。
    /// </summary>
    protected override void OnAccountChanged()
    {
        base.OnAccountChanged();

        OnPropertyChanged(nameof(HasPlaylists));
        OnPropertyChanged(nameof(GreetingText));

        // '也在听' 按当前账号推荐: 只有账号真的变了 (登录 / 退出 / 换号) 才清掉重拉.
        // 启动后的 RefreshAccountAsync / LoadProfileAsync 会给同一账号再 ApplyAccount 几次,
        // 不比较 uin 的话会把首屏刚发出的模块请求取消掉, 结果第一次进首页这块一直不加载.
        var account = IsLoggedIn ? QQMusicClient.Account?.Uin ?? "" : "";
        if (string.Equals(account, _alsoListeningAccount, StringComparison.Ordinal))
            return;

        _alsoListeningAccount = account;
        _alsoListeningCts?.Cancel();
        _alsoListeningCts = null;
        ResetAlsoListening();
        if (account.Length > 0 && Loaded)
            StartAlsoListeningLoad();
    }
}
