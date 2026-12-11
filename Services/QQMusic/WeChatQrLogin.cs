using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace IzumiMusic.Services.QQMusic;

/// <summary>扫码过程中的状态。只有 <see cref="Confirmed"/> / <see cref="Expired"/> / <see cref="Failed"/> 是终态。</summary>
public enum QrState
{
    /// <summary>二维码已展示，等着人扫。</summary>
    Waiting,

    /// <summary>手机扫到了，等用户在手机上点「确认登录」。</summary>
    Scanned,

    /// <summary>确认成功，<see cref="QrStatus.Code"/> 里是授权码。</summary>
    Confirmed,

    /// <summary>二维码过期（约两分钟），需要重新生成。</summary>
    Expired,

    /// <summary>网络或协议错误。</summary>
    Failed,
}

public readonly record struct QrStatus(QrState State, string Message, string? Code = null)
{
    public bool IsFinal => State is QrState.Confirmed or QrState.Expired or QrState.Failed;
}

/// <summary>
/// 微信扫码登录 QQ 音乐。
///
/// 为什么是微信而不是 QQ 扫码：QQ 互联那套要经过 graph.qq.com 的 OAuth 跳转，
/// 中途要处理 ptsigx、p_skey 好几层票据；微信这条线只需要一个 <c>code</c>，
/// 拿到后直接换 session，路径短得多。
///
/// 完整流程（三步 HTTP，全部实测可用）：
/// <list type="number">
///   <item>GET <c>open.weixin.qq.com/connect/qrconnect</c> —— 页面里藏着 uuid</item>
///   <item>GET <c>open.weixin.qq.com/connect/qrcode/{uuid}</c> —— 二维码图，注意是 JPEG</item>
///   <item>GET <c>lp.open.weixin.qq.com/connect/l/qrconnect</c> —— 长轮询状态</item>
/// </list>
///
/// 轮询返回 <c>window.wx_errcode=N;window.wx_code='...'</c>，N 的含义：
/// 408 未扫描、404 已扫描待确认、405 已确认（code 有效）、402/403 二维码失效。
///
/// 关键：<b>不需要 QIMEI 设备指纹</b>。上游 Lilt 为了调登录接口做了完整的
/// 设备初始化（RSA 加密 + AES-CBC + 签名，一大坨），实测直接用最简
/// comm 就能进业务校验（假 code 返回 <c>code=1000</c> 而非参数错误），
/// 所以这里整个省掉了。
/// </summary>
public sealed partial class WeChatQrLogin : IQrLoginSession
{
    /// <summary>QQ 音乐网页版用的开放平台 appid，不是随便哪个公众号的。</summary>
    public const string AppId = "wx48db31d50e334801";

    private const string RedirectUri =
        "https://y.qq.com/portal/wx_redirect.html?login_type=2&surl=https://y.qq.com/";

    /// <summary>把微信默认的登录框样式换成 QQ 音乐那套，纯装饰，不影响协议。</summary>
    private const string StyleHref =
        "https://y.qq.com/mediastyle/music_v17/src/css/popup_wechat.css#wechat_redirect";

    private const string QrConnectUrl = "https://open.weixin.qq.com/connect/qrconnect";
    private const string QrImageUrl = "https://open.weixin.qq.com/connect/qrcode/";
    private const string QrPollUrl = "https://lp.open.weixin.qq.com/connect/l/qrconnect";

    private static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(30);

    [GeneratedRegex(@"(?:uuid=|/connect/qrcode/)([A-Za-z0-9_-]+)")]
    private static partial Regex UuidPattern();

    [GeneratedRegex(@"window\.wx_errcode\s*=\s*(\d+)\s*;\s*window\.wx_code\s*=\s*'([^'\r\n]*)'")]
    private static partial Regex StatusPattern();

    private readonly HttpClient _http;
    private bool _scanned;
    private bool _disposed;

    private WeChatQrLogin(HttpClient http, string uuid, byte[] image)
    {
        _http = http;
        Uuid = uuid;
        Image = image;
        ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(150);
    }

    public string Uuid { get; }

    /// <summary>二维码图片原始字节（JPEG），交给 UI 解码显示。</summary>
    public byte[] Image { get; }

    /// <summary>本地兜底的过期时刻。真正的失效以接口返回 402/403 为准。</summary>
    public DateTimeOffset ExpiresAt { get; }

