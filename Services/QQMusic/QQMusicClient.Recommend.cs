using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Lunote.Models;

namespace Lunote.Services.QQMusic;

/// <summary>推荐流里的一个模块：接口给的个性化标题 + 一批歌。</summary>
public sealed record RecommendSection(string Title, IReadOnlyList<Track> Tracks)
{
    public bool HasTracks => Tracks.Count > 0;
}

/// <summary>
/// 首页 '听xxx的也在听' 模块: 账号最近常听的那首 / 那位 (Seed) + 按账号画像推的一批单曲.
/// Seed 为空表示没抽中带种子名字的模块, 由界面自己决定退回哪个标题.
/// </summary>
public sealed record AlsoListeningResult(string Seed, IReadOnlyList<Track> Tracks)
{
    public bool HasTracks => Tracks.Count > 0;
}

/// <summary>发现页的一张歌单卡片。</summary>
public sealed record DiscoverPlaylist(long DissId, string Name, string CoverUrl, long PlayCount, string Creator)
{
    public bool HasCover => CoverUrl.Length > 0;

    /// <summary>播放量按中文习惯折成「万 / 亿」，太长会挤掉歌单名。</summary>
    public string PlayText => PlayCount switch
    {
        >= 100_000_000 => $"{PlayCount / 100_000_000.0:F1} 亿",
        >= 10_000 => $"{PlayCount / 10_000.0:F0} 万",
        > 0 => PlayCount.ToString(),
        _ => "",
    };
}

/// <summary>买过的一张数字专辑。</summary>
public sealed record PurchasedAlbum(string AlbumMid, string Name, string Artist, string CoverUrl, int SongCount)
{
    public string CoverUrlOf(int size) => AlbumMid.Length == 0
        ? ""
        : $"https://y.gtimg.cn/music/photo_new/T002R{size}x{size}M000{AlbumMid}.jpg";

    public bool HasCover => AlbumMid.Length > 0;

    public string SongCountText => SongCount > 0 ? $"{SongCount} 首" : "";
}

/// <summary>
/// 首页那套「按账号推荐」的数据来源。
///
/// 三类接口各管一件事：
/// <list type="bullet">
/// <item><c>get_recommend_feed</c>：手机端的首页推荐流，模块化返回单曲 / 歌单 / 播客。
///   它的单曲卡片只给 songId、不给 songmid，所以还要再用 <c>fcg_play_single_song</c>
///   按 id 批量换回完整曲目——没有 mid 就取不到播放地址。</item>
/// <item><c>fcg_get_diss_by_tag</c>：热门歌单，网页版「歌单广场」那个接口，字段稳定。</item>
/// <item><c>fcg_get_order</c>（type=1）：已购数字专辑，和已购单曲共用一套翻页逻辑。</item>
/// </list>
/// </summary>
public sealed partial class QQMusicClient
{
    /// <summary>
    /// 推荐流的一屏。返回的模块可能一个都没有（接口抽风 / 新号没画像），
    /// 调用方按空处理即可。
    /// </summary>
    public static async Task<IReadOnlyList<RecommendSection>> GetRecommendSectionsAsync(
        int page = 0, int size = 20, CancellationToken ct = default)
    {
        JsonElement data;
        try
        {
            data = await RpcAsync(
                "music.recommend.RecommendFeed",
                "get_recommend_feed",
                new JsonObject { ["page"] = page, ["size"] = size },
                Account is { } s ? AuthComm() : null,
                cookie: Account?.Cookie,
                ct: ct);
        }
        catch (Exception ex) when (ex is QQMusicException or HttpRequestException or JsonException)
        {
            return [];
        }

        if (!data.TryGetProperty("v_shelf", out var shelf) || shelf.ValueKind != JsonValueKind.Array)
            return [];

        var nick = Account?.Nickname is { Length: > 0 } n ? n : "你";
        var sections = new List<RecommendSection>();

        foreach (var module in shelf.EnumerateArray())
        {
            // style：0 播客、1 单曲、2 首屏快捷入口。只有 1 是能直接播的歌。
            if (!module.TryGetProperty("style", out var styleEl) || styleEl.ValueKind != JsonValueKind.Number)
                continue;
            if (styleEl.GetInt32() != 1)
                continue;

            var title = SectionTitle(module, nick);
            var ids = SongIdsFromModule(module);
            if (ids.Count == 0)
                continue;

            var tracks = await GetTracksByIdsAsync(ids, ct);
            if (tracks.Count > 0)
                sections.Add(new RecommendSection(title, tracks));
        }

        return sections;
    }

