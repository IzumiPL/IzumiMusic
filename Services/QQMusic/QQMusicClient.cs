using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using IzumiMusic.Models;

namespace IzumiMusic.Services.QQMusic;

/// <summary>
/// QQ 音乐最小客户端：musicu.fcg 的 JSON-RPC 信封 + 搜索 + 歌曲详情 + 播放地址。
///
/// 匿名也能拿到一部分免费曲；登录后以账号身份请求，
/// 会员曲同样能拿到 purl，并且解锁 320k / 无损音质。
/// </summary>
public sealed partial class QQMusicClient
{
    private const string RpcUrl = "https://u.y.qq.com/cgi-bin/musicu.fcg";

    /// <summary>
    /// musicu.fcg 的信封名。多数模块用 <c>req_0</c>，登录类模块（如
    /// <c>QQConnectLogin.LoginServer</c>）用的是不带序号的 <c>req</c>。两者服务端都认，
    /// 但回包会照着请求里的名字回，所以读的时候必须用同一个名字。
    /// </summary>
    private const string Envelope = "req_0";

    /// <summary>官方客户端标识，接口按它决定返回结构。</summary>
    private const string MobileUserAgent = "QQMusic 14090008(android 10)";

    /// <summary>
    /// 当前登录的账号；null 表示匿名。
    ///
    /// 放在静态字段上是因为整条链路（搜索、vkey、会员查询）都要读它，
    /// 而它们都是静态方法。写入请走 <see cref="SetAccount"/>，这样会顺带落盘。
    /// </summary>
    public static AccountSession? Account { get; private set; }

