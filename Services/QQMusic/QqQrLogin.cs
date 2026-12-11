using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace IzumiMusic.Services.QQMusic;

/// <summary>
/// QQ 扫码登录。
///
/// QQ 音乐网页版的登录弹窗只有两种扫码：QQ 和微信。<see cref="WeChatQrLogin"/> 那条线
/// 只需一个 code，短得多；这一条要走 QQ 互联的老式 ptlogin2：
/// <list type="number">
///   <item>GET <c>xui.ptlogin2.qq.com/cgi-bin/xlogin</c> —— 种下 <c>pt_login_sig</c> 等会话 Cookie</item>
///   <item>GET <c>ssl.ptlogin2.qq.com/ptqrshow</c> —— 二维码 PNG，同时下发 <c>qrsig</c></item>
///   <item>GET <c>ssl.ptlogin2.qq.com/ptqrlogin</c> —— 轮询，<c>ptqrtoken = hash33(qrsig)</c></item>
///   <item>成功后拿到 <c>check_sig</c> 地址；跟过去会 302 到 <c>login_jump</c>，
///         同时把 <c>p_uin</c>/<c>p_skey</c>/<c>pt_oauth_token</c> 种在 <c>.graph.qq.com</c> 上</item>
///   <item>带这三张票据 <b>POST</b> <c>graph.qq.com/oauth2.0/authorize</c> 换 <c>code</c>，
///         再用 code 去 <c>QQConnectLogin.LoginServer/QQLogin</c> 换 musickey</item>
/// </list>
///
/// 几个反直觉的点，都是实测撞出来的：
/// <list type="bullet">
///   <item><b><c>from_ui=1</c> 不能省</b>。少了它服务端一律回 <c>7 提交参数错误</c>，
///         和「token 算错」的表现完全一样，很容易往错的方向查半天。</item>
///   <item><c>ptqrshow</c> 也要带 <c>u1</c>，且必须与轮询时的 <c>u1</c> 完全一致。</item>
///   <item><c>js_ver</c> 要填登录页里的 <c>ptui_version</c> 当前值，旧值会被风控挡成 403（空响应体）。</item>
///   <item>二维码是 <b>PNG</b>（微信那条是 JPEG，别记混）。</item>
///   <item><b><c>login_jump</c> 不会产生 code</b>。它只回一个 365 字节的空壳页，用
///         <c>postMessage("qclogin_success")</c> 通知父窗口「登录完了」。真正出码的是
///         父页面那次 <c>authorize</c>。</item>
///   <item><b><c>authorize</c> 必须是 POST，且带「续授权」四参数</b>
///         （<c>from_ptlogin</c>/<c>src</c>/<c>update_auth</c>/<c>openapi</c>）。
///         只带标准 OAuth 四参数时，无论票据多完整、<c>g_tk</c> 怎么换，graph 都只回
///         一张登录壳页（<c>isNeedLogin=true</c>）——这是这条链最容易卡死的地方。</item>
///   <item><b>不会有 <c>skey</c></b>。graph 这条链下发的是 <c>p_skey</c>，而且 check_sig
///         会主动删掉 <c>.qq.com</c> 上的同名票据。等 <c>skey</c> 等于永远等不到。</item>
///   <item><b>票据要按域存对</b>。二维码票据来自 <c>ssl.ptlogin2.qq.com</c>，
///         而 <c>check_sig</c> 在 <c>ptlogin2.qq.com</c>——域匹配少写「域名本身」，
///         去 check_sig 时一个 Cookie 都带不上，直接被弹回登录页。</item>
///   <item><b>换票只用这三张</b>。多带 <c>uin</c>/<c>pt2gguin</c> 之类会让 graph 认错会话，
///         浏览器那边同样只送 <c>p_uin</c>/<c>p_skey</c>/<c>pt_oauth_token</c>。</item>
/// </list>
/// </summary>
public sealed partial class QqQrLogin : IQrLoginSession
{
    /// <summary>QQ 音乐在 QQ 互联的 appid；换票时作为 strAppid 回填。</summary>
    public const string ClientId = "100497308";

    /// <summary>ptlogin2 的 aid，和上面的 appid 不是同一个数，别混用。</summary>
    private const string Aid = "716027609";

    private const string Daid = "383";

    /// <summary>登录页 <c>ptui_version</c> 的当前值。</summary>
    private const string JsVersion = "26100915";

    /// <summary>y.qq.com 的登录回调页，QQ(login_type=1) 与微信(login_type=2) 共用。</summary>
    private const string CallbackUrl =
        "https://y.qq.com/portal/wx_redirect.html?login_type=1&surl=https%3A%2F%2Fy.qq.com%2F";

    private const string XLoginUrl = "https://xui.ptlogin2.qq.com/cgi-bin/xlogin";
    private const string QrShowUrl = "https://ssl.ptlogin2.qq.com/ptqrshow";
    private const string QrPollUrl = "https://ssl.ptlogin2.qq.com/ptqrlogin";
    private const string Referer = "https://xui.ptlogin2.qq.com/";

    /// <summary>扫码链路都是浏览器上下文，UA 必须像个浏览器，否则会被当成脚本打回。</summary>
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36";

    /// <summary>跳转链最长的跳数。check_sig → login_jump → 回调 → 首页，正常 3~5 跳。</summary>
    private const int MaxHops = 12;

    /// <summary>
    /// ptlogin 成功后的落地地址（作为 xlogin 的 <c>s_url</c> 与轮询的 <c>u1</c>）。
    ///
    /// 必须是**不带参数**的裸地址。浏览器里那个 iframe 用的就是它；带上
    /// <c>response_type</c>/<c>client_id</c> 之后服务端会把它当成一次授权请求去处理，
    /// 反而落回「未登录」的壳页。真正的换票在 <see cref="FinishAsync"/> 里另走 <c>authorize</c>。
    /// </summary>
    private const string JumpUrl = "https://graph.qq.com/oauth2.0/login_jump";