    /// <summary>
    /// 首页「今日为你推荐」：推荐流里的歌单卡。
    ///
    /// 和歌单广场（<see cref="GetDiscoverPlaylistsAsync"/>）不是一回事——广场按热度排全站歌单，
    /// 这里是首页信息流按账号画像推的那几张；未登录也照样有，只是退化成通用推荐。
    ///
    /// comm 必须写 <c>ct=20 / cv=13020008</c>（手机端首页的身份）：换成 PC 的 ct=11
    /// 拿到的是另一套结构，几乎不含歌单卡。所以这里单独拼一份 comm，不复用 AuthComm。
    ///
    /// <paramref name="page"/> 是信息流的页：首页「换一批」往后翻，内容才会真的换。
    /// </summary>
    public static async Task<IReadOnlyList<DiscoverPlaylist>> GetRecommendedPlaylistsAsync(
        int page = 1, CancellationToken ct = default)
    {
        var comm = new JsonObject
        {
            ["ct"] = 20,
            ["cv"] = 13020008,
            ["format"] = "json",
        };

        if (Account is { } s)
        {
            comm["qq"] = s.Uin;
            comm["authst"] = s.Key;
            comm["tmeLoginType"] = s.LoginType;
        }

        JsonElement data;
        try
        {
            data = await RpcAsync(
                "music.recommend.RecommendFeed",
                "get_recommend_feed",
                new JsonObject
                {
                    // 第一页要 direction=0，翻页要 1，否则接口会把同一屏再给一次。
                    ["direction"] = page <= 1 ? 0 : 1,
                    ["page"] = Math.Max(1, page),
                    ["s_num"] = 0,
                    ["v_cache"] = new JsonArray(),
                },
                comm,
                cookie: Account?.Cookie,
                ct: ct);
        }
        catch (Exception ex) when (ex is QQMusicException or HttpRequestException or JsonException)
        {
            return [];
        }

        if (!data.TryGetProperty("v_shelf", out var shelves) || shelves.ValueKind != JsonValueKind.Array)
            return [];

        var result = new List<DiscoverPlaylist>();
        var seen = new HashSet<long>();

        foreach (var shelf in shelves.EnumerateArray())
        {
            if (!shelf.TryGetProperty("v_niche", out var niches) || niches.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var niche in niches.EnumerateArray())
            {
                if (!niche.TryGetProperty("v_card", out var cards) || cards.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var card in cards.EnumerateArray())
                {
                    // type=500 里还混着每日推荐、导航卡：只有 subtype=0 且 jumptype=10014
                    // 才是能当普通歌单打开的那张，其余点进去是别的页面。
                    if (Number(card, "type") != 500
                        || Number(card, "subtype") != 0
                        || Number(card, "jumptype") != 10014)
                        continue;

                    var dissId = Number(card, "id");
                    var name = Text(card, "title", "name") ?? "";
                    if (dissId <= 0 || name.Length == 0 || !seen.Add(dissId))
                        continue;

                    // 封面只有 /300 这一档能用（改成 /500 会回 400），卡片显示 142，2 倍屏够用。
                    var cover = Https(Text(card, "cover", "img") ?? "");
                    result.Add(new DiscoverPlaylist(dissId, name, cover, Number(card, "cnt", "count"), ""));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// '听xxx的也在听': 走推荐流 (<c>get_recommend_feed</c>, 带账号身份).
    ///
    /// 推荐流每次从若干单曲模块里随机返一款: 标题模板可能是 '听{String}的也在听',
    /// '听{String}也会喜欢', 也可能是 '从你的红心歌曲开始探索' 这类不带种子名字的款.
    /// 这里两路并发重试几轮, 抽中带 '听' 前缀模板的款就返回它的 title_content 作种子;
    /// 都没抽中时退回任意一个单曲模块 (Seed 留空), 保证 '按账号推荐' 这块不至于空着.
    /// 未登录时不发请求: 匿名推荐流只有引导登录的 style=0 模块, 没有单曲可推.
    /// </summary>
    public static async Task<AlsoListeningResult?> GetAlsoListeningAsync(CancellationToken ct = default)
    {
        if (Account is not { } session)
            return null;

        var cookie = session.Cookie;
        List<long>? fallbackIds = null;

        for (var round = 0; round < 4; round++)
        {
            ct.ThrowIfCancellationRequested();

            var shelves = await Task.WhenAll(
                TryFetchRecommendShelfAsync(cookie, ct),
                TryFetchRecommendShelfAsync(cookie, ct));

            foreach (var shelf in shelves)
            {
                if (shelf is not { } modules)
                    continue;

                foreach (var module in modules.EnumerateArray())
                {
                    if (Number(module, "style") != 1)
                        continue;

                    var ids = SongIdsFromModule(module);
                    if (ids.Count == 0)
                        continue;

                    fallbackIds ??= ids;

                    var seed = (Text(module, "title_content") ?? "").Trim();
                    var template = Text(module, "title_template") ?? "";
                    if (seed.Length == 0 || !template.Contains("听「", StringComparison.Ordinal))
                        continue;

                    var tracks = await ResolveTracksAsync(ids, ct);
                    if (tracks.Count > 0)
                        return new AlsoListeningResult(seed, tracks);
                }
            }
        }

        if (fallbackIds is null)
            return null;

        var fallback = await ResolveTracksAsync(fallbackIds, ct);
        return fallback.Count > 0 ? new AlsoListeningResult("", fallback) : null;
    }

    private static async Task<JsonElement?> TryFetchRecommendShelfAsync(string cookie, CancellationToken ct)
    {
        try
        {
            // comm 每次新建: JsonNode 不能同时挂到多个请求体上, 并发两路时共用会抛节点已有父级.
            var data = await RpcAsync(
                "music.recommend.RecommendFeed",
                "get_recommend_feed",
                new JsonObject { ["page"] = 0, ["size"] = 20 },
                AuthComm(),
                cookie: cookie,
                ct: ct);

            if (data.TryGetProperty("v_shelf", out var shelf) && shelf.ValueKind == JsonValueKind.Array)
                return shelf.Clone();
        }
        catch (Exception ex) when (ex is QQMusicException or HttpRequestException or JsonException)
        {
            // 单路失败不打断另一路和下一轮重试.
        }

        return null;
    }

    private static async Task<IReadOnlyList<Track>> ResolveTracksAsync(List<long> ids, CancellationToken ct)
    {
        var tracks = await GetTracksByIdsAsync(ids, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<Track>(tracks.Count);
        foreach (var track in tracks)
        {
            if (track.Mid.Length > 0 && seen.Add(track.Mid))
                result.Add(track);
        }
        return result;
    }

    /// <summary>取一个模块卡片里的 type=200 单曲 id 列表.</summary>
    private static List<long> SongIdsFromModule(JsonElement module)
    {
        var ids = new List<long>();
        if (!module.TryGetProperty("v_niche", out var niches) || niches.ValueKind != JsonValueKind.Array)
            return ids;

        foreach (var niche in niches.EnumerateArray())
        {
            if (!niche.TryGetProperty("v_card", out var cards) || cards.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var card in cards.EnumerateArray())
            {
                // type=200 才是单曲, 其余是歌单 / 专辑 / 播客.
                if (Number(card, "type") != 200)
                    continue;

                var id = Number(card, "id");
                if (id > 0 && !ids.Contains(id))
                    ids.Add(id);
            }
        }
        return ids;
    }

    /// <summary>
    /// 模块标题。<c>title_template</c> 里带 <c>{String}</c> 占位（客户端会填昵称），
    /// 我们这边用账号昵称替换；没昵称就退成「你」，读起来仍然通顺。
    /// </summary>
    private static string SectionTitle(JsonElement module, string nick)
    {
        var content = Text(module, "title_content") ?? "";
        if (content.Length > 0)
            return content;

        var template = (Text(module, "title_template") ?? "")
            .Replace("{String}", nick)
            .Trim();
        return template.Length > 0 ? template : "为你推荐";
    }

    /// <summary>
    /// 按 songId 批量换完整曲目。
    ///
    /// <c>fcg_play_single_song</c> 接受逗号分隔的 id 列表（实测几十个没问题），
    /// 回包里 mid / album.mid / file.media_mid 都在，正好喂给 <see cref="ParseTrack"/>。
    /// 推荐流的卡片没有 mid，这一步是绕不开的。
    /// </summary>
    public static async Task<IReadOnlyList<Track>> GetTracksByIdsAsync(
        IEnumerable<long> ids, CancellationToken ct = default)
    {
        var all = new List<Track>();
        var pending = ids.Where(id => id > 0).Distinct().ToList();

        // 一次塞太多会被网关截断，分批更稳。
        const int batch = 40;
        for (var start = 0; start < pending.Count; start += batch)
        {
            var chunk = pending.Skip(start).Take(batch).Select(id => id.ToString());
            var url = "https://c.y.qq.com/v8/fcg-bin/fcg_play_single_song.fcg"
                      + $"?songid={string.Join(",", chunk)}"
                      + "&format=json&platform=yqq.json&needNewCode=0&inCharset=utf8&outCharset=utf-8";

            JsonElement? root;
            try
            {
                root = await GetJsonAsync(url, Account?.Cookie, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or QQMusicException)
            {
                continue;
            }

            if (root is not { } r || !r.TryGetProperty("data", out var list)
                || list.ValueKind != JsonValueKind.Array)
                continue;

            all.AddRange(ToTracks(list));
        }

        return all;
    }

    /// <summary>
    /// 热门歌单（首页「为你推荐」「精选歌单」两行都用它）。
    /// <c>categoryId=10000000</c> 是「全部」，<c>sortId=5</c> 是「按热度」，
    /// 和网页版歌单广场的默认视图一致。
    ///
    /// <paramref name="start"/> 是这批的起始位次：首页拿两段互不重叠的窗口当两个模块，
    /// 「换一批」时把窗口往后挪，内容才会真的变。
    /// </summary>
    public static async Task<IReadOnlyList<DiscoverPlaylist>> GetDiscoverPlaylistsAsync(
        int count = 20, CancellationToken ct = default, int start = 0)
    {
        var num = Math.Clamp(count, 1, 60);
        var sin = Math.Max(0, start);
        var url = "https://c.y.qq.com/splcloud/fcgi-bin/fcg_get_diss_by_tag.fcg"
                  + $"?categoryId=10000000&sortId=5&sin={sin}&ein={sin + num - 1}"
                  + "&format=json&platform=yqq.json&needNewCode=0&inCharset=utf8&outCharset=utf-8";

        JsonElement? root;
        try
        {
            root = await GetJsonAsync(url, Account?.Cookie, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or QQMusicException)
        {
            return [];
        }

        if (root is not { } r || !r.TryGetProperty("data", out var data)
            || !data.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
            return [];

        var result = new List<DiscoverPlaylist>(list.GetArrayLength());
        foreach (var item in list.EnumerateArray())
        {
            var dissId = Number(item, "dissid", "dissId");
            var name = Text(item, "dissname", "diss_name", "name") ?? "";
            if (dissId <= 0 || name.Length == 0)
                continue;

            var cover = Https(Text(item, "imgurl", "imgUrl", "pic") ?? "");
            // 封面源图只认 /300：qpic 的 music_cover 把 /300 改成 /500 会回 400，
            // 所以这里不能动它。卡片显示 142，2 倍屏要 284，300 的图刚好够。
            cover = cover.Replace("R300x300", "R500x500");

            var play = Number(item, "listennum", "listen_num", "playcount");
            var creator = "";
            if (item.TryGetProperty("creator", out var c) && c.ValueKind == JsonValueKind.Object)
                creator = Text(c, "name", "nick") ?? "";

            result.Add(new DiscoverPlaylist(dissId, name, cover, play, creator));
        }
        return result;
    }

    /// <summary>
    /// 已购数字专辑。和已购单曲共用 <c>fcg_get_order</c>，只是 <c>type=1</c>、
    /// 列表字段叫 <c>albumlist</c>。没买过的账号这里会是空的，不算失败。
    /// </summary>
    public static async Task<IReadOnlyList<PurchasedAlbum>> GetPurchasedAlbumsAsync(
        CancellationToken ct = default)
    {
        if (Account is not { } s)
            return [];

        const int pageSize = 50;
        var all = new List<PurchasedAlbum>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var start = 0; start < 5000; start += pageSize)
        {
            JsonElement? data;
            try
            {
                data = await PurchasedPageAsync(s, "1", "albumlist", start, pageSize, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or QQMusicException)
            {
                break;
            }

            if (data is not { } root)
                break;

            var total = Number(root, "total");

            if (!root.TryGetProperty("albumlist", out var albums) || albums.ValueKind != JsonValueKind.Array)
                break;

            var page = ParseAlbums(albums);
            foreach (var album in page)
            {
                if (album.AlbumMid.Length > 0 && seen.Add(album.AlbumMid))
                    all.Add(album);
            }

            if (page.Count == 0 || all.Count >= total)
                break;
        }

        return all;
    }

    /// <summary>
    /// 一张专辑的曲目。已购专辑点开就整张播，所以这个接口是必须的——
    /// 订单接口只给专辑本身，不给曲目。
    /// </summary>
    public static async Task<IReadOnlyList<Track>> GetAlbumSongsAsync(
        string albumMid, CancellationToken ct = default)
    {
        if (albumMid.Length == 0)
            return [];

        var url = "https://c.y.qq.com/v8/fcg-bin/fcg_v8_album_info_cp.fcg"
                  + $"?albummid={albumMid}&song_begin=0&song_num=200"
                  + "&format=json&platform=yqq.json&needNewCode=0&inCharset=utf8&outCharset=utf-8";

        JsonElement? root;
        try
        {
            root = await GetJsonAsync(url, Account?.Cookie, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or QQMusicException)
        {
            return [];
        }

        if (root is not { } r || !r.TryGetProperty("data", out var data)
            || !data.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
            return [];

        return ToTracks(list);
    }

    /// <summary>
    /// 已购专辑的字段名各版本不一样（网页版给 albummid，手机端给 mid），
    /// 这里按别名表宽松解析，认不出 mid 的条目直接丢掉——没有 mid 就无法取封面。
    /// </summary>
    private static List<PurchasedAlbum> ParseAlbums(JsonElement list)
    {
        var result = new List<PurchasedAlbum>(list.GetArrayLength());
        foreach (var item in list.EnumerateArray())
        {
            var mid = Text(item, "albummid", "album_mid", "albumMid", "mid") ?? "";
            if (mid.Length == 0)
                continue;

            var name = Text(item, "albumname", "album_name", "name", "title") ?? "";
            var artist = "";
            if (item.TryGetProperty("singer", out var singers) && singers.ValueKind == JsonValueKind.Array)
            {
                artist = string.Join(" / ", singers.EnumerateArray()
                    .Select(x => Text(x, "name", "singername") ?? "")
                    .Where(x => x.Length > 0));
            }
            if (artist.Length == 0)
                artist = Text(item, "singername", "singer_name") ?? "";

            var count = (int)Number(item, "songnum", "song_cnt", "song_num", "num");
            result.Add(new PurchasedAlbum(mid, name, artist, "", count));
        }
        return result;
    }
}