    public static bool IsLoggedIn => Account is { IsValid: true };

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    })
    {
        Timeout = TimeSpan.FromSeconds(25),
    };

    // ---------------------------------------------------------------- 账号

    /// <summary>
    /// 切换账号。<paramref name="persist"/> 为 true 时写入本地凭证文件。
    ///
    /// 登录流程是「先只放内存 → 校验 → 成功才落盘」，
    /// 这样粘错 Cookie 不会污染已经存好的凭证。
    /// </summary>
    public static void SetAccount(AccountSession? account, bool persist = true)
    {
        Account = account is { IsValid: true } ? account : null;
        if (!persist)
            return;

        if (Account is null)
            CredentialStore.Clear();
        else
            CredentialStore.Save(Account);
    }

    /// <summary>
    /// 启动时恢复上次的登录状态。
    /// <c>IZUMI_ANON=1</c> 可以跳过，用来验证「未登录时免费曲能不能播」这条链路。
    /// </summary>
    public static void RestoreAccount()
    {
        if (Environment.GetEnvironmentVariable("IZUMI_ANON") == "1")
            return;

        Account = CredentialStore.Load();
    }

    /// <summary>
    /// 带身份的 comm 信封。
    ///
    /// 未登录时用 <c>{ct:24, cv:0}</c> 就能过，但登录态必须把
    /// <c>qq</c>、<c>authst</c>、<c>tmeLoginType</c> 三个都带上——
    /// 少 <c>authst</c> 接口会静默按匿名处理，这正是「明明登录了还播不了」的典型原因。
    ///
    /// <c>ct</c> 用 11 是 PC 端；搜索接口用 24（Android）会返回成功但列表为空。
    /// </summary>
    private static JsonObject AuthComm(int ct = 11)
    {
        var s = Account!;
        return new JsonObject
        {
            ["ct"] = ct,
            ["cv"] = 14090008,
            ["v"] = 14090008,
            ["chid"] = "10003505",
            ["tmeAppID"] = "qqmusic",
            ["qq"] = s.Uin,
            ["authst"] = s.Key,
            ["tmeLoginType"] = s.LoginType,
            ["format"] = "json",
        };
    }

    /// <summary>
    /// 查账号的会员状态。这同时也是一次凭证校验：
    /// keyst 过期或复制错时，这里要么报错、要么查不到信息，不会静默成功。
    /// </summary>
    public static async Task<AccountInfo?> QueryAccountAsync(CancellationToken ct = default)
    {
        var s = Account;
        if (s is null)
            return null;

        var param = new JsonObject { ["uin_list"] = new JsonArray(s.Uin) };
        var data = await RpcAsync(
            "userInfo.VipQueryServer",
            "SRFVipQuery_V2",
            param,
            AuthComm(),
            cookie: s.Cookie,
            ct: ct);

        if (!data.TryGetProperty("infoMap", out var map) || map.ValueKind != JsonValueKind.Object)
            return new AccountInfo(s.Uin, "unknown", null);

        if (!map.TryGetProperty(s.Uin, out var info) || info.ValueKind != JsonValueKind.Object)
            return new AccountInfo(s.Uin, "unknown", null);

        var huge = info.TryGetProperty("HugeVip", out var h) && h.TryGetInt32(out var hv) ? hv : -1;
        var vip = info.TryGetProperty("iVipFlag", out var v) && v.TryGetInt32(out var vv) ? vv : -1;

        // 绿钻账号的 iSuperVip 也是 1，只有 HugeVip 能区分超级会员。
        var level = huge switch
        {
            1 => "super",
            0 when vip == 1 => "green",
            0 when vip == 0 => "free",
            _ => "unknown",
        };
        return new AccountInfo(s.Uin, level, level is "green" or "super");
    }

    /// <summary>
    /// 查账号在 QQ 音乐里的昵称和头像。
    ///
    /// 扫码登录时换票接口（<c>music.login.LoginServer</c>）会顺手带 <c>nick</c> / <c>logo</c>，
    /// 但手动粘 Cookie 只拿到 uin 和 keyst——昵称是空的，界面上只能退成「QQ 1234567」。
    /// 那不是用户在 QQ 音乐里的名字，所以这里补一次个人主页：
    /// <c>fcg_get_profile_homepage</c> 认 uin + keyst，回包里的 <c>data.creator</c>
    /// 就有 <c>nick</c> 和 <c>headpic</c>。
    ///
    /// 拿不到（未登录 / 凭证过期 / 接口抽风）返回 null，调用方保持原样即可。
    /// </summary>
    public static async Task<(string Nickname, string AvatarUrl)?> QueryProfileAsync(
        CancellationToken ct = default)
    {
        if (Account is not { } s)
            return null;

        var url = "https://c.y.qq.com/rsc/fcgi-bin/fcg_get_profile_homepage.fcg"
                  + $"?cid=205360838&ct=20&userid={s.Uin}&reqfrom=1&g_tk=5381&format=json";

        JsonElement? root;
        try
        {
            root = await GetJsonAsync(url, s.Cookie, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or QQMusicException)
        {
            return null;
        }

        // 凭证无效时这个接口回 code=1000 且没有 data，正好当作「查不到」。
        if (root is not { } r || !r.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("creator", out var creator)
            || creator.ValueKind != JsonValueKind.Object)
            return null;

        var nick = Text(creator, "nick", "name", "title") ?? "";
        // headpic 常是 http 的，Avalonia 侧统一走 https。
        var avatar = Https(Text(creator, "headpic", "avatar", "logo") ?? "");

        return nick.Length == 0 && avatar.Length == 0 ? null : (nick, avatar);
    }

    // ---------------------------------------------------------------- 扫码登录

    /// <summary>
    /// 用微信扫码拿到的授权码换登录态。
    ///
    /// 返回的 <c>musickey</c> 就是 <c>qm_keyst</c>，<c>musicid</c> 就是 uin，
    /// 所以扫码结果和手动粘 Cookie 走的是同一条后续链路，不需要特殊分支。
    ///
    /// comm 里 <c>tmeLoginType</c> 必须是 1（微信），填 2 会被当成 QQ 登录，
    /// 表现是「登录成功了但取不到权限」。
    /// </summary>
    public static Task<AccountSession> LoginByWeChatCodeAsync(string code, CancellationToken ct = default) =>
        LoginByCodeAsync(code, loginType: 1, WeChatQrLogin.AppId, ct);

    /// <summary>
    /// QQ 扫码换 session。
    ///
    /// 走 <c>QQConnectLogin.LoginServer/QQLogin</c>：这是 QQ 互联那条链的专用入口，
    /// 只认 <c>code</c> 一个参数，不需要 <c>strAppid</c>，也不往 comm 里塞
    /// <c>tmeLoginType</c>——浏览器版 y.qq.com 拿到的就是这个接口。
    ///
    /// 换不到时退回通用的 <c>music.login.LoginServer/Login</c>（<c>tmeLoginType=2</c>）。
    /// 两条都试过才报错：单看第一条失败时，分不清是码的问题还是接口选错了。
    /// </summary>
    public static async Task<AccountSession> LoginByQqCodeAsync(
        string code, CancellationToken ct = default)
    {
        JsonElement data;
        try
        {
            data = await RpcAsync(
                "QQConnectLogin.LoginServer", "QQLogin",
                new JsonObject { ["code"] = code },
                new JsonObject
                {
                    ["g_tk"] = 5381,
                    ["platform"] = "yqq",
                    ["ct"] = 24,
                    ["cv"] = 0,
                },
                envelope: "req",
                ct: ct);
        }
        catch (QQMusicException ex)
        {
            // 1000 基本就是码过期，换接口也是同样结果，别再多打一次。
            if (ex.Code == 1000)
                throw new QQMusicException("授权码已失效，请重新扫码", 1000);

            data = await RpcAsync(
                "music.login.LoginServer", "Login",
                new JsonObject { ["code"] = code, ["strAppid"] = QqQrLogin.ClientId },
                new JsonObject
                {
                    ["ct"] = 11,
                    ["cv"] = 14090008,
                    ["v"] = 14090008,
                    ["chid"] = "10003505",
                    ["tmeAppID"] = "qqmusic",
                    ["tmeLoginType"] = 2,
                },
                ct: ct);
        }

        return SessionFrom(data, loginType: 2);
    }

    private static async Task<AccountSession> LoginByCodeAsync(
        string code, int loginType, string strAppid, CancellationToken ct)
    {
        var comm = new JsonObject
        {
            ["ct"] = 11,
            ["cv"] = 14090008,
            ["v"] = 14090008,
            ["chid"] = "10003505",
            ["tmeAppID"] = "qqmusic",
            ["tmeLoginType"] = loginType,
        };
        var param = new JsonObject
        {
            ["code"] = code,
            ["strAppid"] = strAppid,
        };

        JsonElement data;
        try
        {
            data = await RpcAsync("music.login.LoginServer", "Login", param, comm, ct: ct);
        }
        catch (QQMusicException ex) when (ex.Code == 1000)
        {
            // 1000 是「授权码无效」的通用码，常见于二维码确认后隔太久才换票。
            throw new QQMusicException("授权码已失效，请重新扫码", 1000);
        }

        return SessionFrom(data, loginType);
    }

    /// <summary>
    /// 把登录接口返回的 <c>data</c> 拼成会话。
    ///
    /// QQ 与微信两个入口的字段名一致，只是 <c>loginType</c> 不同（1 微信 / 2 QQ），
    /// 而这个值后面续期、取流都要用，所以统一从这里出。
    /// </summary>
    private static AccountSession SessionFrom(JsonElement data, int loginType)
    {
        // musicid 是数字类型，Text 只认字符串，所以先用 Number 取再兜底字符串形态。
        var uinNumber = Number(data, "musicid");
        var uin = uinNumber > 0 ? uinNumber.ToString() : Text(data, "str_musicid") ?? "";
        var key = Text(data, "musickey") ?? "";
        if (uin.Length == 0 || key.Length == 0)
        {
            var tip = Text(data, "errMsg", "errtip", "errTip2") ?? "没有返回账号信息";
            throw new QQMusicException($"登录失败：{tip}");
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var expiresIn = data.TryGetProperty("keyExpiresIn", out var ke) && ke.TryGetInt64(out var v) ? v : 0;

        return new AccountSession
        {
            Uin = NormalizeUin(uin),
            Key = key,
            LoginType = loginType,
            Nickname = Text(data, "nick") ?? "",
            AvatarUrl = Text(data, "logo") ?? "",
            OpenId = Text(data, "openid") ?? "",
            UnionId = Text(data, "unionid") ?? "",
            RefreshToken = Text(data, "refresh_token") ?? "",
            RefreshKey = Text(data, "refresh_key") ?? "",
            ExpiresAt = expiresIn > 0 ? now + expiresIn : 0,
            SavedAt = now,
        };
    }

    /// <summary>
    /// 用 refresh_token 换一套新密钥。
    ///
    /// 扫码登录最大的实用价值在这里：手动粘的 Cookie 过期了只能重来，
    /// 而扫码得到的 refresh_token 能在后台续期，用户不必反复扫。
    /// </summary>
    public static async Task<bool> RefreshAccountAsync(CancellationToken ct = default)
    {
        var s = Account;
        if (s is null || !s.CanRefresh)
            return false;

        var comm = new JsonObject
        {
            ["ct"] = 11,
            ["cv"] = 14090008,
            ["v"] = 14090008,
            ["chid"] = "10003505",
            ["tmeAppID"] = "qqmusic",
            ["tmeLoginType"] = s.LoginType,
            ["qq"] = s.Uin,
            ["authst"] = s.Key,
        };
        var param = new JsonObject
        {
            ["openid"] = s.OpenId,
            ["refresh_token"] = s.RefreshToken,
            ["str_musicid"] = s.Uin,
            ["musickey"] = s.Key,
            ["unionid"] = s.UnionId,
            ["refresh_key"] = s.RefreshKey,
            ["loginMode"] = 2,
        };

        JsonElement data;
        try
        {
            data = await RpcAsync("music.login.LoginServer", "Login", param, comm, cookie: s.Cookie, ct: ct);
        }
        catch (Exception)
        {
            return false;
        }

        var key = Text(data, "musickey") ?? "";
        if (key.Length == 0)
            return false;

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var expiresIn = data.TryGetProperty("keyExpiresIn", out var ke) && ke.TryGetInt64(out var v) ? v : 0;

        // 续期回复里字段可能不全，缺的沿用旧值，否则会把昵称、头像弄丢。
        var refreshed = new AccountSession
        {
            Uin = s.Uin,
            Key = key,
            LoginType = s.LoginType,
            Membership = s.Membership,
            Nickname = Text(data, "nick") is { Length: > 0 } n ? n : s.Nickname,
            AvatarUrl = Text(data, "logo") is { Length: > 0 } l ? l : s.AvatarUrl,
            OpenId = Text(data, "openid") is { Length: > 0 } o ? o : s.OpenId,
            UnionId = Text(data, "unionid") is { Length: > 0 } u ? u : s.UnionId,
            RefreshToken = Text(data, "refresh_token") is { Length: > 0 } r ? r : s.RefreshToken,
            RefreshKey = Text(data, "refresh_key") is { Length: > 0 } k ? k : s.RefreshKey,
            ExpiresAt = expiresIn > 0 ? now + expiresIn : 0,
            SavedAt = now,
        };

        SetAccount(refreshed);
        return true;
    }

    /// <summary>扫码回复里 uin 可能带 o0 前缀，统一成裸数字。</summary>
    private static string NormalizeUin(string raw)
    {
        var s = raw.Trim();
        if (s.Length > 2 && (s[0] is 'o' or 'O') && s[1] == '0')
            s = s[2..];
        var digits = new string([.. s.Where(char.IsAsciiDigit)]);
        var trimmed = digits.TrimStart('0');
        return trimmed.Length > 0 ? trimmed : digits;
    }

    // ---------------------------------------------------------------- 传输层

    /// <summary>
    /// 发一次 RPC。回复形如 {code, req_0:{code, subcode, data}}，
    /// 三层状态都为 0 才算成功，data 才是业务负载。
    /// </summary>
    private static async Task<JsonElement> RpcAsync(
        string module,
        string method,
        JsonObject param,
        JsonObject? comm = null,
        string? userAgent = null,
        string? cookie = null,
        CancellationToken ct = default,
        string envelope = Envelope)
    {
        var body = new JsonObject
        {
            ["comm"] = comm ?? new JsonObject { ["ct"] = 24, ["cv"] = 0 },
            [envelope] = new JsonObject
            {
                ["module"] = module,
                ["method"] = method,
                ["param"] = param,
            },
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, RpcUrl)
        {
            Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
        };
        req.Headers.TryAddWithoutValidation("User-Agent", userAgent ?? MobileUserAgent);
        req.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/");
        if (cookie is not null)
            req.Headers.TryAddWithoutValidation("Cookie", cookie);

        using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        res.EnsureSuccessStatusCode();

        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = doc.RootElement;

        var globalCode = root.TryGetProperty("code", out var c) ? c.GetInt32() : -1;
        if (!root.TryGetProperty(envelope, out var req0))
            throw new QQMusicException($"RPC 回复缺少 {envelope}（{module}/{method}）");

        var itemCode = req0.TryGetProperty("code", out var ic) ? ic.GetInt32() : -1;
        var subCode = req0.TryGetProperty("subcode", out var sc) ? sc.GetInt32() : 0;
        if (globalCode != 0 || itemCode != 0 || subCode != 0)
        {
            throw new QQMusicException(
                $"接口拒绝：{module}/{method} gateway={globalCode} code={itemCode} sub={subCode}",
                itemCode != 0 ? itemCode : subCode);
        }

        if (!req0.TryGetProperty("data", out var data))
            throw new QQMusicException($"RPC 回复缺少 data（{module}/{method}）");

        // JsonDocument 在 using 结束时释放，这里克隆一份交给调用方。
        return data.Clone();
    }

    // ---------------------------------------------------------------- 搜索

    // 搜索接口很容易触发限流（返回 code=2001），实测连续打十几次就会中招。
    // 所以两次搜索之间至少隔 1 秒，并且把 legacy CGI 作为备用入口。
    private static readonly SemaphoreSlim SearchGate = new(1, 1);
    private static DateTime _lastSearchAt = DateTime.MinValue;
    private static readonly TimeSpan SearchInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 搜索歌曲。先试 desktop 入口，被限流时退回 legacy CGI。
    /// </summary>
    /// <param name="page">
    /// 第几页，从 1 开始。滚动到底加载下一页就是靠它——
    /// 接口单页最多 20 条，一次要不够，只能翻页。
    /// </param>
    public static async Task<IReadOnlyList<Track>> SearchSongsAsync(
        string query, int limit = 20, int page = 1, CancellationToken ct = default)
    {
        query = query.Trim();
        if (query.Length == 0)
            return [];

        await SearchGate.WaitAsync(ct);
        try
        {
            var wait = SearchInterval - (DateTime.UtcNow - _lastSearchAt);
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, ct);
            _lastSearchAt = DateTime.UtcNow;

            // 有账号就先用账号搜：登录态的搜索结果和匿名并不完全一样，
            // 而且不会那么容易撞上 2001 限流。凭证过期时不能拖累整个搜索，
            // 所以失败了静默退回匿名。
            if (IsLoggedIn)
            {
                try
                {
                    var authed = await SearchDesktopAsync(query, limit, page, ct, authenticated: true);
                    // 凭证失效时接口不一定报错，而是返回 success + 空列表（is_filter=-9），
                    // 所以「0 条」也要退回匿名再确认一次，否则用户会以为搜不到。
                    if (authed.Count > 0)
                        return authed;
                }
                catch (Exception ex) when (ex is QQMusicException or HttpRequestException)
                {
                    // 凭证失效 / 被风控：继续走匿名路径。
                }
            }

            try
            {
                return await SearchDesktopAsync(query, limit, page, ct, authenticated: false);
            }
            catch (Exception ex) when (ex is QQMusicException or HttpRequestException)
            {
                // 2001 = 限流；其余错误也值得退一次，legacy 走的是另一个接口。
                return await SearchLegacyAsync(query, limit, page, ct);
            }
        }
        finally
        {
            SearchGate.Release();
        }
    }

    /// <summary>PC 端搜索，返回结果最全，是首选入口。</summary>
    private static async Task<IReadOnlyList<Track>> SearchDesktopAsync(
        string query, int limit, int page, CancellationToken ct, bool authenticated)
    {
        var param = new JsonObject
        {
            ["query"] = query,
            ["search_type"] = 0,
            ["num_per_page"] = Math.Clamp(limit, 1, 20),
            ["page_num"] = Math.Max(1, page),
        };

        // ct=11 是 PC 端；Android 的 ct=24 会返回成功但 is_filter=-9、列表为空。
        // 登录态把身份塞进 comm，匿名态显式声明 tmeLoginType=-1。
        var comm = authenticated
            ? AuthComm(11)
            : new JsonObject { ["ct"] = 11, ["cv"] = 0, ["uin"] = "0", ["format"] = "json" };
        var cookie = authenticated ? Account!.Cookie : "tmeLoginType=-1";

        var data = await RpcAsync(
            "music.search.SearchCgiService",
            "DoSearchForQQMusicDesktop",
            param,
            comm,
            userAgent: "Mozilla/5.0",
            cookie: cookie,
            ct: ct);

        // 业务层还有一层 code，非 0 表示被过滤。
        if (data.TryGetProperty("code", out var bizCode) && bizCode.GetInt32() != 0)
            throw new QQMusicException($"搜索被拒绝：code={bizCode.GetInt32()}", bizCode.GetInt32());

        if (!data.TryGetProperty("body", out var bodyEl) ||
            !bodyEl.TryGetProperty("song", out var songEl) ||
            !songEl.TryGetProperty("list", out var listEl) ||
            listEl.ValueKind != JsonValueKind.Array)
            return [];

        return ToTracks(listEl);
    }

    /// <summary>
    /// 老式 CGI 搜索。字段名和 desktop 不同，但 <see cref="ParseTrack"/> 的别名表覆盖得住。
    /// </summary>
    private static async Task<IReadOnlyList<Track>> SearchLegacyAsync(
        string query, int limit, int page, CancellationToken ct)
    {
        var url = "https://c.y.qq.com/soso/fcgi-bin/client_search_cp?"
                  + $"p={Math.Max(1, page)}&n={Math.Clamp(limit, 1, 20)}&w={Uri.EscapeDataString(query)}"
                  + "&t=0&format=json&cr=1&new_json=1";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
        req.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/");

        using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        res.EnsureSuccessStatusCode();

        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = doc.RootElement;

        if (root.TryGetProperty("code", out var code) && code.GetInt32() != 0)
            throw new QQMusicException($"legacy 搜索被拒绝：code={code.GetInt32()}", code.GetInt32());

        if (!root.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("song", out var song) ||
            !song.TryGetProperty("list", out var list) ||
            list.ValueKind != JsonValueKind.Array)
            return [];

        return ToTracks(list);
    }

    private static List<Track> ToTracks(JsonElement listEl)
    {
        var tracks = new List<Track>(listEl.GetArrayLength());
        foreach (var entry in listEl.EnumerateArray())
        {
            var t = ParseTrack(entry);
            // 没有 mid 就取不到播放地址，直接丢掉。
            if (t.Id > 0 && t.Mid.Length > 0)
                tracks.Add(t);
        }
        return tracks;
    }

    // ---------------------------------------------------------------- 详情

    /// <summary>
    /// 补齐 MediaMid。搜索结果里 file.media_mid 时常缺失，而拼播放文件名必须用它。
    /// </summary>
    public static async Task<Track?> SongDetailAsync(Track track, CancellationToken ct = default)
    {
        var param = new JsonObject
        {
            ["song_type"] = 0,
            ["song_mid"] = track.Mid,
            ["song_id"] = track.Id.ToString(),
        };

        var data = await RpcAsync("music.pf_song_detail_svr", "get_song_detail_yqq", param, ct: ct);
        if (!data.TryGetProperty("track_info", out var info))
            return null;

        var detailed = ParseTrack(info);
        if (detailed.Mid.Length == 0)
            return null;

        if (string.IsNullOrEmpty(track.MediaMid))
            track.MediaMid = detailed.MediaMid;
        if (string.IsNullOrEmpty(track.Name))
        {
            return new Track
            {
                Id = detailed.Id,
                Mid = detailed.Mid,
                MediaMid = detailed.MediaMid,
                Name = detailed.Name,
                ArtistName = detailed.ArtistName,
                AlbumName = detailed.AlbumName,
                DurationMs = detailed.DurationMs,
                Size128 = detailed.Size128,
            };
        }
        return track;
    }

    // ---------------------------------------------------------------- 播放地址

    /// <summary>音质。匿名只有 <see cref="Standard"/>，登录后按账号权益向上取。</summary>
    public enum Quality
    {
        Standard,
        High,
        Lossless,
    }

    /// <summary>一个可直接交给解码器的音频流地址。</summary>
    public sealed record StreamInfo(string Url, string Format, long ExpectedBytes, Quality Quality)
    {
        public string QualityText => Quality switch
        {
            Quality.Lossless => "无损 flac",
            Quality.High => "320k mp3",
            _ => "128k mp3",
        };
    }

    /// <summary>文件名前缀与扩展名，三段拼出 QQ 的音频文件名。</summary>
    private static (string Prefix, string Ext) FileNameOf(Quality q) => q switch
    {
        Quality.Lossless => ("F000", "flac"),
        Quality.High => ("M800", "mp3"),
        _ => ("M500", "mp3"),
    };

    /// <summary>
    /// 取播放地址。
    ///
    /// 匿名走 <c>vkey.GetVkeyServer/CgiGetVkey</c>（uin=0、loginflag=1、platform=20），
    /// 且只能拿 M500（128k mp3）。
    ///
    /// 登录态换成 <c>music.vkey.GetVkey/UrlGetVkey</c>，uin 填真实 QQ 号、ctx=0，
    /// 这才按会员权益放行——这是 VIP 曲能播的唯一途径，匿名怎么重试都拿不到 purl。
    ///
    /// 文件名格式是 <c>{前缀}{songmid}{media_mid}.{扩展名}</c>，三段缺一不可：
    /// songmid 决定是哪首歌，media_mid 决定是哪个版本的音频文件。
    /// 返回的 purl 是相对路径，要拼上 sip 里的域名才是完整 URL。
    ///
    /// 搜索结果时常缺 media_mid，此时先用 songmid 顶替（多数歌两者相同）；
    /// 拿不到 purl 再补一次详情接口，用真正的 media_mid 重试。
    /// </summary>
    public static async Task<StreamInfo?> GetStreamAsync(
        Track track,
        Quality preferred = Quality.Lossless,
        CancellationToken ct = default)
    {
        var media = track.MediaMid.Length > 0 ? track.MediaMid : track.Mid;
        var stream = await RequestStreamAsync(track, media, preferred, ct);
        if (stream is not null)
            return stream;

        if (track.MediaMid.Length == 0)
        {
            var detailed = await SongDetailAsync(track, ct);
            if (detailed is not null && detailed.MediaMid.Length > 0 && detailed.MediaMid != media)
                return await RequestStreamAsync(track, detailed.MediaMid, preferred, ct);
        }

        return null;
    }

    /// <summary>
    /// 按「无损 → 320k → 128k」的顺序试，第一个拿到 purl 的胜出。
    /// 没有对应权益时接口只是返回空 purl，所以降级不需要额外判断。
    /// </summary>
    private static async Task<StreamInfo?> RequestStreamAsync(
        Track track, string media, Quality preferred, CancellationToken ct)
    {
        foreach (var quality in QualityChain(preferred))
        {
            var stream = await RequestQualityAsync(track, media, quality, ct);
            if (stream is not null)
                return stream;
        }
        return null;
    }

    /// <summary>匿名只给 Standard；登录后从偏好的档位往下退。</summary>
    private static IEnumerable<Quality> QualityChain(Quality preferred)
    {
        if (!IsLoggedIn)
        {
            yield return Quality.Standard;
            yield break;
        }

        var top = (int)Math.Min((int)preferred, (int)Quality.Lossless);
        for (var q = top; q >= 0; q--)
            yield return (Quality)q;
    }

    private static async Task<StreamInfo?> RequestQualityAsync(
        Track track, string media, Quality quality, CancellationToken ct)
    {
        var (prefix, ext) = FileNameOf(quality);
        var fileName = $"{prefix}{track.Mid}{media}.{ext}";
        var guid = NewGuidDigits();

        JsonElement data;
        if (IsLoggedIn)
        {
            var account = Account!;
            var authParam = new JsonObject
            {
                ["filename"] = new JsonArray(fileName),
                ["guid"] = guid,
                ["songmid"] = new JsonArray(track.Mid),
                ["songtype"] = new JsonArray(0),
                ["uin"] = account.Uin,
                ["ctx"] = 0,
            };
            try
            {
                data = await RpcAsync(
                    "music.vkey.GetVkey",
                    "UrlGetVkey",
                    authParam,
                    AuthComm(),
                    cookie: account.Cookie,
                    ct: ct);
            }
            catch (Exception ex) when (ex is QQMusicException or HttpRequestException)
            {
                // 凭证过期时按匿名再试一次：能播免费曲，总比整个播不了好。
                // 免费曲在这里拿得到 purl，会员曲仍然会是空——失败原因留给上层展示。
                var anonFallback = new JsonObject
                {
                    ["filename"] = new JsonArray(fileName),
                    ["guid"] = guid,
                    ["songmid"] = new JsonArray(track.Mid),
                    ["songtype"] = new JsonArray(0),
                    ["uin"] = "0",
                    ["loginflag"] = 1,
                    ["platform"] = "20",
                };
                data = await RpcAsync("vkey.GetVkeyServer", "CgiGetVkey", anonFallback, ct: ct);
            }
        }
        else
        {
            var anonParam = new JsonObject
            {
                ["filename"] = new JsonArray(fileName),
                ["guid"] = guid,
                ["songmid"] = new JsonArray(track.Mid),
                ["songtype"] = new JsonArray(0),
                ["uin"] = "0",
                ["loginflag"] = 1,
                ["platform"] = "20",
            };
            data = await RpcAsync("vkey.GetVkeyServer", "CgiGetVkey", anonParam, ct: ct);
        }

        if (!data.TryGetProperty("midurlinfo", out var infos) || infos.ValueKind != JsonValueKind.Array)
            return null;

        var domain = FirstStreamDomain(data);
        foreach (var info in infos.EnumerateArray())
        {
            // 一批里可能夹着别的 songmid，别拿错。
            if (info.TryGetProperty("songmid", out var midEl)
                && midEl.ValueKind == JsonValueKind.String
                && midEl.GetString() is { Length: > 0 } returnedMid
                && returnedMid != track.Mid)
                continue;

            if (!info.TryGetProperty("purl", out var purlEl) || purlEl.ValueKind != JsonValueKind.String)
                continue;
            var purl = purlEl.GetString();
            // purl 为空就是没有权限（VIP / 版权 / 地区）。
            if (string.IsNullOrEmpty(purl))
                continue;

            var url = await BuildStreamUrlAsync(domain, purl, ct);
            var size = info.TryGetProperty("filesize", out var fs) ? fs.GetInt64() : 0;
            if (size == 0)
                size = quality switch
                {
                    Quality.Lossless => track.SizeFlac,
                    Quality.High => track.Size320,
                    _ => track.Size128,
                };
            return new StreamInfo(url, ext, size, quality);
        }

        return null;
    }

    /// <summary>
    /// sip 里第一个可用域名，优先 https。
    ///
    /// 注意新版接口经常直接回 <c>"sip":[]</c>（会员请求、部分地区节点都这样），
    /// 此时 purl 是纯相对路径，光靠 sip 拼不出 URL——所以这里返回 null，
    /// 由 <see cref="BuildStreamUrlAsync"/> 用兜底域名补上。
    /// </summary>
    private static string? FirstStreamDomain(JsonElement data)
    {
        if (!data.TryGetProperty("sip", out var sip) || sip.ValueKind != JsonValueKind.Array)
            return null;

        string? fallback = null;
        foreach (var s in sip.EnumerateArray())
        {
            var raw = s.GetString();
            if (string.IsNullOrEmpty(raw) || !Uri.TryCreate(raw, UriKind.Absolute, out var uri))
                continue;
            if (uri.Host != "qqmusic.qq.com" && !uri.Host.EndsWith(".qqmusic.qq.com", StringComparison.Ordinal)
                && !uri.Host.EndsWith(".qq.com", StringComparison.Ordinal))
                continue;
            if (uri.Scheme == "https")
                return raw;
            fallback ??= raw;
        }
        return fallback;
    }

    /// <summary>
    /// 官方 CDN 域名，按顺序兜底。sip 为空时全靠它，缺了就等于没有播放地址。
    /// 三个域指向同一套边缘节点，实测都能正常出流。
    /// </summary>
    private static readonly string[] FallbackStreamHosts =
    [
        "https://isure.stream.qqmusic.qq.com/",
        "https://ws.stream.qqmusic.qq.com/",
        "https://dl.stream.qqmusic.qq.com/",
    ];

    /// <summary>探测通过的兜底域名；只在第一次取流时探一次，之后的歌复用。</summary>
    private static string? _fallbackHost;

    /// <summary>
    /// 把 purl 拼成完整 URL。
    ///
    /// purl 可能是绝对地址，也可能只是 <c>F000xxx.flac?vkey=…</c> 这样的相对路径；
    /// 相对路径又分「sip 有域名」和「sip 空」两种情况，后者走兜底域名。
    /// 用字符串拼接而不是 <see cref="Uri"/> 相对解析：sip 漏写尾斜杠时
    /// <c>new Uri(base, rel)</c> 会把最后一段当文件名替换掉，直接抛 UriFormatException。
    /// </summary>
    private static async Task<string> BuildStreamUrlAsync(string? domain, string purl, CancellationToken ct)
    {
        if (purl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || purl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return purl;

        var root = domain ?? await PickFallbackHostAsync(ct);
        return root.EndsWith('/') ? root + purl : root + "/" + purl;
    }

    /// <summary>
    /// 挑一个能连上的兜底域名。用 Range 0-0 探活：
    /// 拿到任何 HTTP 响应都算域名可用（404 只说明根路径没内容），连不上才换下一个。
    /// </summary>
    private static async Task<string> PickFallbackHostAsync(CancellationToken ct)
    {
        if (_fallbackHost is not null)
            return _fallbackHost;

        foreach (var host in FallbackStreamHosts)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, host);
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
                using var response = await Http.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, ct);
                _fallbackHost = host;
                return host;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // 这个域连不上，试下一个。
            }
        }

        // 全都不通（离线之类）：仍然给第一个，让上层报出真实的网络错误。
        _fallbackHost = FallbackStreamHosts[0];
        return _fallbackHost;
    }

    /// <summary>18 位数字串，接口要求的设备/请求标识。</summary>
    private static string NewGuidDigits()
    {
        Span<char> buf = stackalloc char[18];
        var first = true;
        for (var i = 0; i < buf.Length; i++)
        {
            var d = (char)('0' + Random.Shared.Next(10));
            if (first && d == '0')
                d = '1';
            first = false;
            buf[i] = d;
        }
        return new string(buf);
    }

    // ---------------------------------------------------------------- 解析

    /// <summary>
    /// 把一条歌曲 JSON 转成 <see cref="Track"/>。
    /// QQ 的同一个字段在不同接口里叫法不同（id/songid、mid/songmid、title/name…），
    /// 所以每个字段都按别名依次尝试。
    /// </summary>
    private static Track ParseTrack(JsonElement entry)
    {
        // 详情接口会再包一层；榜单接口把每首歌塞在 songlist[].data 下。
        foreach (var wrapper in new[] { "musicData", "songInfo", "track_info", "data" })
        {
            if (entry.TryGetProperty(wrapper, out var inner) && inner.ValueKind == JsonValueKind.Object)
            {
                entry = inner;
                break;
            }
        }

        var artists = new List<string>();
        foreach (var key in new[] { "singer", "singers" })
        {
            if (!entry.TryGetProperty(key, out var arr) || arr.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var a in arr.EnumerateArray())
                artists.Add(Text(a, "name", "singername", "singer_name") ?? "");
            if (artists.Count > 0)
                break;
        }

        var albumName = "";
        var albumMid = "";
        if (entry.TryGetProperty("album", out var album) && album.ValueKind == JsonValueKind.Object)
        {
            albumName = Text(album, "name", "title", "albumname") ?? "";
            albumMid = Text(album, "mid", "albummid", "albumMid") ?? "";
        }

        // 榜单 / 歌单接口的专辑字段是平铺的，没有 album 对象。
        if (albumName.Length == 0)
            albumName = Text(entry, "albumname", "albumName") ?? "";
        if (albumMid.Length == 0)
            albumMid = Text(entry, "albummid", "albumMid") ?? "";

        var mediaMid = "";
        long size128 = 0, size320 = 0, sizeFlac = 0;
        if (entry.TryGetProperty("file", out var file) && file.ValueKind == JsonValueKind.Object)
        {
            mediaMid = Text(file, "media_mid") ?? "";
            size128 = Number(file, "size_128mp3");
            size320 = Number(file, "size_320mp3");
            sizeFlac = Number(file, "size_flac");
        }
        if (mediaMid.Length == 0)
            mediaMid = Text(entry, "strMediaMid", "media_mid") ?? "";
        if (size128 == 0)
            size128 = Number(entry, "size128");
        if (size320 == 0)
            size320 = Number(entry, "size320");
        if (sizeFlac == 0)
            sizeFlac = Number(entry, "sizeflac");

        return new Track
        {
            Id = Number(entry, "id", "songid", "songId"),
            Mid = Text(entry, "mid", "songmid", "songMid") ?? "",
            MediaMid = mediaMid,
            Name = Text(entry, "title", "name", "songname") ?? "",
            ArtistName = string.Join(" / ", artists),
            AlbumName = albumName,
            AlbumMid = albumMid,
            DurationMs = Number(entry, "interval") * 1000,
            Size128 = size128,
            Size320 = size320,
            SizeFlac = sizeFlac,
            PayPlay = (int)PayFlag(entry),
        };
    }

    /// <summary>pay.pay_play：0 免费，1 需绿钻。读不到时按 -1（未知）处理。</summary>
    private static long PayFlag(JsonElement entry)
    {
        if (entry.TryGetProperty("pay", out var pay) && pay.ValueKind == JsonValueKind.Object)
        {
            foreach (var k in new[] { "pay_play", "payplay", "payPlay" })
            {
                if (!pay.TryGetProperty(k, out var v))
                    continue;
                return v.ValueKind switch
                {
                    JsonValueKind.Number => v.GetInt64(),
                    JsonValueKind.String when long.TryParse(v.GetString(), out var n) => n,
                    _ => -1,
                };
            }
        }
        if (entry.TryGetProperty("pay_play", out var direct) && direct.ValueKind == JsonValueKind.Number)
            return direct.GetInt64();
        return -1;
    }

    private static string? Text(JsonElement obj, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (!obj.TryGetProperty(k, out var v))
                continue;
            var s = v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            if (!string.IsNullOrEmpty(s))
                return s;
        }
        return null;
    }

    private static long Number(JsonElement obj, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (!obj.TryGetProperty(k, out var v))
                continue;
            switch (v.ValueKind)
            {
                case JsonValueKind.Number when v.TryGetInt64(out var n):
                    return n;
                case JsonValueKind.String when long.TryParse(v.GetString(), out var s):
                    return s;
            }
        }
        return 0;
    }
}

/// <summary>
/// 账号的会员状态。<see cref="IsVip"/> 为 null 表示接口没给出明确答案，
/// 此时不要据此拦截播放——真拿不到 purl 会由 vkey 那一步暴露。
/// </summary>
public sealed record AccountInfo(string Uin, string Membership, bool? IsVip);

public sealed class QQMusicException(string message, int code = 0) : Exception(message)
{
    public int Code { get; } = code;
}