    /// <summary>
    /// 换票口。<b>POST</b> 到这个地址才算「续授权」，GET 只会拿到登录壳页。
    /// </summary>
    private const string AuthorizeEndpoint = "https://graph.qq.com/oauth2.0/authorize";

    /// <summary>
    /// 换票用的回调地址，必须与 QQ 互联后台登记的一字不差。
    ///
    /// 注意这里的内层 <c>surl</c> 是**未编码**的写法：整串会作为表单值再被编码一次，
    /// 跟浏览器版 qlogin 脚本发的形态一致。用 <see cref="CallbackUrl"/> 那种预编码写法
    /// 就会变成双重编码，服务端按白名单比对时对不上。
    /// </summary>
    private const string AuthorizeRedirectUri =
        "https://y.qq.com/portal/wx_redirect.html?login_type=1&surl=https://y.qq.com/";

    /// <summary>
    /// 真正的换票入口。已授权过的账号直接 302 到 <c>redirect_uri?code=…</c>；
    /// 首次授权会落一张登录壳页（<c>Q.isNeedLogin = true</c>），那就是另一回事了。
    /// </summary>
    /// <summary>
    /// 构造一次授权请求。
    ///
    /// 除了 OAuth 的四个标准参数，还必须带两样东西，缺一样都会被当成未登录：
    /// <list type="bullet">
    ///   <item><c>g_tk</c> —— 由 <c>p_skey</c> 按 QQ 那套 5381 哈希算出来的 CSRF 令牌。
    ///         浏览器里它是页面 JS 现算的，所以抓包很容易漏掉，但服务端认它。</item>
    ///   <item><c>guid</c> —— 32 位十六进制的设备标识，随便给一个合法的即可。</item>
    /// </list>
    ///
    /// <paramref name="mobile"/> 为真时用 <c>display=mobile</c>：PC 版在「本会话未登录」
    /// 会落一张嵌 ptlogin iframe 的壳页，那个 iframe 我们跑不了；移动版是纯跳转，兜底更有效。
    /// </summary>
    private string BuildAuthorizeUrl(bool mobile, string? tkName)
    {
        var builder = new StringBuilder("https://graph.qq.com/oauth2.0/authorize?response_type=code")
            .Append("&client_id=").Append(ClientId)
            .Append("&redirect_uri=").Append(Uri.EscapeDataString(CallbackUrl))
            .Append("&state=izumi&scope=get_user_info")
            .Append(mobile ? "&display=mobile" : "&display=pc")
            .Append("&guid=").Append(RandomGuid());

        // <paramref name="tkName"/> 为 null 表示这次故意不带 g_tk：
        // 如果 graph 会校验它，那「算错」和「没带」是两种不同的失败，值得分开试。
        if (tkName is { Length: > 0 })
        {
            var tk = _jar.Get(tkName);
            if (tk.Length == 0)
                tk = _jar.Get("p_skey");
            if (tk.Length > 0)
                builder.Append("&g_tk=").Append(Gtk(tk));
        }

        return builder.ToString();
    }

    /// <summary>
    /// 从地址的 query 里取一个值。只用于取 <c>code</c>/<c>state</c> 这两个短参数，
    /// 犯不上为它引入 HttpUtility。
    /// </summary>
    private static string QueryValue(Uri uri, string key)
    {
        var query = uri.Query;
        if (query.Length <= 1)
            return "";

        foreach (var pair in query[1..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0)
                continue;

            if (string.Equals(pair[..eq], key, StringComparison.Ordinal))
                return Uri.UnescapeDataString(pair[(eq + 1)..]);
        }

        return "";
    }

    /// <summary>32 位十六进制的设备标识，QQ 那边叫 guid。</summary>
    private static string RandomGuid() =>
        Convert.ToHexString(Guid.NewGuid().ToByteArray());

