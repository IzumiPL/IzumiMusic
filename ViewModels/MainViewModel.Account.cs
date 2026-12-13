using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IzumiMusic.Messaging;
using IzumiMusic.Services;
using IzumiMusic.Services.QQMusic;
using IzumiMusic.Services.Runtime;
using IzumiMusic.ViewModels.Pages;

namespace IzumiMusic.ViewModels;

/// <summary>账号、会员状态、扫码登录。</summary>
public partial class MainViewModel
{
    /// <summary>登录面板是否展开。</summary>
    [ObservableProperty]
    public partial bool IsLoginOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAddPlaylist))]
    [NotifyPropertyChangedFor(nameof(SelectedPlaylist))]
    public partial bool IsLoggedIn { get; set; }

    /// <summary>左下角显示的名字：登录后是昵称，未登录时是引导文案。</summary>
    [ObservableProperty]
    public partial string Nickname { get; set; } = "未登录";

    /// <summary>昵称下面那行小字：QQ 号或会员等级。</summary>
    [ObservableProperty]
    public partial string AccountSubtitle { get; set; } = "登录后可听会员曲";

    /// <summary>头像旁的会员角标，非会员为空串（界面据此隐藏）。</summary>
    [ObservableProperty]
    public partial string MembershipTag { get; set; } = "";

    [ObservableProperty]
    public partial bool IsVip { get; set; }

    /// <summary>账号头像。拿不到时界面用首字母圆形占位。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAvatarImage))]
    public partial Bitmap? AvatarImage { get; set; }

    public bool HasAvatarImage => AvatarImage is not null;

    /// <summary>无头像时的占位文字：昵称首字。</summary>
    [ObservableProperty]
    public partial string AvatarInitial { get; set; } = "?";

    /// <summary>补昵称只针对「这一轮登录」试一次，失败后不跟着每次 ApplyAccount 重来。</summary>
    private string _profileTriedUin = "";

    /// <summary>
    /// 把当前登录态同步到界面。侧栏用户卡片、设置页都读这几个属性，
    /// 所以登录、退出、后台刷新会员状态之后都要调一次。
    /// </summary>
    private void ApplyAccount()
    {
        IsLoggedIn = QQMusicClient.IsLoggedIn;

        if (!IsLoggedIn)
        {
            Nickname = "未登录";
            AccountSubtitle = "登录后可听会员曲";
            MembershipTag = "";
            IsVip = false;
            AvatarImage = null;
            AvatarInitial = "游";
            _profileTriedUin = "";
            AccountState.Current.Apply(false, "未登录", "登录后可听会员曲", "", false, "游");
            return;
        }

        var s = QQMusicClient.Account!;

        // 昵称一律用 QQ 音乐里的用户名。手动粘 Cookie 登录时换票那一步没走，
        // 会话里只有 uin，昵称是空的——这里先给个中性占位，
        // 真正的用户名由 EnsureProfileAsync 在后台补上（不摆「QQ 1234567」）。
        var name = s.Nickname.Length > 0 ? s.Nickname : "听歌的你";
        Nickname = name;
        AvatarInitial = name[..1].ToUpperInvariant();

        IsVip = s.Membership is "green" or "super";
        MembershipTag = s.Membership switch
        {
            "super" => "超级会员",
            "green" => "绿钻",
            _ => "",
        };

        // 会员等级已经由角标显示，副标题只说明是哪种登录方式；
        // 以前这里写「QQ 号」，在昵称没补上时会连着主标题一起变成「QQ + 号码」。
        AccountSubtitle = s.LoginType == 1 ? "微信登录" : "QQ 登录";

        _ = LoadAvatarAsync(s);
        EnsureProfileAsync(s);

        // 页面只认这份共享状态，不读外壳的属性。
        AccountState.Current.Apply(true, Nickname, AccountSubtitle, MembershipTag, IsVip, AvatarInitial);
    }

    /// <summary>
    /// 补昵称 / 头像：每个账号只试一次，成功就落盘，下次启动直接读回来。
    /// </summary>
    private void EnsureProfileAsync(AccountSession s)
    {
        if (s.Nickname.Length > 0 || _profileTriedUin == s.Uin)
            return;

        _profileTriedUin = s.Uin;
        _ = LoadProfileAsync(s);
    }

    private async Task LoadProfileAsync(AccountSession s)
    {
        try
        {
            var profile = await QQMusicClient.QueryProfileAsync();
            if (profile is not { } p || QQMusicClient.Account is not { } current || current.Uin != s.Uin)
                return;

            // 只填缺的那几项：扫码登录换来的昵称是官方回包给的，别拿主页接口覆盖。
            if (s.Nickname.Length == 0 && p.Nickname.Length > 0)
                s.Nickname = p.Nickname;
            if (s.AvatarUrl.Length == 0 && p.AvatarUrl.Length > 0)
                s.AvatarUrl = p.AvatarUrl;

            // 落盘：下次启动不必再查一遍，离线也能显示对的名字。
            QQMusicClient.SetAccount(s);
            ApplyAccount();
        }
        catch (Exception)
        {
            // 断网 / 凭证过期：保持占位，用户还能正常听歌。
        }
    }

    /// <summary>
    /// 拉账号头像。扫码换票时接口通常带 logo，没有就按 QQ 号猜一个：
    /// <c>qlogo.cn</c> 对任意 QQ 号都能出图，微信登录则只能靠接口返回。
    /// </summary>
    private async Task LoadAvatarAsync(AccountSession s)
    {
        var url = s.AvatarUrl;
        if (url.Length == 0 && s.LoginType == 2)
            url = $"https://q1.qlogo.cn/g?b=qq&nk={s.Uin}&s=140";

        if (url.Length == 0)
        {
            AvatarImage = null;
            return;
        }

        var bitmap = await RemoteImage.LoadAsync(url, RemoteImage.AvatarWidth);

        // 下载期间可能已经退出或换了账号，别把旧头像盖上去。
        if (QQMusicClient.Account?.Uin == s.Uin)
            AvatarImage = bitmap;
    }

    /// <summary>后台确认会员状态；失败就沿用本地记住的，不打扰用户。</summary>
    private async Task RefreshAccountAsync()
    {
        try
        {
            var info = await QQMusicClient.QueryAccountAsync();
            if (info is null || QQMusicClient.Account is not { } s)
                return;

            s.Membership = info.Membership;
            QQMusicClient.SetAccount(s);
            ApplyAccount();
        }
        catch (Exception)
        {
            // 断网 / 凭证过期都走这里，界面上显示本地记住的等级即可。
        }
    }

    // ---------------------------------------------------------------- 扫码登录

    /// <summary>
    /// 扫码渠道。QQ 音乐网页版的登录弹窗只有 QQ 和微信两种，这里一一对应。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsQqScanTab))]
    [NotifyPropertyChangedFor(nameof(IsWeChatScanTab))]
    public partial QrProvider Provider { get; set; } = QrProvider.Qq;

    public bool IsQqScanTab => Provider == QrProvider.Qq;

    public bool IsWeChatScanTab => Provider == QrProvider.WeChat;

    /// <summary>二维码下面那行说明，只补有效期与失效后的动作。</summary>
    public string QrTip => "两分钟内有效，过期后点「刷新二维码」。";

    [ObservableProperty]
    public partial Bitmap? QrImage { get; set; }

    /// <summary>二维码下方的状态文案：等待扫码 / 已扫码请确认 / 已过期…</summary>
    [ObservableProperty]
    public partial string QrStatusText { get; set; } = "";

    [ObservableProperty]
    public partial bool IsQrLoading { get; set; }

    /// <summary>二维码失效或出错时出现「刷新」按钮。</summary>
    [ObservableProperty]
    public partial bool QrNeedsRefresh { get; set; }

    private CancellationTokenSource? _qrCts;

    [RelayCommand]
    private void UseQqScan()
    {
        Provider = QrProvider.Qq;
        if (IsLoginOpen)
            StartQrCommand.Execute(null);
    }

    [RelayCommand]
    private void UseWeChatScan()
    {
        Provider = QrProvider.WeChat;
        if (IsLoginOpen)
            StartQrCommand.Execute(null);
    }

    /// <summary>
    /// 申请一张二维码并开始轮询。
    ///
    /// 两种渠道的节奏不一样：微信是长轮询（没扫码时服务端挂近半分钟才回），
    /// QQ 是短轮询（每次立刻回 66）。所以循环里不能统一加 sleep，
    /// 由各自的 PollOnceAsync 决定什么时候返回。
    /// </summary>
    [RelayCommand]
    private async Task StartQrAsync()
    {
        StopQr();

        var cts = new CancellationTokenSource();
        _qrCts = cts;

        // 渠道在申请时定下来：轮询途中切标签页也不能换，否则救不回这张二维码。
        var provider = Provider;

        IsQrLoading = true;
        QrNeedsRefresh = false;
        QrImage = null;
        QrStatusText = "正在申请二维码…";

        IQrLoginSession? qr = null;
        try
        {
            qr = provider == QrProvider.Qq
                ? await QqQrLogin.StartAsync(cts.Token)
                : await WeChatQrLogin.StartAsync(cts.Token);
            if (cts.Token.IsCancellationRequested)
                return;

            QrImage = new Bitmap(new System.IO.MemoryStream(qr.Image));
            QrStatusText = provider == QrProvider.Qq ? "用手机 QQ「扫一扫」扫描二维码" : "用微信「扫一扫」扫描二维码";
            IsQrLoading = false;

            await PollQrAsync(qr, provider, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // 关面板或切标签页时的正常退出。
        }
        catch (Exception ex)
        {
            QrStatusText = $"二维码申请失败：{ex.Message}";
            QrNeedsRefresh = true;
        }
        finally
        {
            IsQrLoading = false;
            qr?.Dispose();
        }
    }

    private async Task PollQrAsync(IQrLoginSession qr, QrProvider provider, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var status = await qr.PollOnceAsync(ct);

            switch (status.State)
            {
                case QrState.Waiting:
                    QrStatusText = "等待扫码…";
                    break;

                case QrState.Scanned:
                    QrStatusText = status.Message;
                    break;

                case QrState.Confirmed when status.Code is { Length: > 0 } code:
                    QrStatusText = "已确认，正在换取登录态…";
                    await CompleteQrLoginAsync(code, provider);
                    return;

                case QrState.Confirmed:
                    QrStatusText = "确认了但没拿到授权码";
                    QrNeedsRefresh = true;
                    return;

                case QrState.Expired:
                    QrStatusText = "二维码已过期";
                    QrNeedsRefresh = true;
                    return;

                default:
                    QrStatusText = status.Message;
                    QrNeedsRefresh = true;
                    return;
            }
        }
    }

    private async Task CompleteQrLoginAsync(string code, QrProvider provider)
    {
        var previous = QQMusicClient.Account;
        AccountSession session;
        AccountInfo? info;

        // try 只包 "换票 + 会员查询" 这一段: 这里失败才是真没登进去.
        // 后面拉歌单 / 建心形索引是登录后的补数据, 断网失败顶多这一屏空着,
        // 不该把已经生效的凭证退回匿名.
        try
        {
            session = provider == QrProvider.Qq
                ? await QQMusicClient.LoginByQqCodeAsync(code)
                : await QQMusicClient.LoginByWeChatCodeAsync(code);

            // 先只写内存，等会员查询成功才落盘：换票失败不至于把能用的凭证覆盖掉。
            QQMusicClient.SetAccount(session, persist: false);
            info = await QQMusicClient.QueryAccountAsync();
            session.Membership = info?.Membership ?? "unknown";
            QQMusicClient.SetAccount(session);
        }
        catch (Exception ex)
        {
            QQMusicClient.SetAccount(previous, persist: false);
            ApplyAccount();
            QrStatusText = $"登录失败：{ex.Message}";

            // 界面上已经显示了，但 stdout 也留一份：--login-panel 模式下这是唯一的排查线索。
            Console.WriteLine($"[扫码登录] 失败：{ex.Message}");
            QrNeedsRefresh = true;
            return;
        }

        ApplyAccount();
        QrStatusText = "登录成功";

        // 登录窗是个真弹窗(MainWindow 里那层 ActionDialog), 不是绑在 IsLoginOpen 上的面板.
        // 只把 IsLoginOpen 置 false 谁也不会去关它: 窗口那边只认 DialogCloseRequestMessage,
        // 所以必须走 CloseLogin: 停轮询 + 复位状态 + 让窗口收摊.
        // 这一步要放在下面那串预取之前, 否则弹窗得等歌单拉完才消失.
        CloseLogin();

        // 换票回包里带了昵称，提示条就别再报 QQ 号了。
        var who = session.Nickname.Length > 0 ? session.Nickname : session.Uin;
        Console.WriteLine($"[扫码登录] 成功：{who}（{session.Uin} / {session.Membership}）");
        InfoBarService.Success(info?.Membership switch
        {
            "super" => $"已登录 {who}：超级会员，会员曲与无损都能播",
            "green" => $"已登录 {who}：绿钻，会员曲可播",
            "free" => $"已登录 {who}：普通用户，会员曲仍无权限",
            _ => $"已登录 {who}：会员状态未知，试着播一首看看",
        });

        // 登录后这三个地方都该有内容了：歌单先预取，心形索引重建，当前页重拉。
        try
        {
            PageCatalog.Current.InvalidateAll();

            await PageOf<PlaylistsPageViewModel>().PrefetchAsync();
            await EnsureLikedIndexAsync();

            if (PageCatalog.Current.CurrentPage is { NeedsLogin: true } current)
                await PageCatalog.Current.ActivateAsync(current.Kind, force: true);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[扫码登录] 已登录，但登录后的数据预取失败：{ex.Message}");
        }
    }

    private void StopQr()
    {
        // 只取消不释放：正在跑的轮询会在自己的 finally 里 Dispose 掉 HttpClient，
        // 这里提前释放会让它撞上 ObjectDisposedException。
        _qrCts?.Cancel();
        _qrCts = null;
    }

    [RelayCommand]
    private void OpenLogin()
    {
        IsLoginOpen = true;

        // 窗口不在 ViewModel 手里：发一条消息，由主窗口去开面板。
        AppMessage.OpenDialog(DialogKind.Login);

        // 打开面板直接出二维码，少一次点击。
        StartQrCommand.Execute(null);
    }

    [RelayCommand]
    private void CloseLogin()
    {
        StopQr();
        IsLoginOpen = false;

        // 自检脚本会把状态改回来，窗口那边也要跟着收起来。
        AppMessage.CloseDialog(DialogKind.Login);
    }

    [RelayCommand]
    private async Task LogoutAsync()
    {
        StopQr();
        QQMusicClient.SetAccount(null);
        ApplyAccount();

        IsLoginOpen = false;
        PlaylistCatalog.Current.Clear();
        LikedCatalog.Current.Clear();
        RefreshLikedFlags();

        PageCatalog.Current.InvalidateAll();

        InfoBarService.Success("已退出登录，回到匿名试听");

        if (PageCatalog.Current.CurrentPage is { NeedsLogin: true } current)
            await PageCatalog.Current.ActivateAsync(current.Kind, force: true);
    }
}
