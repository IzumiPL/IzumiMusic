using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Lunote.Models;

namespace Lunote.Services.QQMusic;

/// <summary>专辑搜索结果里的一项.</summary>
public sealed record AlbumSearchResult(
    long Id, string Mid, string Name, string Artist, string CoverUrl, int SongCount, string ReleaseDate);

/// <summary>歌手搜索结果里的一项.</summary>
public sealed record SingerSearchResult(
    long Id, string Mid, string Name, string AvatarUrl, int SongCount, int AlbumCount, int MvCount);

/// <summary>歌手歌曲的一页: 本页曲目 + 接口报的总数 (0 表示没给).</summary>
public sealed record SingerSongsPage(IReadOnlyList<Track> Tracks, int Total);

/// <summary>
/// 除歌曲外的搜索类型: 专辑 / 歌单 / 歌手.
///
/// 和 <see cref="SearchSongsAsync"/> 共用 <c>DoSearchForQQMusicDesktop</c> 与同一条限流闸门
/// (<c>SearchGate</c>), 只是 <c>search_type</c> 不同: 0 歌曲, 1 歌手, 2 专辑, 3 歌单.
/// 回包结构统一是 <c>body.{key}.list</c>, 只是 <c>key</c> 分别是 album / singer / songlist.
/// 老接口 <c>client_search_cp</c> 只给歌曲留了兜底, 这里三类失败就直接抛给页面显示.
/// </summary>
public sealed partial class QQMusicClient
{
    private const int SearchTypeSinger = 1;
    private const int SearchTypeAlbum = 2;
    private const int SearchTypePlaylist = 3;

    /// <summary>搜专辑. 分页参数和 <see cref="SearchSongsAsync"/> 一致, 单页最多 20 张.</summary>
    public static Task<IReadOnlyList<AlbumSearchResult>> SearchAlbumsAsync(
        string query, int limit = 20, int page = 1, CancellationToken ct = default)
        => SearchTypedAsync(query, limit, page, SearchTypeAlbum, "album", ParseAlbumSearch, ct);

    /// <summary>搜歌单. 返回的 <see cref="DiscoverPlaylist"/> 和首页歌单卡共用一份结构.</summary>
    public static Task<IReadOnlyList<DiscoverPlaylist>> SearchPlaylistsAsync(
        string query, int limit = 20, int page = 1, CancellationToken ct = default)
        => SearchTypedAsync(query, limit, page, SearchTypePlaylist, "songlist", ParsePlaylistSearch, ct);

    /// <summary>搜歌手.</summary>
    public static Task<IReadOnlyList<SingerSearchResult>> SearchSingersAsync(
        string query, int limit = 20, int page = 1, CancellationToken ct = default)
        => SearchTypedAsync(query, limit, page, SearchTypeSinger, "singer", ParseSingerSearch, ct);

    /// <summary>
    /// 歌手的热门歌曲 (按热度排). 走 <c>musichall.song_list_server/GetSingerSongList</c>,
    /// 回包里的 <c>songList</c> 每项是 <c>{ songInfo: Track }</c>, <see cref="ToTracks"/> 认得出这层包装.
    /// </summary>
    public static async Task<SingerSongsPage> GetSingerSongsAsync(
        string singerMid, int begin = 0, int num = 50, CancellationToken ct = default)
    {
        if (singerMid.Length == 0)
            return new SingerSongsPage([], 0);

        var param = new JsonObject
        {
            ["singermid"] = singerMid,
            ["begin"] = Math.Max(0, begin),
            ["num"] = Math.Clamp(num, 1, 100),
        };
        var data = await RpcAsync("musichall.song_list_server", "GetSingerSongList", param, ct: ct);

        var total = (int)Math.Max(0, Number(data, "totalNum"));
        if (!data.TryGetProperty("songList", out var list) || list.ValueKind != JsonValueKind.Array)
            return new SingerSongsPage([], total);

        return new SingerSongsPage(ToTracks(list), total);
    }

    private static async Task<IReadOnlyList<T>> SearchTypedAsync<T>(
        string query, int limit, int page, int searchType, string bodyKey,
        Func<JsonElement, IReadOnlyList<T>> parse, CancellationToken ct)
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

            // 登录态优先: 和歌曲搜索一样, 搜不到时接口可能回 is_filter=-9,
            // 所以空结果也要退回匿名再确认一次.
            if (IsLoggedIn)
            {
                try
                {
                    var authedBody = await SearchDesktopBodyAsync(query, limit, page, searchType, authenticated: true, ct);
                    var authed = ParseSearchList(authedBody, bodyKey, parse);
                    if (authed.Count > 0)
                        return authed;
                }
                catch (Exception ex) when (ex is QQMusicException or HttpRequestException)
                {
                    // 凭证过期 / 风控: 继续走匿名路径.
                }
            }

