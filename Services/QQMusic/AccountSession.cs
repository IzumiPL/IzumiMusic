using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace IzumiMusic.Services.QQMusic;

/// <summary>
/// QQ 音乐的登录凭证。
///
/// QQ 音乐不看密码，只认两样东西：QQ 号（uin）和 <c>qm_keyst</c>。
/// 这两个都在网页版登录后的 Cookie 里，拿到就能以账号身份调接口——
/// 包括 vkey（会员曲也能拿到 purl）、会员信息查询、320k / 无损音质。
///
/// 匿名调用时接口按「未付费用户」处理，付费曲一律返回空 purl，
/// 所以之前无论怎么调都播不了 VIP 曲，这不是代码问题，是身份问题。
/// </summary>
public sealed class AccountSession
{
    /// <summary>纯数字 QQ 号。网页 Cookie 里常带 <c>o0</c> 前缀，导入时会剥掉。</summary>
    public string Uin { get; init; } = "";

    /// <summary>qm_keyst，等价于登录令牌。</summary>
    public string Key { get; init; } = "";

    /// <summary>1 = 微信登录，2 = QQ 登录。接口按它决定怎么校验 authst。</summary>
    public int LoginType { get; init; } = 2;

    /// <summary>登录后查到的会员等级：super / green / free / unknown。</summary>
    public string Membership { get; set; } = "unknown";

    /// <summary>写入时间，用来在界面上提示「凭证可能过期」。</summary>
    public long SavedAt { get; init; }

    // ---------------------------------------------------------------- 扫码登录专属
    //
    // 手动粘 Cookie 时下面这些是空的；扫码登录能拿全，价值在于能自动续期：
    // musickey 会过期（keyExpiresIn 通常一个月），但 refresh_token 可以换新的一套，
    // 所以扫码登录一次之后，只要还在用就不必再扫。

    /// <summary>
    /// QQ 音乐里的用户名。手动粘 Cookie 登录时换票那一步没走，这里是空的，
    /// 之后由 <c>fcg_get_profile_homepage</c> 补上并落盘（所以要能写）。
    /// </summary>
    public string Nickname { get; set; } = "";

    public string AvatarUrl { get; set; } = "";
    public string OpenId { get; init; } = "";
    public string UnionId { get; init; } = "";
    public string RefreshToken { get; init; } = "";
    public string RefreshKey { get; init; } = "";

    /// <summary>密钥到期时刻（Unix 秒）。0 表示未知，按不过期处理。</summary>
    public long ExpiresAt { get; init; }

    /// <summary>有 refresh_token 才有自动续期的可能。</summary>
    [JsonIgnore]
    public bool CanRefresh => RefreshToken.Length > 0 && OpenId.Length > 0;

    /// <summary>剩余不足三天就当要过期了，提前续一次。</summary>
    [JsonIgnore]
    public bool IsExpiringSoon =>
        ExpiresAt > 0 && ExpiresAt - DateTimeOffset.UtcNow.ToUnixTimeSeconds() < 3 * 86400;

    /// <summary>
    /// 三个要素齐了才算可用。LoginType 必须是 1 或 2，
    /// 否则接口会把 authst 当空气，表现是「登录了但还是播不了」。
    /// </summary>
    [JsonIgnore]
    public bool IsValid =>
        Uin.Length > 0 && Key.Length >= 8 && LoginType is 1 or 2;

    /// <summary>
    /// 回放给接口的 Cookie。四个字段都要有，少一个服务端就当作未登录。
    /// <c>uin</c> 和 <c>qqmusic_uin</c> 是同一份数据的两套名字，
    /// 不同模块读的不一样，所以两个都写。
    /// </summary>
    [JsonIgnore]
    public string Cookie =>
        $"uin={Uin}; qqmusic_uin={Uin}; qm_keyst={Key}; qqmusic_key={Key}";

    [JsonIgnore]
    public string MembershipText => Membership switch
    {
        "super" => "超级会员",
        "green" => "绿钻",
        "free" => "普通用户",
        _ => "会员状态未知",
    };

    /// <summary>
    /// 从浏览器 Cookie 里提取凭证。
    ///
    /// 接受整条 Cookie 头（<c>uin=o0123; qm_keyst=Q_H_L_...</c>），
    /// 也接受只有 <c>qm_keyst=</c> 一行的情况。解析不出来时给出具体缺什么，
    /// 比笼统报「格式错误」好排查。
    /// </summary>
    public static bool TryParseCookie(string? raw, out AccountSession? session, out string error)
    {
        session = null;
        error = "";

        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Cookie 是空的";
            return false;
        }

        var pairs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in raw.Split([';', '\n', '\r', '&'], StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = part.IndexOf('=');
            if (idx <= 0)
                continue;
            var k = part[..idx].Trim();
            var v = part[(idx + 1)..].Trim().Trim('"');
            if (k.Length > 0 && v.Length > 0)
                pairs[k] = v;
        }

        var key = FirstOf(pairs, "qm_keyst", "qqmusic_key", "musickey");
        if (key is null)
        {
            error = "Cookie 里找不到 qm_keyst —— 请确认复制的是 y.qq.com 登录后的完整 Cookie";
            return false;
        }

        var rawUin = FirstOf(pairs, "uin", "qqmusic_uin", "wxuin", "p_uin", "qq");
        if (rawUin is null)
        {
            error = "Cookie 里找不到 uin，无法确定是哪个账号";
            return false;
        }

        var uin = NormalizeUin(rawUin);
        if (uin.Length < 5)
        {
            error = $"uin 看起来不对（{rawUin}），应为纯数字 QQ 号";
            return false;
        }

        var loginType = 2;
        var typeText = FirstOf(pairs, "tmeLoginType", "tmelogintype");
        if (typeText is not null && int.TryParse(typeText, out var parsed) && parsed is 1 or 2)
            loginType = parsed;
        else if (pairs.ContainsKey("wxuin") && !pairs.ContainsKey("uin"))
            loginType = 1; // 只有 wxuin 说明是微信登录

        session = new AccountSession
        {
            Uin = uin,
            Key = key,
            LoginType = loginType,
            SavedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        return true;
    }

    /// <summary>
    /// 网页给的 uin 常带 <c>o0</c> 前缀（如 <c>o0123456789</c>），
    /// 接口要的是裸数字。QQ 号不会以 0 开头，所以尾部的前导零也一并去掉，
    /// 顺便把非数字字符清掉。
    /// </summary>
    private static string NormalizeUin(string raw)
    {
        var s = raw.Trim().Trim('"');
        if (s.Length > 2 && (s[0] is 'o' or 'O') && s[1] == '0')
            s = s[2..];
        else if (s.Length > 1 && (s[0] is 'o' or 'O'))
            s = s[1..];

        var digits = new string(s.Where(char.IsAsciiDigit).ToArray());
        var trimmed = digits.TrimStart('0');
        return trimmed.Length > 0 ? trimmed : digits;
    }

    private static string? FirstOf(Dictionary<string, string> pairs, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (pairs.TryGetValue(k, out var v) && v.Length > 0)
                return v;
        }
        return null;
    }
}
