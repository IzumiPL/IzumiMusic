using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IzumiMusic.Messaging;
using IzumiMusic.Models;
using IzumiMusic.Services;
using IzumiMusic.Services.QQMusic;
using IzumiMusic.Services.Runtime;

namespace IzumiMusic.ViewModels.Pages;

/// <summary>
/// 每日推荐：接口每天给 30 首，要登录。
///
/// 页面分两截：上面是一张「今天的日历」抬头（日期、星期、一句说明+ 封面），
/// 下面是曲目表。日期在 ViewModel 里算好，XAML 不碰 DateTime——
/// 这样切换语言 / 时间格式都不用改界面。
/// </summary>
public sealed partial class DailyPageViewModel : PageViewModel
{
    public DailyPageViewModel()
    {
        // 首页那张大卡要借这张封面，但不该认识日推页。
        // 首页发一条请求，这里取好之后写进 DailyHighlight，双方只看共享状态。
        AppMessage.Handle<DailyHighlightRequestMessage>(this, m => { _ = EnsureHeroCoverAsync(); });
    }

    public override MusicPage Kind => MusicPage.Daily;

    public override string Title => "每日推荐";

    public override string Subtitle => $"{DateTime.Now:M 月 d 日} · 每天 30 首";

    public override bool NeedsLogin => true;

    public override string GateText => "登录后每天在这里放 30 首为你挑的歌";

    // ---------------------------------------------------------------- 抬头

    /// <summary>日历块里的大号日期，固定两位，视觉上不会一天宽一天窄。</summary>
    public string DayNumber => DateTime.Now.Day.ToString("00");

    public string MonthText => $"{DateTime.Now.Month} 月";

    public string WeekdayText => DateTime.Now.DayOfWeek switch
    {
        DayOfWeek.Monday => "星期一",
        DayOfWeek.Tuesday => "星期二",
        DayOfWeek.Wednesday => "星期三",
        DayOfWeek.Thursday => "星期四",
        DayOfWeek.Friday => "星期五",
        DayOfWeek.Saturday => "星期六",
        _ => "星期日",
    };

    public string HeroKicker => "DAILY 30";

    public string HeroBlurb => Tracks.Count == 0
        ? "每天 6 点更新，30 首只属于今天"
        : $"{Tracks.Count} 首，根据你的音乐口味生成";

    /// <summary>星期 + 说明拼成一行：抬头就那么高，再单开一行按钮就顶出去了。</summary>
    public string HeroMeta => $"{WeekdayText} · {HeroBlurb}";

    /// <summary>抬头右侧的大封面：取当天第一首的封面。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHeroCover))]
    public partial Bitmap? HeroCover { get; set; }

    public bool HasHeroCover => HeroCover is not null;

    partial void OnHeroCoverChanged(Bitmap? value)
        => DailyHighlight.Current.Publish(value, Tracks.Count);

    // ---------------------------------------------------------------- 加载

    public override async Task LoadAsync(bool force = false)
    {
        if (Loaded && !force)
            return;

        EmptyText = "今天没有取到推荐，稍后再刷新";

        if (IsLoggedIn)
        {
            await LoadTracksAsync("正在准备今天的 30 首…", QQMusicClient.GetDailyAsync);
            await LoadHeroCoverAsync();
        }
        else
        {
            ShowGate("未登录：每日推荐需要账号");
        }
    }

    private async Task LoadHeroCoverAsync()
    {
        var url = Tracks.FirstOrDefault()?.Track.CoverUrl;
        HeroCover = await RemoteImage.LoadAsync(url, RemoteImage.HeroWidth);
    }

    /// <summary>
    /// 只保证抬头那张封面就位。
    ///
    /// 首页那张「每日推荐」大卡右侧用的就是这张图（今天第一首的封面），
    /// 但用户没点进日推页时它根本没人拉，卡片只能挂个音符。所以首页加载时
    /// 请这一页顺手把日推也读一遍：曲目表已经在就只补图，否则静默读一次
    /// （30 首也一起预取好，点进来立刻就有内容）。
    ///
    /// 这里刻意不走 <see cref="LoadAsync"/>：那是「用户在日推页点刷新」的入口，
    /// 会动页面状态、失败还会弹错误条——首页只是借一张封面，不该惊动用户。
    /// </summary>
    public async Task EnsureHeroCoverAsync(CancellationToken ct = default)
    {
        if (HeroCover is not null)
            return;

        try
        {
            if (Tracks.Count == 0)
            {
                // 日推要账号，未登录时首页那张卡本来也点不进去，别白发请求。
                if (!IsLoggedIn)
                    return;

                var tracks = await QQMusicClient.GetDailyAsync(ct);
                if (ct.IsCancellationRequested || tracks.Count == 0)
                    return;

                FillTracks(tracks);
                Status = $"已加载 {tracks.Count} 首";
                MarkLoaded();
            }

            var url = Tracks.FirstOrDefault()?.Track.CoverUrl;
            var bitmap = await RemoteImage.LoadAsync(url, RemoteImage.HeroWidth, ct);

            // 赋值之前再确认一次：等待期间可能已经切到另一天 / 被刷新取代。
            if (!ct.IsCancellationRequested && bitmap is not null)
                HeroCover = bitmap;
        }
        catch (OperationCanceledException)
        {
            // 切页 / 刷新的正常退出。
        }
        catch (Exception)
        {
            // 一张装饰性的封面，拉不到就留着音符，不该把首页整页拖进失败分支。
        }
    }

    protected override void OnTracksFilled()
    {
        OnPropertyChanged(nameof(HeroBlurb));
        OnPropertyChanged(nameof(HeroMeta));

        // 曲目换了，首页卡上的「挑了 N 首」也要跟着改。
        DailyHighlight.Current.Publish(HeroCover, Tracks.Count);
    }

    // ---------------------------------------------------------------- 动作

    /// <summary>「换一批」在有账号时等于重新拉一次日推；接口没刷新时结果不变，这是服务端的节奏。</summary>
    [RelayCommand]
    private Task RefreshDaily() => LoadAsync(force: true);

    /// <summary>没登录时抬头上的按钮改成登录入口。</summary>
    [RelayCommand]
    private void OpenLoginFromHero() => AppMessage.Send(new LoginRequestMessage());
}