    /// <summary>
    /// <c>g_tk</c>：QQ 那套 5381 起头的滚动哈希，取低 31 位。
    /// 浏览器里是 <c>hash += (hash &lt;&lt; 5) + charCode</c> 逐字累加，和这里等价。
    /// </summary>
    private static string Gtk(string pskey)
    {
        var hash = 5381;
        foreach (var ch in pskey)
            hash += (hash << 5) + ch;
        return (hash & 0x7FFFFFFF).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// <c>IZUMI_QR_DEBUG=1</c> 时把每一跳和每条 Set-Cookie 的**名字**打到 stdout。
    /// 扫码换票失败几乎都发生在 302 之间，界面只能给一句话，排查得靠这个。
    /// 只打名字不打值，票据本身不会外泄。
    /// </summary>
    private static readonly bool Trace =
        Environment.GetEnvironmentVariable("IZUMI_QR_DEBUG") is "1";

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// 两次轮询之间的间隔。QQ 这个接口是短轮询——每次都立刻回结果，
    /// 不像微信会挂成长连接，所以不加节流会把接口打成压力测试。
    /// </summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(1200);

    /// <summary><c>ptuiCB('66','0','','0','二维码未失效。', '')</c></summary>
    [GeneratedRegex(@"ptuiCB\((.*)\)", RegexOptions.Singleline)]
    private static partial Regex PtuiCbPattern();

    [GeneratedRegex(@"[?&]code=([0-9A-Za-z]{8,})")]
    private static partial Regex CodePattern();

    /// <summary>授权页自己声明的登录态：<c>Q.isNeedLogin = true</c> 就是「没登录」。</summary>
    [GeneratedRegex(@"Q\.isNeedLogin\s*=\s*(true|false)", RegexOptions.IgnoreCase)]
    private static partial Regex NeedLoginPattern();

    /// <summary>脚本跳转：<c>location.href = "…"</c> / <c>location.replace("…")</c>。</summary>
    [GeneratedRegex(
        @"(?:window\.)?location(?:\.href)?\s*(?:=|\.replace\s*\(|\.assign\s*\()\s*[""']([^""']+)[""']",
        RegexOptions.IgnoreCase)]
    private static partial Regex ScriptRedirectPattern();

    /// <summary><c>&lt;meta http-equiv="refresh" content="0;url=…"&gt;</c></summary>
    [GeneratedRegex(
        @"<meta[^>]+http-equiv\s*=\s*[""']?refresh[""']?[^>]*content\s*=\s*[""'][^""']*url=([^""'>\s]+)",
        RegexOptions.IgnoreCase)]
    private static partial Regex MetaRedirectPattern();

    private readonly HttpClient _http;
    private readonly CookieJar _jar;
    private bool _disposed;

    private QqQrLogin(
        HttpClient http, CookieJar jar, string qrsig, byte[] image, string u1, string xloginUrl)
    {
        _http = http;
        _jar = jar;
        QrSig = qrsig;
        Image = image;
        U1 = u1;
        _xloginUrl = xloginUrl;
        ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(120);
    }

    /// <summary>qrsig，轮询时据此算 ptqrtoken。</summary>
    public string QrSig { get; }

    /// <summary>二维码图片原始字节（PNG）。</summary>
    public byte[] Image { get; }

    public DateTimeOffset ExpiresAt { get; }

    private string U1 { get; }

    /// <summary>
    /// 这一轮用的完整登录页地址。
    ///
    /// <c>check_sig</c> 是浏览器从这张页面上导航过去的，Referer 自然是完整地址而不是裸域名。
    /// 有实现因为 Referer 只给到根路径而被判成非法会话，成本极低，照抄浏览器即可。
    /// </summary>
    private readonly string _xloginUrl;

    /// <summary>
    /// 申请一张新二维码。
    ///
    /// 必须先走 <c>xlogin</c>：<c>ptqrshow</c> 会校验同一会话里的 <c>pt_login_sig</c>，
    /// 单独请求拿到的 qrsig 在轮询时只会得到「提交参数错误」。
    /// </summary>
    public static async Task<QqQrLogin> StartAsync(CancellationToken ct = default)
    {
        QrLog.Begin("QQ 扫码登录");

        var http = CreateClient();
        var jar = new CookieJar();

        try
        {
            var u1 = Uri.EscapeDataString(JumpUrl);

            var xlogin = string.Join("&", new[]
            {
                "appid=" + Aid,
                "daid=" + Daid,
                "style=33",
                "hide_title_bar=1",
                "hide_border=1",
                "target=self",
                "s_url=" + u1,
                "pt_3rd_aid=" + ClientId,
            });

            var xloginUrl = $"{XLoginUrl}?{xlogin}";
            await FetchAsync(http, jar, xloginUrl, null, 512 << 10, ct);

            var show = string.Join("&", new[]
            {
                "appid=" + Aid,
                "e=2", "l=M", "s=3", "d=72", "v=4",
                "t=" + Random.Shared.NextDouble().ToString("F6"),
                "daid=" + Daid,
                "pt_3rd_aid=" + ClientId,
                "u1=" + u1,
            });

            var shown = await FetchAsync(
                http, jar, $"{QrShowUrl}?{show}", Referer, 128 << 10, ct);
            var image = shown.Body;

            // 顺序不能反：qrsig 由 ptqrshow 下发，不是 xlogin。
            var qrsig = jar.Get("qrsig");
            if (qrsig.Length == 0)
                throw new QQMusicException("QQ 登录页没有下发 qrsig，接口可能改版了");

            if (image.Length < 256 || image[0] != 0x89 || image[1] != 0x50)
                throw new QQMusicException($"二维码图片异常（{image.Length} 字节）");

            return new QqQrLogin(http, jar, qrsig, image, u1, xloginUrl);
        }
        catch
        {
            http.Dispose();
            throw;
        }
    }

    /// <summary>查一次扫码状态。</summary>
    public async Task<QrStatus> PollOnceAsync(CancellationToken ct = default)
    {
        if (_disposed)
            return new QrStatus(QrState.Failed, "会话已关闭");

        var query = string.Join("&", new[]
        {
            "u1=" + U1,
            "ptqrtoken=" + Hash33(QrSig),
            "ptredirect=0", "h=1", "t=1", "g=1",
            // 关键：少了 from_ui 一律回「提交参数错误」。
            "from_ui=1",
            "ptlang=2052",
            "action=0-0-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            "js_ver=" + JsVersion,
            "js_type=1",
            "login_sig=" + Uri.EscapeDataString(_jar.Get("pt_login_sig")),
            "pt_uistyle=40",
            "has_onekey=1",
            "aid=" + Aid,
            "daid=" + Daid,
            "pt_3rd_aid=" + ClientId,
        });

        byte[] raw;
        try
        {
            var polled = await FetchAsync(_http, _jar, $"{QrPollUrl}?{query}", Referer, 16 << 10, ct);
            raw = polled.Body;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new QrStatus(QrState.Waiting, "等待扫码");
        }

        var match = PtuiCbPattern().Match(Encoding.UTF8.GetString(raw));
        if (!match.Success)
            return new QrStatus(QrState.Failed, "扫码状态回复格式不认识");

        var fields = SplitPtuiCb(match.Groups[1].Value);
        var code = Field(fields, 0);
        var payload = Field(fields, 2);
        var message = Field(fields, 4);

        switch (code)
        {
            case "66":
                await Task.Delay(PollInterval, ct);
                return new QrStatus(QrState.Waiting, "等待扫码");

            case "67":
                await Task.Delay(PollInterval, ct);
                return new QrStatus(QrState.Scanned, "已扫码，请在手机上点确认");

            case "65":
                return new QrStatus(QrState.Expired, "二维码已过期，请刷新");

            case "0":
                // 少数版本会把 & 写成 &amp;，不还原的话 s_url 会变成一坨垃圾。
                return await FinishAsync(WebUtility.HtmlDecode(payload), ct);

            default:
                return new QrStatus(QrState.Failed,
                    message.Length > 0 ? $"扫码失败：{message}（{code}）" : $"未知扫码状态 {code}");
        }
    }

    /// <summary>
    /// 确认之后换授权码。
    ///
    /// 三步，次序与浏览器里那条 iframe 链完全一致：
    /// <list type="number">
    ///   <item><c>check_sig</c>：302 到 <c>login_jump</c>，同时把 <c>p_uin</c>/<c>p_skey</c>/
    ///         <c>pt_oauth_token</c> 种在 <c>.graph.qq.com</c> 上。这三张就是下一跳的全部凭证；
    ///         <c>skey</c> 从头到尾都不会有——graph 这条链下发的是 <c>p_skey</c>，别再等它。</item>
    ///   <item>带这三张票据 <b>POST</b> <c>oauth2.0/authorize</c>，并附上
    ///         <c>from_ptlogin</c>/<c>src</c>/<c>update_auth</c>/<c>openapi</c>。
    ///         这几个参数就是「已经在 ptlogin 确认过了，直接把码给我」的暗号。</item>
    ///   <item>成功即 302 到 <c>redirect_uri?code=…&amp;state=…</c>，从 Location 里取码。</item>
    /// </list>
    /// </summary>
    private async Task<QrStatus> FinishAsync(string checkSigUrl, CancellationToken ct)
    {
        if (checkSigUrl.Length == 0)
            return new QrStatus(QrState.Failed, "确认了但服务端没给跳转地址");

        // 1) check_sig → login_jump。ptsigx 自带会话，不需要额外带 Cookie。
        var chain = await TryFollowAsync(checkSigUrl, _xloginUrl, ct);
        if (chain is not null && CodeFrom(chain) is { } fromChain)
            return new QrStatus(QrState.Confirmed, "登录成功", fromChain);

        QrLog.Write($"票据：{_jar.Describe()}", trail: true);

        // 2) 从 ptlogin 直接续上授权，这是主路径。
        if (await AuthorizeFromPtloginAsync(ct) is { } granted)
            return new QrStatus(QrState.Confirmed, "登录成功", granted);

        // 3) 兜底：普通 GET 一次，把落点页面存下来，失败时能照着真实页面写提交。
        var fallback = await TryFollowAsync(
            BuildAuthorizeUrl(false, "p_skey"), CallbackUrl, ct, forward: true);
        if (fallback is not null)
        {
            if (CodeFrom(fallback) is { } fromGet)
                return new QrStatus(QrState.Confirmed, "登录成功", fromGet);
            DumpGraphPage(fallback, "fallback-get");
        }

        return new QrStatus(QrState.Failed, DescribeGap(fallback ?? chain));
    }

    /// <summary>
    /// 用 check_sig 种下的三张票据直接要授权码。
    ///
    /// 关键在请求体里那四个「续授权」参数——浏览器版 qlogin 脚本在用户已经在手机上
    /// 确认过时才会带上它们：
    /// <list type="bullet">
    ///   <item><c>from_ptlogin=1</c> —— 这次授权是从 ptlogin 登录直接续过来的。</item>
    ///   <item><c>src=1</c> 与 <c>update_auth=1</c> —— 走「更新授权」分支，即沿用上次的
    ///         授权结果，不再弹同意页。</item>
    ///   <item><c>openapi=1010_1030</c> —— 声明要用的开放接口集合。</item>
    /// </list>
    ///
    /// 只带标准 OAuth 四参数时 graph 一律回登录壳页（<c>isNeedLogin=true</c>）——
    /// 这正是之前无论怎么换 <c>g_tk</c> 都换不到码的原因：问题不在票据，在这次请求的语义。
    ///
    /// Cookie 只送这三张：多带 <c>uin</c>/<c>pt2gguin</c> 之类反而会让 graph 认错会话。
    /// </summary>
    private async Task<string?> AuthorizeFromPtloginAsync(CancellationToken ct)
    {
        var uin = _jar.Get("p_uin");
        var pskey = _jar.Get("p_skey");
        var token = _jar.Get("pt_oauth_token");

        if (uin.Length == 0 || pskey.Length == 0 || token.Length == 0)
        {
            QrLog.Write(
                $"缺票据：p_uin={uin.Length > 0} p_skey={pskey.Length > 0} pt_oauth_token={token.Length > 0}");
            return null;
        }

        var state = Guid.NewGuid().ToString("N");

        var form = new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = ClientId,
            ["redirect_uri"] = AuthorizeRedirectUri,
            ["scope"] = "get_user_info,get_app_friends",
            ["state"] = state,
            ["switch"] = "",
            ["from_ptlogin"] = "1",
            ["src"] = "1",
            ["update_auth"] = "1",
            ["openapi"] = "1010_1030",
            ["g_tk"] = Gtk(pskey),
            ["auth_time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                .ToString(CultureInfo.InvariantCulture),
            ["ui"] = Guid.NewGuid().ToString(),
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, AuthorizeEndpoint)
        {
            Content = new FormUrlEncodedContent(form),
        };
        req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        req.Headers.TryAddWithoutValidation("Referer", JumpUrl);
        req.Headers.TryAddWithoutValidation(
            "Cookie", $"p_uin={uin}; p_skey={pskey}; pt_oauth_token={token}");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(RequestTimeout);

        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        var location = res.Headers.Location;
        var where = location is null
            ? ""
            : location.IsAbsoluteUri
                ? location.GetLeftPart(UriPartial.Path)
                : location.ToString();
        QrLog.Write($"POST authorize → {(int)res.StatusCode} {where}");

        if (location is null
            || res.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.MovedPermanently
                or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect
                or HttpStatusCode.PermanentRedirect))
            return null;

        var landed = location.IsAbsoluteUri
            ? location
            : new Uri(new Uri(AuthorizeEndpoint), location);

        var code = QueryValue(landed, "code");
        if (code.Length == 0)
        {
            QrLog.Write($"302 没带 code（{landed.Host}{landed.AbsolutePath}）");
            return null;
        }

        // state 是自己生成的，回来对不上就说明这码不是这次的，宁可重试也别拿错的去换票。
        var echoed = QueryValue(landed, "state");
        if (echoed.Length > 0 && !string.Equals(echoed, state, StringComparison.Ordinal))
        {
            QrLog.Write("state 与本次请求不符，丢弃这个 code");
            return null;
        }

        return code;
    }

