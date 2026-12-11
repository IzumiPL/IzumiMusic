using System;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using IzumiMusic.Models;

namespace IzumiMusic.Services.QQMusic;

/// <summary>
/// 歌词。两个入口都试一遍：
/// <list type="number">
/// <item>legacy <c>fcg_query_lyric_new.fcg</c>：不用登录、回包最干净，优先用它；</item>
/// <item>musicu 的 <c>GetPlayLyricInfo</c>：legacy 被限流时兜底，回包里的歌词是 base64。</item>
/// </list>
/// 拿不到歌词不是错误：纯音乐、没有版权、接口抽风都会走到这里，
/// 界面按「无歌词」处理就行，不该弹错误。
/// </summary>
public sealed partial class QQMusicClient
{
    /// <summary>取一首歌的 LRC 文本；取不到返回 null。</summary>
    public static async Task<string?> GetLyricAsync(Track track, CancellationToken ct = default)
    {
        if (track.Mid.Length == 0)
            return null;

        try
        {
            var legacy = await GetLyricLegacyAsync(track.Mid, ct);
            if (!string.IsNullOrWhiteSpace(legacy))
                return legacy;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or QQMusicException)
        {
            // 换下一个入口。
        }

        try
        {
            return await GetLyricRpcAsync(track, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or QQMusicException)
        {
            return null;
        }
    }

    private static async Task<string?> GetLyricLegacyAsync(string mid, CancellationToken ct)
    {
        var url = "https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg"
                  + $"?songmid={Uri.EscapeDataString(mid)}&g_tk=5381&format=json"
                  + "&inCharset=utf8&outCharset=utf-8&nobase64=1";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
        req.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/portal/player.html");

        using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        res.EnsureSuccessStatusCode();

        var body = await res.Content.ReadAsStringAsync(ct);
        body = UnwrapJsonp(body);

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("lyric", out var lyric) ||
            lyric.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return NormalizeLyric(lyric.GetString());
    }

    private static async Task<string?> GetLyricRpcAsync(Track track, CancellationToken ct)
    {
        var param = new JsonObject
        {
            ["songMID"] = track.Mid,
            ["songID"] = track.Id.ToString(),
            ["format"] = 1,
        };

        var data = await RpcAsync("music.musichallSong.PlayLyricInfo", "GetPlayLyricInfo", param, ct: ct);
        if (!data.TryGetProperty("lyric", out var lyric) || lyric.ValueKind != JsonValueKind.String)
            return null;

        return NormalizeLyric(lyric.GetString());
    }

    /// <summary>有的入口即使带 nobase64 也会回 Base64，按内容判断比按参数判断靠谱。</summary>
    private static string? NormalizeLyric(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var text = raw.Trim();

        // LRC 的第一行一定是 [xx:xx]，不是 [ 开头的就当成 Base64。
        if (!text.StartsWith('['))
        {
            try
            {
                text = Encoding.UTF8.GetString(Convert.FromBase64String(text)).Trim();
            }
            catch (FormatException)
            {
                return null;
            }
        }

        return text.Length == 0 ? null : text;
    }

    /// <summary>legacy 接口在部分 UA 下会包一层 <c>MusicJsonCallback(...)</c>。</summary>
    private static string UnwrapJsonp(string body)
    {
        var text = body.Trim();
        var open = text.IndexOf('(');
        var close = text.LastIndexOf(')');
        return text.StartsWith("MusicJsonCallback", StringComparison.Ordinal) && open > 0 && close > open
            ? text[(open + 1)..close]
            : text;
    }
}
