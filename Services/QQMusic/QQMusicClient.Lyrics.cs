using System;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Lunote.Models;

namespace Lunote.Services.QQMusic;

/// <summary>一首歌的歌词原文与中文译文. 译文为空表示没有 (中文歌, 纯音乐或接口未提供).</summary>
public sealed record SongLyrics(string Lyric, string? Translation);

/// <summary>
/// 歌词 + 译文. 两个入口都试一遍:
/// <list type="number">
/// <item>musicu 的 <c>GetPlayLyricInfo</c>: 优先用它 -- 只有它能同时带回中文译文, 带 <c>trans=1</c> 时
/// <c>lyric</c> / <c>trans</c> 都是 base64; 注意 <c>songID</c> 必须传 JSON 数字, 传字符串会回 10006 参数错误;</item>
/// <item>legacy <c>fcg_query_lyric_new.fcg</c>: 不用登录, 回包最干净, 但实测 <c>trans</c> 恒为空,
/// 拿不到译文, 只在 RPC 失败时兜底原文.</item>
/// </list>
/// 拿不到歌词不是错误: 纯音乐, 没有版权, 接口抽风都会走到这里,
/// 界面按 '无歌词' 处理就行, 不该弹错误.
/// </summary>
public sealed partial class QQMusicClient
{
    /// <summary>取一首歌的 LRC 原文; 取不到返回 null. 需要译文请用 <see cref="GetLyricsAsync"/>.</summary>
    public static async Task<string?> GetLyricAsync(Track track, CancellationToken ct = default)
        => (await GetLyricsAsync(track, ct))?.Lyric;

    /// <summary>一次取回一首歌的歌词原文与中文译文; 取不到歌词返回 null.</summary>
    public static async Task<SongLyrics?> GetLyricsAsync(Track track, CancellationToken ct = default)
    {
        if (track.Mid.Length == 0)
            return null;

        try
        {
            var rpc = await GetLyricsRpcAsync(track, ct);
            if (rpc is not null)
                return rpc;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or QQMusicException)
        {
            // RPC 被拒或抽风, 退回 legacy 只取原文.
        }

        try
        {
            return await GetLyricsLegacyAsync(track.Mid, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or QQMusicException)
        {
            return null;
        }
    }

    private static async Task<SongLyrics?> GetLyricsRpcAsync(Track track, CancellationToken ct)
    {
        var param = new JsonObject
        {
            ["songMID"] = track.Mid,
            // 必须是数字: 传字符串时接口回 10006, 整个 data 为空.
            ["songID"] = track.Id,
            ["format"] = 1,
            // 带 trans=1 才会附上译文; 此时 lyric / trans 都会被接口改成 base64.
            ["trans"] = 1,
        };

        var data = await RpcAsync("music.musichallSong.PlayLyricInfo", "GetPlayLyricInfo", param, ct: ct);
        var lyric = data.TryGetProperty("lyric", out var lyricEl) && lyricEl.ValueKind == JsonValueKind.String
            ? NormalizeLyric(lyricEl.GetString())
            : null;
        if (lyric is null)
            return null;

        var trans = data.TryGetProperty("trans", out var transEl) && transEl.ValueKind == JsonValueKind.String
            ? NormalizeLyric(transEl.GetString())
            : null;

        return new SongLyrics(lyric, trans);
    }

    private static async Task<SongLyrics?> GetLyricsLegacyAsync(string mid, CancellationToken ct)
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

        var text = NormalizeLyric(lyric.GetString());
        if (text is null)
            return null;

        // legacy 的 trans 目前实测恒为空, 这里顺手读一下, 将来接口恢复也能直接带上.
        var translation = doc.RootElement.TryGetProperty("trans", out var trans) &&
                          trans.ValueKind == JsonValueKind.String
            ? NormalizeLyric(trans.GetString())
            : null;

        return new SongLyrics(text, translation);
    }

    /// <summary>有的入口即使带 nobase64 也会回 Base64, 按内容判断比按参数判断靠谱.</summary>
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

    /// <summary>legacy 接口在部分 UA 下会包一层 <c>MusicJsonCallback(...)</c>.</summary>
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