    /// <summary>跟一次跳转，失败返回 null 而不是把异常往上抛——换票是多策略的，单条失败不该中断。</summary>
    private async Task<FetchResult?> TryFollowAsync(
        string url, string? referer, CancellationToken ct,
        bool forward = false, string? skeyAlias = null, string? uinOverride = null)
    {
        try
        {
            return await FetchAsync(
                _http, _jar, url, referer, 512 << 10, ct, forward, skeyAlias, uinOverride);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or QQMusicException)
        {
            QrLog.Write($"   放弃：{ex.GetType().Name} {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 把 graph 的落地页存一份。
    ///
    /// 授权页按登录态渲染不同内容，而且两种状态的模板体积可以完全一致（实测都是 9420 字节），
    /// 光看大小和关键词分不出来。留原文才能确定到底是「未登录」还是「停在同意页」。
    /// </summary>
    private static void DumpGraphPage(FetchResult result, string tag)
    {
        if (result.Body.Length < 512)
            return;

        var html = Encoding.UTF8.GetString(result.Body);
        if (!html.Contains("isNeedLogin", StringComparison.OrdinalIgnoreCase))
            return;

        QrLog.DumpPage(tag, result.FinalUrl, html);
    }

    /// <summary>
    /// 页面里生效的 <c>isNeedLogin</c>。
    ///
    /// 同一页会出现两次赋值（服务端把两种状态的脚本都写上了，后一次生效），
    /// 所以必须取**最后一次**——取第一次会永远读成 false，把「未登录」看成「已登录」。
    /// </summary>
    private static string LoginFlag(string html)
    {
        var last = "";
        foreach (Match m in NeedLoginPattern().Matches(html))
            last = m.Groups[1].Value;
        return last;
    }

    /// <summary>从一次请求的完整跳转链里找 code：先看每一跳，再看响应体。</summary>
    private static string? CodeFrom(FetchResult result)
    {
        foreach (var hop in result.Hops)
        {
            if (TryExtractCode(hop) is { } code)
                return code;
        }
        return result.Body.Length > 0
            ? TryExtractCode(Encoding.UTF8.GetString(result.Body))
            : null;
    }

    /// <summary>
    /// 把「差在哪一步」写成一句人能看懂的话。
    ///
    /// 这一步值得细写：扫码链路的失败几乎都发生在 302 之间，用户能看到的只有一个
    /// 模糊的「没换到授权码」。所以直接把落点、手里有哪些票据、以及授权页自报的登录态
    /// 都摊开写。
    /// </summary>
    private string DescribeGap(FetchResult? result)
    {
        var landing = result is not null && Uri.TryCreate(result.FinalUrl, UriKind.Absolute, out var uri)
            ? uri.Host
            : "未知地址";

        var creds = _jar.Describe();
        var html = result is null ? "" : Encoding.UTF8.GetString(result.Body);
        var needLogin = string.Equals(LoginFlag(html), "true", StringComparison.OrdinalIgnoreCase);

        var hint = landing switch
        {
            "xui.ptlogin2.qq.com" or "ptlogin2.qq.com" or "ssl.ptlogin2.qq.com" =>
                "被弹回 ptlogin 登录页：check_sig 那条链没认出这次会话"
                + "（票据没带过去，或二维码已经过期）。刷新二维码重试一次。",
            "graph.qq.com" when needLogin =>
                "graph 把换票请求当成普通 OAuth 请求，回了登录壳页（isNeedLogin=true）："
                + "多半是续授权参数没带上，或 p_uin/p_skey/pt_oauth_token 没送到。"
                + "看下面链路里有没有「POST authorize → 302」。",
            "graph.qq.com" =>
                "停在 QQ 互联，但授权页不是未登录状态——授权码可能在跳转中被消耗了，重试一次。",
            _ when creds == "无" =>
                "整条链没有拿到任何票据，说明 ptlogin 侧没有真正登录成功。",
            _ =>
                "回调地址里没有 code，可能是应用回调白名单变更。",
        };

        var trail = QrLog.Summary();
        return $"登录成功但没换到授权码（落点 {landing}，票据 {creds}）。{hint}"
            + (trail.Length > 0 ? $"链路：{Shorten(trail, 420)}。" : "");
    }

    private static string Shorten(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    private static string? TryExtractCode(string text)
    {
        var match = CodePattern().Match(text);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            // 与微信一致：环境里的代理会改变出口 IP，登录侧会判定异常。
            UseProxy = false,
            // Cookie 全部自己管：见 CookieJar 的注释，容器会丢 QQ 的老式 Set-Cookie，
            // 也没法把票据跨域送到 graph.qq.com。
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            // 手动跟随：需要知道最后一跳落在了哪个地址上。
            AllowAutoRedirect = false,
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
    }

    /// <summary>一次跟随重定向的完整结果。<see cref="Hops"/> 是关键：code 可能出现在中间某一跳。</summary>
    private sealed record FetchResult(byte[] Body, string FinalUrl, IReadOnlyList<string> Hops);

    /// <summary>跟随重定向直到拿到 200。</summary>
    private static Task<FetchResult> FetchAsync(
        HttpClient http, CookieJar jar, string url, string? referer, int limit, CancellationToken ct,
        bool forwardCookies = false, string? skeyAlias = null, string? uinOverride = null) =>
        SendAndFollowAsync(
            http, jar, url, HttpMethod.Get, null, referer, limit, ct, forwardCookies, skeyAlias, uinOverride);

    /// <summary>
    /// 手动跟随重定向。用 <c>AllowAutoRedirect = false</c> 是为了拿到完整跳转链——
    /// code 只在 wx_redirect 那一跳出现，自动重定向会把它抹掉。
    ///
    /// 除了 302，还会跟两种「软跳转」：<c>&lt;meta refresh&gt;</c> 和
    /// <c>location.href = "…"</c>。QQ 的链上偶尔用脚本转场，只看 302 会停在中间页。
    /// </summary>
    private static async Task<FetchResult> SendAndFollowAsync(
        HttpClient http, CookieJar jar, string url, HttpMethod method, HttpContent? content,
        string? referer, int limit, CancellationToken ct, bool forwardCookies,
        string? skeyAlias = null, string? uinOverride = null)
    {
        var hops = new List<string> { url };
        var current = url;
        var verb = method;
        var body = content;

        for (var hop = 0; hop < MaxHops; hop++)
        {
            var at = new Uri(current);

            using var req = new HttpRequestMessage(verb, current) { Content = body };
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
            req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
            if (referer is not null)
                req.Headers.TryAddWithoutValidation("Referer", referer);

            var cookieHeader = jar.Build(at, forwardCookies, skeyAlias, uinOverride);
            if (cookieHeader.Length > 0)
                req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(RequestTimeout);

            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            jar.Absorb(res);

            var location = res.Headers.Location;
            QrLog.Write(
                $"{verb.Method} {at.Host}{at.AbsolutePath}{ParamNames(at)}"
                + $" → {(int)res.StatusCode}"
                + (location is null ? "" : $" → {Brief(BriefUri(at, location))}"),
                trail: true);

            if (res.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect
                or HttpStatusCode.PermanentRedirect)
            {
                if (location is null)
                    throw new QQMusicException("重定向缺少 Location");

                current = BriefUri(at, location);
                if (hops.Count < MaxHops)
                    hops.Add(current);

                // 跳转一律退化成 GET，且丢掉 body（302 之后重发 POST 会被服务端拒）。
                verb = HttpMethod.Get;
                body = null;
                continue;
            }

            if (res.StatusCode != HttpStatusCode.OK)
                throw new QQMusicException($"QQ 登录接口返回 HTTP {(int)res.StatusCode}");

            await using var stream = await res.Content.ReadAsStreamAsync(cts.Token);
            using var ms = new System.IO.MemoryStream();
            var buffer = new byte[8192];
            int n;
            while ((n = await stream.ReadAsync(buffer, cts.Token)) > 0)
            {
                if (ms.Length + n > limit)
                    throw new QQMusicException("QQ 登录接口返回内容超长");
                ms.Write(buffer, 0, n);
            }

            var payload = ms.ToArray();
            QrLog.Write($"   body {payload.Length} 字节 {Markers(payload)}");

            // 脚本 / meta 转场：只在「很小、且以 < 开头的 HTML」上找。
            // 限额是关键——正常页面里也有 <c>location.href</c> 字样（比如授权页的内联脚本），
            // 无差别跟随会跑到无关地址上，把真正的落点信息冲掉。
            if (payload.Length is > 0 and < 4096
                && payload[0] == (byte)'<'
                && FindSoftRedirect(Encoding.UTF8.GetString(payload)) is { } next
                && !string.Equals(next, current, StringComparison.Ordinal))
            {
                current = new Uri(at, next).ToString();
                if (hops.Count < MaxHops)
                    hops.Add(current);
                verb = HttpMethod.Get;
                body = null;
                continue;
            }

            return new FetchResult(payload, current, hops);
        }

        throw new QQMusicException("重定向次数过多");
    }

    private static string? FindSoftRedirect(string html)
    {
        var meta = MetaRedirectPattern().Match(html);
        if (meta.Success)
            return WebUtility.HtmlDecode(meta.Groups[1].Value);

        var script = ScriptRedirectPattern().Match(html);
        return script.Success ? WebUtility.HtmlDecode(script.Groups[1].Value) : null;
    }

    /// <summary>把 <c>Location</c>（可能是相对地址）解析成绝对地址。</summary>
    private static string BriefUri(Uri baseUri, Uri location) =>
        location.IsAbsoluteUri ? location.ToString() : new Uri(baseUri, location).ToString();

    /// <summary>只留主机 + 路径 + 参数名，去掉参数值——值里常有长票据，日志会没法读。</summary>
    private static string Brief(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? uri.Host + uri.AbsolutePath + ParamNames(uri)
            : url;

    /// <summary>
    /// query 里有哪些参数名（不带值）。诊断时靠它认地址：
    /// 有 <c>ptsigx</c> 的是 check_sig，有 <c>code</c> 的是回调页。
    /// </summary>
    private static string ParamNames(Uri uri)
    {
        if (uri.Query.Length <= 1)
            return "";

        var names = uri.Query[1..]
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p =>
            {
                var eq = p.IndexOf('=');
                return eq > 0 ? p[..eq] : p;
            })
            .Where(k => k.Length > 0)
            .Take(16)
            .ToArray();

        return names.Length == 0 ? "" : "?[" + string.Join(",", names) + "]";
    }

    /// <summary>响应体里的关键标记，用来判断落到了什么页面上。</summary>
    private static string Markers(byte[] payload)
    {
        if (payload.Length == 0)
            return "（空）";

        var text = Encoding.UTF8.GetString(payload);
        var bits = new List<string>(4);

        if (PtuiCbPattern().Match(text) is { Success: true } m)
        {
            var fields = SplitPtuiCb(m.Groups[1].Value);
            bits.Add($"ptuiCB({Field(fields, 0)})");
        }

        var flag = LoginFlag(text);
        if (flag.Length > 0)
            bits.Add($"isNeedLogin={flag}");

        if (text.Contains("<form", StringComparison.OrdinalIgnoreCase))
            bits.Add("含form");

        if (CodePattern().IsMatch(text))
            bits.Add("含code");

        return bits.Count == 0 ? "" : string.Join(" ", bits);
    }

    /// <summary>
    /// 手写的小 Cookie 罐。
    ///
    /// 不用 <see cref="CookieContainer"/> 有两个理由：
    /// <list type="number">
    ///   <item>QQ 的 <c>Set-Cookie</c> 是十几年前的老式写法（缺 SameSite、Domain 不带前导点），
    ///         容器会把其中一部分整条丢掉——<c>skey</c> 就是这么丢的；</item>
    ///   <item>换票要跨域：graph.qq.com 判断登录态要看的 <c>uin</c>/<c>skey</c>/<c>p_skey</c>
    ///         是 ptlogin2 那条链下发的，交给容器做域匹配就永远发不过去。</item>
    /// </list>
    /// 自己记一份 (域名, 路径, 名字) → 值，需要的时候按需拼头，两个问题一起解决。
    /// </summary>
    private sealed class CookieJar
    {
        /// <summary>允许跨域带过去的名字。换票时 graph.qq.com 要看到的就是这些。</summary>
        private static readonly HashSet<string> Forwardable = new(StringComparer.OrdinalIgnoreCase)
        {
            "uin", "p_uin", "skey", "p_skey", "ptui_loginuin", "pt2gguin", "pt4_token",
        };

        /// <summary>
        /// 没有 <c>Domain</c> 时把票据挂在哪个域上。
        ///
        /// 这一步是整条链最容易翻车的地方：二维码票据是 <c>ssl.ptlogin2.qq.com</c> 下发的，
        /// 而 <c>check_sig</c> 在 <c>ptlogin2.qq.com</c>（没有 <c>ssl.</c>）。若按请求域存，
        /// 去 check_sig 时一个 Cookie 都带不上 → 会话认不到 → 直接弹回登录页，
        /// <c>uin</c>/<c>skey</c> 也就永远拿不到。QQ 的 Cookie 本来就在 <c>qq.com</c> 全域生效，
        /// 所以这里按已知的可注册域归一。
        /// </summary>
        private static string RootDomain(string host)
        {
            foreach (var suffix in KnownSuffixes)
            {
                if (host.Equals(suffix, StringComparison.OrdinalIgnoreCase)
                    || host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase))
                    return "." + suffix;
            }

            return "." + host;
        }

        /// <summary>长的写前面，<c>weixin.qq.com</c> 必须先于 <c>qq.com</c> 匹配。</summary>
        private static readonly string[] KnownSuffixes =
        {
            "weixin.qq.com", "qq.com",
        };

        private readonly List<Item> _items = new();

        private sealed class Item
        {
            public string Name = "";
            public string Value = "";
            public string Domain = "";
            public string Path = "/";
        }

        /// <summary>任意域下取一个非空值。同名以先出现者为准，够用。</summary>
        public string Get(string name)
        {
            foreach (var item in _items)
            {
                if (item.Value.Length > 0
                    && string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase))
                    return item.Value;
            }
            return "";
        }

        /// <summary>
        /// 补齐 <c>uin</c> / <c>ptui_loginuin</c>。
        ///
        /// 新版 ptlogin 有时只下发 <c>p_uin</c> 和 <c>pt2gguin</c>，不带 <c>uin</c>；
        /// 而 <c>graph.qq.com</c> 判断「当前是哪个号」看的就是 <c>uin</c>，缺了它
        /// 一律按未登录处理（于是把你送回登录页）。两处格式一致，直接平移即可。
        /// </summary>
        public void EnsureIdentity()
        {
            if (Get("uin").Length > 0)
                return;

            var uin = Get("p_uin");
            if (uin.Length == 0)
                uin = Get("pt2gguin");
            if (uin.Length == 0)
                uin = Get("ptui_loginuin");
            if (uin.Length == 0)
                return;

            Set("uin", uin, ".qq.com", "/");
            if (Get("ptui_loginuin").Length == 0)
                Set("ptui_loginuin", uin, ".qq.com", "/");
        }

        /// <summary>诊断用：列出手里有哪些名字。只报名字，不报值。</summary>
        public string Describe()
        {
            var names = _items
                .Where(i => i.Value.Length > 0)
                .Select(i => i.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            return names.Count == 0 ? "无" : string.Join("/", names);
        }

        public void Set(string name, string value, string domain, string path)
        {
            path = path.Length == 0 ? "/" : path;

            foreach (var item in _items)
            {
                if (!string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(item.Domain, domain, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(item.Path, path, StringComparison.Ordinal))
                    continue;

                item.Value = value;   // 空值就是删除，避免留下过期票据。
                return;
            }

            if (value.Length == 0)
                return;

            _items.Add(new Item { Name = name, Value = value, Domain = domain, Path = path });
        }

        /// <summary>
        /// 拼 <c>Cookie</c> 头。<paramref name="forward"/> 为真时把
        /// <see cref="Forwardable"/> 里的名字也带上——不管它原来的域。
        ///
        /// <paramref name="skeyAlias"/> 是给「手里只有 p_skey、没有 skey」的情况用的：
        /// 部分版本 graph 只认 <c>skey</c>，拿 <c>p_skey</c> 顶上去比直接放弃强。
        /// </summary>
        public string Build(
            Uri target, bool forward, string? skeyAlias = null, string? uinOverride = null)
        {
            var best = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in _items)
            {
                if (item.Value.Length == 0 || !PathMatches(item.Path, target.AbsolutePath))
                    continue;

                var local = DomainMatches(item.Domain, target.Host);
                if (!local && !(forward && Forwardable.Contains(item.Name)))
                    continue;

                if (best.TryGetValue(item.Name, out var prev))
                {
                    var prevLocal = DomainMatches(prev.Domain, target.Host);
                    if (prevLocal && !local)
                        continue;                                        // 本域永远压过转发的
                    if (prevLocal == local && prev.Domain.Length >= item.Domain.Length)
                        continue;                                        // 同层取更具体的域
                }

                best[item.Name] = item;
            }

            if (skeyAlias is { Length: > 0 } && !best.ContainsKey("skey"))
                best["skey"] = new Item { Name = "skey", Value = skeyAlias, Domain = ".qq.com" };

            if (uinOverride is { Length: > 0 })
                best["uin"] = new Item { Name = "uin", Value = uinOverride, Domain = ".qq.com" };

            return string.Join("; ", best.Values
                .OrderByDescending(i => i.Path.Length)
                .Select(i => i.Name + "=" + i.Value));
        }

        public void Absorb(HttpResponseMessage res)
        {
            if (!res.Headers.TryGetValues("Set-Cookie", out var values))
                return;

            var origin = res.RequestMessage?.RequestUri;
            if (origin is null)
                return;

            foreach (var raw in values)
                AbsorbOne(raw, origin);
        }

        private void AbsorbOne(string raw, Uri origin)
        {
            var parts = raw.Split(';');
            var pair = parts[0];
            var eq = pair.IndexOf('=');
            if (eq <= 0)
                return;

            var name = pair[..eq].Trim();
            var value = pair[(eq + 1)..].Trim();
            if (name.Length == 0)
                return;

            var domain = RootDomain(origin.Host);
            var path = "/";
            var expired = false;

            for (var i = 1; i < parts.Length; i++)
            {
                var part = parts[i].Trim();
                if (part.Length == 0)
                    continue;

                var eq2 = part.IndexOf('=');
                var key = eq2 > 0 ? part[..eq2].Trim().ToLowerInvariant() : part.ToLowerInvariant();
                var val = eq2 > 0 ? part[(eq2 + 1)..].Trim() : "";

                switch (key)
                {
                    // 照抄服务端给的域，哪怕没带前导点。QQ 写的是 domain=qq.com，
                    // 若退化成 origin.Host（ptlogin2.qq.com），票据就只对登录域生效。
                    case "domain" when val.Length > 0:
                        domain = val.StartsWith('.') ? val : "." + val;
                        break;

                    case "path" when val.Length > 0:
                        path = val;
                        break;

                    case "max-age":
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var secs)
                            && secs <= 0)
                            expired = true;
                        break;

                    case "expires":
                        if (DateTimeOffset.TryParse(val, CultureInfo.InvariantCulture,
                                DateTimeStyles.None, out var when)
                            && when <= DateTimeOffset.UtcNow)
                            expired = true;
                        break;
                }
            }

            QrLog.Write($"   set-cookie {name}{(expired ? "（删除）" : "")} @ {domain}{path}");
            if (Trace)
                Console.WriteLine($"[qr]   set-cookie {name} @ {domain}{path}");

            Set(name, expired ? "" : value, domain, path);
        }

        private static bool DomainMatches(string domain, string host)
        {
            if (domain.Length == 0)
                return false;

            if (domain[0] == '.')
                return host.EndsWith(domain, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(host, domain[1..], StringComparison.OrdinalIgnoreCase);

            return string.Equals(host, domain, StringComparison.OrdinalIgnoreCase);
        }

        private static bool PathMatches(string path, string target)
        {
            if (path is "" or "/")
                return true;
            return target.StartsWith(path, StringComparison.Ordinal);
        }
    }

    private static List<string> SplitPtuiCb(string inner)
    {
        var list = new List<string>();
        var buf = new StringBuilder();
        var quote = '\0';

        foreach (var ch in inner)
        {
            if (quote != '\0')
            {
                if (ch == quote)
                    quote = '\0';
                else
                    buf.Append(ch);
                continue;
            }

            if (ch is '\'' or '"')
            {
                quote = ch;
                continue;
            }

            if (ch == ',')
            {
                list.Add(buf.ToString().Trim());
                buf.Clear();
                continue;
            }

            buf.Append(ch);
        }

        list.Add(buf.ToString().Trim());
        return list;
    }

    private static string Field(List<string> fields, int index) =>
        index < fields.Count ? fields[index] : "";

    /// <summary>
    /// JS 里的 hash33：<c>e += (e &lt;&lt; 5) + charCode</c>，最后取低 31 位。
    /// C# 的 int 运算同样按 32 位回绕，低 31 位与 JS 一致，所以不需要额外模拟。
    /// </summary>
    private static string Hash33(string s)
    {
        var e = 0;
        foreach (var ch in s)
            e += (e << 5) + ch;
        return (e & 0x7FFFFFFF).ToString();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _http.Dispose();
    }
}