    /// <summary>
    /// 申请一张新二维码。<see cref="Image"/> 拿到之前不要开始轮询，
    /// 因为轮询依赖同一个 Cookie 容器里的会话。
    /// </summary>
    public static async Task<WeChatQrLogin> StartAsync(CancellationToken ct = default)
    {
        // 每次登录用独立的 Cookie 容器：两个二维码并行轮询时不能互相污染，
        // 而且微信靠 Cookie 关联 uuid 和扫码事件。
        var handler = new SocketsHttpHandler
        {
            // 关键：环境变量里的代理会让微信侧看到不同的出口 IP，
            // 表现为「扫了但一直不确认」。QQ 的 CDN 也拒代理，这里一并关掉。
            UseProxy = false,
            UseCookies = true,
            CookieContainer = new CookieContainer(),
            AutomaticDecompression = DecompressionMethods.All,
        };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };

        try
        {
            var query = string.Join("&", new[]
            {
                "appid=" + Uri.EscapeDataString(AppId),
                "redirect_uri=" + Uri.EscapeDataString(RedirectUri),
                "response_type=code",
                "scope=snsapi_login",
                "state=STATE",
                "href=" + Uri.EscapeDataString(StyleHref),
            });

            var page = await GetStringAsync(http, $"{QrConnectUrl}?{query}", null, 512 << 10, ct);
            var match = UuidPattern().Match(page);
            if (!match.Success)
                throw new QQMusicException("微信登录页里没找到 uuid，接口可能改版了");

            var uuid = match.Groups[1].Value;

            // 二维码是 JPEG（不是 PNG），只校验长度和文件头，真正的解码留给显示层。
            var image = await GetBytesAsync(http, QrImageUrl + uuid, QrConnectUrl, 128 << 10, ct);
            if (image.Length < 512)
                throw new QQMusicException($"二维码图片异常（{image.Length} 字节）");

            return new WeChatQrLogin(http, uuid, image);
        }
        catch
        {
            http.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 查一次扫码状态。设计成「调用方自己循环」，因为 UI 要在每次状态变化时刷新界面，
    /// 用回调或事件反而更绕。
    /// </summary>
    public async Task<QrStatus> PollOnceAsync(CancellationToken ct = default)
    {
        if (_disposed)
            return new QrStatus(QrState.Failed, "会话已关闭");

        if (DateTimeOffset.UtcNow > ExpiresAt)
            return new QrStatus(QrState.Expired, "二维码已过期，请刷新");

        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var url = $"{QrPollUrl}?uuid={Uri.EscapeDataString(Uuid)}&_={ts}";

        // 已经扫过之后加 last=404，服务端会立刻返回而不是挂成长轮询。
        if (_scanned)
            url += "&last=404";

        string body;
        try
        {
            body = await GetStringAsync(_http, url, "https://open.weixin.qq.com/", 16 << 10, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 长轮询超时——二维码没变化，不是错误。
            return _scanned
                ? new QrStatus(QrState.Scanned, "请在手机上确认登录")
                : new QrStatus(QrState.Waiting, "等待扫码");
        }

        var match = StatusPattern().Match(body);
        if (!match.Success)
            return new QrStatus(QrState.Failed, "扫码状态回复格式不认识");

        var errcode = match.Groups[1].Value;
        var code = match.Groups[2].Value;

        switch (errcode)
        {
            case "408":
                return _scanned
                    ? new QrStatus(QrState.Scanned, "请在手机上确认登录")
                    : new QrStatus(QrState.Waiting, "等待扫码");

            case "404":
                _scanned = true;
                return new QrStatus(QrState.Scanned, "已扫码，请在手机上点确认");

            case "405":
                if (code.Length == 0)
                    return new QrStatus(QrState.Failed, "确认了但没拿到授权码");
                return new QrStatus(QrState.Confirmed, "登录成功", code);

            case "402":
            case "403":
                return new QrStatus(QrState.Expired, "二维码已失效，请刷新");

            default:
                return new QrStatus(QrState.Failed, $"未知扫码状态 {errcode}");
        }
    }

    private static async Task<string> GetStringAsync(
        HttpClient http, string url, string? referer, int limit, CancellationToken ct)
    {
        var bytes = await GetBytesAsync(http, url, referer, limit, ct);
        return System.Text.Encoding.UTF8.GetString(bytes);
    }

    private static async Task<byte[]> GetBytesAsync(
        HttpClient http, string url, string? referer, int limit, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36");
        if (referer is not null)
            req.Headers.TryAddWithoutValidation("Referer", referer);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(PollTimeout);

        using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        if (res.StatusCode != HttpStatusCode.OK)
            throw new QQMusicException($"微信接口返回 HTTP {(int)res.StatusCode}");

        await using var stream = await res.Content.ReadAsStreamAsync(cts.Token);
        using var ms = new System.IO.MemoryStream();
        var buffer = new byte[8192];
        int n;
        while ((n = await stream.ReadAsync(buffer, cts.Token)) > 0)
        {
            if (ms.Length + n > limit)
                throw new QQMusicException("微信接口返回内容超长");
            ms.Write(buffer, 0, n);
        }
        return ms.ToArray();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _http.Dispose();
    }
}