            var body = await SearchDesktopBodyAsync(query, limit, page, searchType, authenticated: false, ct);
            return ParseSearchList(body, bodyKey, parse);
        }
        finally
        {
            SearchGate.Release();
        }
    }

    private static async Task<JsonElement> SearchDesktopBodyAsync(
        string query, int limit, int page, int searchType, bool authenticated, CancellationToken ct)
    {
        var param = new JsonObject
        {
            ["query"] = query,
            ["search_type"] = searchType,
            ["num_per_page"] = Math.Clamp(limit, 1, 20),
            ["page_num"] = Math.Max(1, page),
        };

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

        if (data.TryGetProperty("code", out var bizCode) && bizCode.GetInt32() != 0)
            throw new QQMusicException($"搜索被拒绝：code={bizCode.GetInt32()}", bizCode.GetInt32());

        return data.TryGetProperty("body", out var bodyEl) && bodyEl.ValueKind == JsonValueKind.Object
            ? bodyEl.Clone()
            : default;
    }

    private static IReadOnlyList<T> ParseSearchList<T>(
        JsonElement body, string bodyKey, Func<JsonElement, IReadOnlyList<T>> parse)
    {
        if (body.ValueKind != JsonValueKind.Object ||
            !body.TryGetProperty(bodyKey, out var section) || section.ValueKind != JsonValueKind.Object ||
            !section.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
            return [];

        return parse(list);
    }

    private static IReadOnlyList<AlbumSearchResult> ParseAlbumSearch(JsonElement list)
    {
        var result = new List<AlbumSearchResult>(list.GetArrayLength());
        foreach (var item in list.EnumerateArray())
        {
            var mid = Text(item, "albumMID", "albumMid", "albummid", "mid") ?? "";
            var name = Text(item, "albumName", "albumname", "name", "title") ?? "";
            if (mid.Length == 0 || name.Length == 0)
                continue;

            result.Add(new AlbumSearchResult(
                Number(item, "albumID", "albumid", "id"),
                mid,
                name,
                JoinSingerNames(item, "singerName", "singername"),
                Https(Text(item, "albumPic", "albumpic", "cover") ?? ""),
                (int)Number(item, "song_count", "songcount", "song_num"),
                Text(item, "publicTime", "publictime", "release_date") ?? ""));
        }
        return result;
    }

    private static IReadOnlyList<DiscoverPlaylist> ParsePlaylistSearch(JsonElement list)
    {
        var result = new List<DiscoverPlaylist>(list.GetArrayLength());
        foreach (var item in list.EnumerateArray())
        {
            var id = Number(item, "dissid", "dissId", "id");
            var name = Text(item, "dissname", "diss_name", "name", "title") ?? "";
            if (id <= 0 || name.Length == 0)
                continue;

            var creator = item.TryGetProperty("creator", out var c) && c.ValueKind == JsonValueKind.Object
                ? Text(c, "name", "nick") ?? ""
                : "";

            result.Add(new DiscoverPlaylist(
                id,
                name,
                Https(Text(item, "imgurl", "imgUrl", "cover") ?? ""),
                Number(item, "listennum", "listen_num"),
                creator));
        }
        return result;
    }

    private static IReadOnlyList<SingerSearchResult> ParseSingerSearch(JsonElement list)
    {
        var result = new List<SingerSearchResult>(list.GetArrayLength());
        foreach (var item in list.EnumerateArray())
        {
            var mid = Text(item, "singerMID", "singerMid", "singermid", "mid") ?? "";
            var name = Text(item, "singerName", "singername", "name", "title") ?? "";
            if (mid.Length == 0 || name.Length == 0)
                continue;

            result.Add(new SingerSearchResult(
                Number(item, "singerID", "singerid", "id"),
                mid,
                name,
                Https(Text(item, "singerPic", "singerpic", "pic") ?? ""),
                (int)Number(item, "songNum", "songnum", "song_count"),
                (int)Number(item, "albumNum", "albumnum", "album_count"),
                (int)Number(item, "mvNum", "mvnum")));
        }
        return result;
    }

    private static string JoinSingerNames(JsonElement item, params string[] fallbackKeys)
    {
        if (item.TryGetProperty("singer_list", out var singers) && singers.ValueKind == JsonValueKind.Array)
        {
            var names = new List<string>();
            foreach (var singer in singers.EnumerateArray())
            {
                var name = Text(singer, "name", "title") ?? "";
                if (name.Length > 0)
                    names.Add(name);
            }
            if (names.Count > 0)
                return string.Join("/", names);
        }

        return Text(item, fallbackKeys) ?? "";
    }
}
