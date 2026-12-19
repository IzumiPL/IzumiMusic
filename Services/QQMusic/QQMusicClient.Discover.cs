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

/// <summary>榜单目录里的一项。"巅峰榜·热歌" 这类。</summary>
public sealed record ToplistEntry(int Id, string Name, string Caption)
{
    public override string ToString() => Name;
}

/// <summary>
/// 排行榜目录里的一张榜。卡片要显示的两种封面（小方图 / 海报大图）、播放量、
/// 更新日期和前三首都由 GetAll 接口一次带回，不用每张榜再单独打请求。
/// </summary>
public sealed record ToplistInfo(
    int Id, string Name, string Group, string ThumbUrl, string PosterUrl,
    long ListenCount, string UpdateDate, IReadOnlyList<ToplistPreviewSong> TopSongs)
{
    public ToplistEntry Entry => new(Id, Name, Group);
}

/// <summary>排行榜目录的一个分组：巅峰榜 / 地区榜 / 特色榜 / 全球榜。</summary>
public sealed record ToplistDirectoryGroup(string Name, IReadOnlyList<ToplistInfo> Toplists);

/// <summary>榜单卡片上展示的一首预览歌。</summary>
public sealed record ToplistPreviewSong(string Title, string Artist);

/// <summary>我的歌单里的一项。<paramref name="DirId"/> 只在删除歌单时用得上。</summary>
public sealed record PlaylistBrief(
    long DissId, string Name, int SongCount, string CoverUrl, bool IsFavorite, long DirId = 0)
{
    public string CountText => SongCount > 0 ? $"{SongCount} 首" : "";

    public bool HasCover => CoverUrl.Length > 0;
}

/// <summary>
/// 发现页 / 我的音乐那几页的数据来源。
///
/// 全部挂在 <see cref="QQMusicClient"/> 的 partial 上，是为了复用它的
/// <c>RpcAsync</c>、<c>ParseTrack</c> 与 Cookie —— 这些解析细节没必要再抄一遍。
///
/// 三类接口混着用：
/// <list type="bullet">
/// <item>musicu.fcg 的 JSON-RPC（每日推荐、我喜欢、建歌单、歌单列表）；</item>
/// <item><c>c.y.qq.com</c> 上的老 CGI（榜单、歌单详情、已购订单）——它们只认 GET + query，
///       但不用签名、字段稳定，是目前唯一还能用的入口。</item>
/// </list>
/// </summary>
public sealed partial class QQMusicClient
{
    /// <summary>
    /// 榜单目录。原本有个 <c>fcg_v8_toplist_opt.fcg</c> 能一次拉全，现在回空包，
    /// 所以把官方巅峰榜的固定 ID 写死在这里——这些 ID 十年没变过。
    /// </summary>
    public static IReadOnlyList<ToplistEntry> Toplists { get; } =
    [
        new(26, "热歌榜", "巅峰榜"),
        new(27, "新歌榜", "巅峰榜"),
        new(62, "飙升榜", "巅峰榜"),
        new(4, "流行指数", "巅峰榜"),
        new(5, "内地榜", "地区"),
        new(6, "港台榜", "地区"),
        new(3, "欧美榜", "地区"),
        new(16, "韩国榜", "地区"),
        new(17, "日本榜", "地区"),
    ];

    /// <summary>老 CGI 用的浏览器 UA；musicu 那边是模拟手机客户端，不能混用。</summary>
    private const string WebUserAgent =
        "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36";

    /// <summary>
    /// 加密后的 uin（<c>encrypt_uin</c>）。
    ///
    /// 「我喜欢」的歌单接口要这个值当 <c>enc_host_uin</c>，不然一律回空列表。
    /// 登录响应里没带，但已购订单接口每次都会回，所以顺手缓存一份。
    /// </summary>
    private static string _encryptUin = "";

    /// <summary>
    /// 取一张榜单的歌曲。
    ///
    /// 回包里每首歌被塞在 <c>songlist[].data</c> 下，字段名和搜索结果不一样
    /// （songname / albummid / strMediaMid 都是平铺的），<see cref="ParseTrack"/> 的别名表能接住。
    /// </summary>
    /// <param name="begin">从第几首开始。翻页加载靠它，一次拿 50 首滚动着看。</param>
    public static async Task<IReadOnlyList<Track>> GetToplistSongsAsync(
        int topid, int limit = 60, int begin = 0, CancellationToken ct = default)
    {
        var root = await GetJsonAsync(ToplistUrl(topid, limit, begin), Account?.Cookie, ct);
        if (root is null || !root.Value.TryGetProperty("songlist", out var list)
            || list.ValueKind != JsonValueKind.Array)
            return [];

        return ToTracks(list);
    }

    /// <summary>
    /// 全部榜单目录（分组）：一次带回每张榜的两种封面、播放量、更新日期与前三首。
    ///
    /// 走 musicu 的 <c>musicToplist.ToplistInfoServer/GetAll</c>——老目录接口
    /// <c>fcg_v8_toplist_opt.fcg</c> 已经回空包，这个模块还在正常返回四组榜。
    /// <c>frontPicUrl</c> 是 300 的小方图（顶部精选卡），<c>headPicUrl</c> 是 500 的
    /// 大海报（「全部榜单」卡片），两者都存下来按位置取用。
    /// </summary>
    public static async Task<IReadOnlyList<ToplistDirectoryGroup>> GetToplistDirectoryAsync(
        CancellationToken ct = default)
    {
        var data = await RpcAsync("musicToplist.ToplistInfoServer", "GetAll", new JsonObject(), ct: ct);
        if (!data.TryGetProperty("group", out var groups) || groups.ValueKind != JsonValueKind.Array)
            return [];

        var result = new List<ToplistDirectoryGroup>();
        foreach (var group in groups.EnumerateArray())
        {
            if (group.ValueKind != JsonValueKind.Object)
                continue;

            var groupName = Text(group, "groupName") ?? "";
            var list = new List<ToplistInfo>();
            if (group.TryGetProperty("toplist", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                        continue;

                    var id = (int)Number(item, "topId");
                    var title = Text(item, "title") ?? "";
                    if (id == 0 || title.Length == 0)
                        continue;

                    var thumb = Https(Text(item, "frontPicUrl") ?? "");
                    var poster = Https(Text(item, "headPicUrl") ?? "");
                    if (thumb.Length == 0)
                        thumb = poster;
                    if (poster.Length == 0)
                        poster = thumb;

                    var songs = new List<ToplistPreviewSong>(3);
                    if (item.TryGetProperty("song", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var song in arr.EnumerateArray())
                        {
                            if (song.ValueKind != JsonValueKind.Object)
                                continue;
                            var songTitle = Text(song, "title") ?? "";
                            if (songTitle.Length == 0)
                                continue;
                            songs.Add(new ToplistPreviewSong(songTitle, Text(song, "singerName") ?? ""));
                            if (songs.Count == 3)
                                break;
                        }
                    }

                    list.Add(new ToplistInfo(
                        id, title, groupName, thumb, poster,
                        Number(item, "listenNum"),
                        Text(item, "updateTime") ?? "",
                        songs));
                }
            }

            if (list.Count > 0)
                result.Add(new ToplistDirectoryGroup(groupName, list));
        }
        return result;
    }

    /// <summary>老 CGI 榜单接口地址；曲目分页和卡片概览共用。</summary>
    private static string ToplistUrl(int topid, int limit, int begin) =>
        "https://c.y.qq.com/v8/fcg-bin/fcg_v8_toplist_cp.fcg"
        + $"?topid={topid}&format=json&page=detail&type=top"
        + $"&song_begin={Math.Max(0, begin)}&song_num={Math.Clamp(limit, 1, 300)}"
        + "&platform=yqq.json&needNewCode=0";

    /// <summary>
    /// 我的歌单（含「我喜欢」）。需要登录，匿名没有 uin 可查。
    /// </summary>
    public static async Task<IReadOnlyList<PlaylistBrief>> GetMyPlaylistsAsync(CancellationToken ct = default)
    {
        if (Account is not { } s)
            return [];

        var data = await RpcAsync(
            "music.musicasset.PlaylistBaseRead",
            "GetPlaylistByUin",
            new JsonObject { ["uin"] = s.Uin },
            AuthComm(),
            cookie: s.Cookie,
            ct: ct);

        if (!data.TryGetProperty("v_playlist", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<PlaylistBrief>();
        foreach (var item in arr.EnumerateArray())
        {
            var id = Number(item, "tid", "dissid", "dissId");
            var name = Text(item, "dirName", "diss_name", "name") ?? "";
            if (id == 0 || name.Length == 0)
                continue;

            var count = (int)Number(item, "songNum", "songnum", "song_cnt");
            var cover = Text(item, "picUrl", "bigpicUrl", "logo") ?? "";

            // dirId=201 是「我喜欢」这个内置目录，歌曲走另一套接口，界面上单独标一下。
            var dirId = Number(item, "dirId", "dirid");
            var favorite = dirId == 201 || name == "我喜欢";
            list.Add(new PlaylistBrief(id, name, count, Https(cover), favorite, dirId));
        }
        return list;
    }

    /// <summary>
    /// 取一个歌单里的歌。
    ///
    /// 走 <c>fcg_ucc_getcdinfo_byids_cp.fcg</c>，字段稳定、一次性给全。
    /// 「我喜欢」不属于这套接口，调用方要换成 <see cref="GetLikedAsync"/>。
    /// </summary>
    public static async Task<IReadOnlyList<Track>> GetPlaylistSongsAsync(
        long dissId, int limit = 300, CancellationToken ct = default)
    {
        var uin = Account?.Uin ?? "0";
        var url = "https://c.y.qq.com/qzone/fcg-bin/fcg_ucc_getcdinfo_byids_cp.fcg"
                  + $"?type=1&json=1&utf8=1&onlysong=0&format=json&g_tk=5381&loginUin={uin}"
                  + "&hostUin=0&inCharset=utf8&outCharset=utf-8&notice=0&platform=yqq.json&needNewCode=0"
                  + $"&disstid={dissId}&song_num={Math.Clamp(limit, 1, 300)}";

        var root = await GetJsonAsync(url, Account?.Cookie, ct);
        if (root is null || !root.Value.TryGetProperty("cdlist", out var cds)
            || cds.ValueKind != JsonValueKind.Array || cds.GetArrayLength() == 0)
            return [];

        var first = cds[0];
        if (!first.TryGetProperty("songlist", out var songs) || songs.ValueKind != JsonValueKind.Array)
            return [];

        return ToTracks(songs);
    }

    /// <summary>
    /// 「我喜欢」的歌。需要登录。
    ///
    /// 这是唯一能读到该目录的入口：老 CGI 那套 <c>getcdinfo</c> 对它一律回空数组。
    /// <c>enc_host_uin</c> 缺了同样回空，所以先去拿一次（见 <see cref="EnsureEncryptUinAsync"/>）。
    /// </summary>
    public static async Task<IReadOnlyList<Track>> GetLikedAsync(int limit = 300, CancellationToken ct = default)
    {
        if (Account is not { } s)
            return [];

        var enc = await EnsureEncryptUinAsync(ct);
        var param = new JsonObject
        {
            ["disstid"] = 0,
            ["dirid"] = 201,
            ["tag"] = true,
            ["song_begin"] = 0,
            ["song_num"] = Math.Clamp(limit, 1, 300),
            ["userinfo"] = true,
            ["orderlist"] = true,
        };
        if (enc.Length > 0)
            param["enc_host_uin"] = enc;

        var data = await RpcAsync(
            "music.srfDissInfo.DissInfo",
            "CgiGetDiss",
            param,
            AuthComm(),
            cookie: s.Cookie,
            ct: ct);

        if (!data.TryGetProperty("songlist", out var list) || list.ValueKind != JsonValueKind.Array)
            return [];

        return ToTracks(list);
    }

    /// <summary>
    /// 为你推荐：热歌榜里挑一批，再掺一点飙升榜。
    ///
    /// 匿名也能用——这是「没登录也想听点东西」的兜底页，
    /// 所以不依赖任何账号接口。
    /// </summary>
    public static async Task<IReadOnlyList<Track>> GetForYouAsync(CancellationToken ct = default)
    {
        var hot = await GetToplistSongsAsync(26, 40, ct: ct);
        var rising = await GetToplistSongsAsync(62, 25, ct: ct);
        return Mix(hot, rising, 60);
    }

    /// <summary>
    /// 每日推荐：账号的日推歌单（dirid=202），登录后就是官方那 30 首。
    ///
    /// 未登录或接口不通时退回「按日期洗牌榜单」——同一天结果稳定、隔天必变，
    /// 至少不会给一张空页面。
    /// </summary>
    public static async Task<IReadOnlyList<Track>> GetDailyAsync(CancellationToken ct = default)
    {
        if (Account is { } s)
        {
            try
            {
                var data = await RpcAsync(
                    "music.srfDissInfo.aiDissInfo",
                    "uniform_get_Dissinfo",
                    new JsonObject { ["dirid"] = 202, ["optype"] = 3, ["tag"] = 1, ["userinfo"] = 0, ["pic_dpi"] = 300 },
                    AuthComm(),
                    cookie: s.Cookie,
                    ct: ct);

                if (data.TryGetProperty("songlist", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    var official = ToTracks(list);
                    if (official.Count > 0)
                        return official;
                }
            }
            catch (Exception ex) when (ex is QQMusicException or HttpRequestException or JsonException)
            {
                // 日推接口偶尔抽风，别把整页打空，下面退回榜单池。
            }
        }

        var hot = await GetToplistSongsAsync(26, 60, ct: ct);
        var fresh = await GetToplistSongsAsync(27, 60, ct: ct);
        var local = await GetToplistSongsAsync(5, 40, ct: ct);

        var today = DateTime.Now;
        return Mix(hot, [.. fresh, .. local], 30, today.Year * 1000 + today.DayOfYear);
    }

    /// <summary>
    /// 已购音乐（单曲）。
    ///
    /// <c>musicu</c> 上的 <c>PurchaseInfoReader</c> 早就下线了（网关直接 500003），
    /// 但网页版个人中心的订单列表还在：<c>/shop/fcgi-bin/fcg_get_order</c>，
    /// 带 <c>g_tk</c> 签名就能读到全部买过的单曲。
    /// </summary>
    public static async Task<IReadOnlyList<Track>> GetPurchasedAsync(CancellationToken ct = default)
    {
        if (Account is not { } s)
            return [];

        // 单页上限 50：给 60 或 100 接口会直接回 total=0（不是报错，是空包），
        // 所以老老实实按 50 翻页。
        const int pageSize = 50;
        var all = new List<Track>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var start = 0; start < 5000; start += pageSize)
        {
            var data = await PurchasedPageAsync(s, "2", "songlist", start, pageSize, ct);
            if (data is not { } root)
                break;

            var total = Number(root, "total");

            if (!root.TryGetProperty("songlist", out var songs) || songs.ValueKind != JsonValueKind.Array)
                break;

            var page = ToTracks(songs);
            foreach (var t in page)
            {
                if (seen.Add(t.Mid))
                    all.Add(t);
            }

            if (page.Count == 0 || all.Count >= total)
                break;
        }

        return all;
    }

    /// <summary>
    /// 翻一页购买记录。<c>type</c>：1 = 专辑，2 = 单曲。
    /// 回包里顺手把 <c>encrypt_uin</c> 存下来，「我喜欢」要用。
    /// </summary>
    private static async Task<JsonElement?> PurchasedPageAsync(
        AccountSession s, string type, string listKey, int start, int num, CancellationToken ct)
    {
        var token = Hash33(s.Key, 5381).ToString();
        var url = "https://c.y.qq.com/shop/fcgi-bin/fcg_get_order"
                  + "?from=1&cmd=sales_album"
                  + $"&type={type}&uin={s.Uin}&start={Math.Max(0, start)}&num={Math.Clamp(num, 1, 100)}"
                  + "&platform=yqq&ct=24&cv=4747474&inCharset=utf-8&outCharset=utf-8&notice=0&needNewCode=1"
                  + $"&format=json&g_tk={token}&g_tk_new_20200303={token}";

        var root = await GetJsonAsync(url, s.Cookie, ct);
        if (root is null)
            return null;

        if (!root.Value.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return null;

        if (Text(data, "encrypt_uin") is { Length: > 0 } enc)
            _encryptUin = enc;

        // 订单列表是空的时候接口会省掉这个字段，补一个空数组方便调用方统一处理。
        if (!data.TryGetProperty(listKey, out _))
            return null;

        return data;
    }

    /// <summary>拿到（并缓存）encrypt_uin。失败了也不影响别处，只是「我喜欢」可能为空。</summary>
    private static async Task<string> EnsureEncryptUinAsync(CancellationToken ct)
    {
        if (_encryptUin.Length > 0)
            return _encryptUin;

        if (Account is not { } s)
            return "";

        try
        {
            var data = await PurchasedPageAsync(s, "2", "songlist", 0, 1, ct);
            if (data is { } d && Text(d, "encrypt_uin") is { Length: > 0 } enc)
                _encryptUin = enc;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or QQMusicException)
        {
            // 读不到就按空处理：调用方会得到空列表，界面自己解释。
        }
        return _encryptUin;
    }

    /// <summary>
    /// 新建歌单。返回新歌单的 tid；名称非法或接口拒绝时抛 <see cref="QQMusicException"/>。
    /// </summary>
    public static async Task<long> CreatePlaylistAsync(string name, CancellationToken ct = default)
    {
        if (Account is not { } s)
            throw new QQMusicException("请先登录");

        name = name.Trim();
        if (name.Length == 0 || name.Length > 20)
            throw new QQMusicException("歌单名要 1–20 个字");

        var data = await RpcAsync(
            "music.musicasset.PlaylistBaseWrite",
            "AddPlaylist",
            new JsonObject { ["dirName"] = name },
            AuthComm(),
            cookie: s.Cookie,
            ct: ct);

        // 写入类接口的状态在 data.retCode 上，业务结果又包在 data.result 里。
        EnsureWriteOk(data, "AddPlaylist");
        var result = UnwrapWriteResult(data);

        var tid = Number(result, "tid", "dissid");
        if (tid <= 0)
            throw new QQMusicException("QQ 音乐没有返回新歌单的编号");
        return tid;
    }

    /// <summary>
    /// 按 tid 删除自己建的歌单。删除接口要的是 <c>dirId</c>（tid 是给读接口用的），
    /// 所以先查一遍列表把它找出来。界面上已经拿到 dirId 时直接走
    /// <see cref="DeletePlaylistByDirIdAsync"/>，省一次列表请求。
    /// </summary>
    public static async Task DeletePlaylistAsync(long tid, CancellationToken ct = default)
    {
        if (Account is not { } s)
            throw new QQMusicException("请先登录");

        var brief = (await GetMyPlaylistsAsync(ct)).FirstOrDefault(p => p.DissId == tid);
        if (brief is null || brief.DirId <= 0)
            throw new QQMusicException("找不到这个歌单的 dirId，可能刚建好还没同步");

        await DeletePlaylistByDirIdAsync(brief.DirId, ct);
    }

    /// <summary>
    /// 按 dirId 删除歌单。删掉的是歌单本身，里面的歌仍在账号曲库里。
    /// 「我喜欢」（dirId 201）是内置目录，不该走到这里。
    /// </summary>
    public static async Task DeletePlaylistByDirIdAsync(long dirId, CancellationToken ct = default)
    {
        if (Account is not { } s)
            throw new QQMusicException("请先登录");

        if (dirId <= 0)
            throw new QQMusicException("这个歌单没有可用的编号");

        if (dirId == FavoriteDirId)
            throw new QQMusicException("「我喜欢」是内置歌单，删不了");

        var data = await RpcAsync(
            "music.musicasset.PlaylistBaseWrite",
            "DelPlaylist",
            new JsonObject { ["dirId"] = dirId },
            AuthComm(),
            cookie: s.Cookie,
            ct: ct);

        EnsureWriteOk(data, "DelPlaylist");
    }

    /// <summary>
    /// 改名的接口名。腾讯这套 RPC 的方法名换过几轮，写错时回的是
    /// <c>code=40000</c>（方法不存在）而不是业务错误，所以按顺序试，
    /// 试通一个就记下来，之后只打这一个。
    /// </summary>
    private static readonly string[] RenameMethods =
    [
        "ModifyPlaylist",
        "UpdatePlaylist",
        "ModifyDir",
        "RenamePlaylist",
    ];

    private static string? _renameMethod;

    /// <summary>
    /// 改歌单名。和建 / 删一样走 <c>PlaylistBaseWrite</c>，参数是 <c>dirId</c> + 新名字。
    /// </summary>
    public static async Task RenamePlaylistAsync(long tid, string name, CancellationToken ct = default)
    {
        if (Account is not { } s)
            throw new QQMusicException("请先登录");

        name = name.Trim();
        if (name.Length == 0 || name.Length > 20)
            throw new QQMusicException("歌单名要 1–20 个字");

        var brief = (await GetMyPlaylistsAsync(ct)).FirstOrDefault(p => p.DissId == tid);
        if (brief is null || brief.DirId <= 0)
            throw new QQMusicException("找不到这个歌单的 dirId，先刷新一下歌单");

        var methods = _renameMethod is { } known ? [known] : RenameMethods;
        QQMusicException? last = null;

        foreach (var method in methods)
        {
            try
            {
                var data = await RpcAsync(
                    "music.musicasset.PlaylistBaseWrite",
                    method,
                    new JsonObject
                    {
                        ["dirId"] = brief.DirId,
                        ["dirName"] = name,
                    },
                    AuthComm(),
                    cookie: s.Cookie,
                    ct: ct);

                EnsureWriteOk(data, method);
                _renameMethod = method;
                return;
            }
            catch (QQMusicException ex)
            {
                last = ex;
            }
        }

        throw last ?? new QQMusicException("改名失败");
    }

    // ---------------------------------------------------------------- 改歌单内容

    /// <summary>「我喜欢」这个内置目录的 dirId，收藏单曲其实也是往这个目录增删。</summary>
    public const long FavoriteDirId = 201;

    /// <summary>
    /// 把一首歌加进某个歌单，或从里面移除。
    ///
    /// 走 <c>PlaylistDetailWrite</c>：加用 <c>AddSonglist</c>、删用 <c>DelSonglist</c>。
    /// 参数要的是 <c>dirId</c>（不是 tid）加一组 <c>v_songInfo</c>；
    /// 每条只认 <c>songId</c> / <c>songType</c> / <c>fileId</c>，多给字段会被拒。
    /// </summary>
    public static async Task SetSongInPlaylistAsync(
        long dirId, Track track, bool add, CancellationToken ct = default)
    {
        if (Account is not { } s)
            throw new QQMusicException("请先登录");

        if (dirId <= 0)
            throw new QQMusicException("这个歌单没有可用的编号");
        if (track.Id <= 0)
            throw new QQMusicException("这首歌缺少歌曲编号，换一首试试");

        var method = add ? "AddSonglist" : "DelSonglist";
        var data = await RpcAsync(
            "music.musicasset.PlaylistDetailWrite",
            method,
            new JsonObject
            {
                ["dirId"] = dirId,
                ["v_songInfo"] = new JsonArray(SongInfo(track)),
            },
            AuthComm(),
            cookie: s.Cookie,
            ct: ct);

        EnsureWriteOk(data, method);
    }

    /// <summary>
    /// 收藏 / 取消收藏「我喜欢」。
    ///
    /// 别被接口名骗了：网页版那个心形按钮走的 <c>SongFavWrite/AddSongFav</c> 早就下线了
    /// （网关直接 500003），现在只有一条路——「我喜欢」就是个普通目录（dirId 201），
    /// 往它里面 AddSonglist / DelSonglist 就行，实测能读回、能撤销。
    /// </summary>
    public static Task SetLikedAsync(Track track, bool liked, CancellationToken ct = default) =>
        SetSongInPlaylistAsync(FavoriteDirId, track, liked, ct);

    /// <summary>写接口要的单曲描述。只放三个字段，多给反而会被判非法。</summary>
    private static JsonObject SongInfo(Track track) => new()
    {
        ["songId"] = track.Id,
        ["songType"] = 0,
        ["fileId"] = track.MediaMid,
    };

    /// <summary>写入类接口的状态码挂在 <c>data.retCode</c>，不是 RPC 那层的 code。</summary>
    private static void EnsureWriteOk(JsonElement data, string method)    {
        if (!data.TryGetProperty("retCode", out var rc))
            return;

        var code = rc.ValueKind switch
        {
            JsonValueKind.Number when rc.TryGetInt32(out var n) => n,
            JsonValueKind.String when int.TryParse(rc.GetString(), out var n) => n,
            _ => -1,
        };
        if (code != 0)
            throw new QQMusicException($"QQ 音乐拒绝了 {method}（retCode {code}）");
    }

    /// <summary>写入结果统一取 <c>data.result</c>；个别接口直接平铺在 data 上。</summary>
    private static JsonElement UnwrapWriteResult(JsonElement data) =>
        data.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.Object ? r : data;

    // ---------------------------------------------------------------- 内部小工具

    /// <summary>两批歌按比例混合，去重，截到 <paramref name="take"/> 首。</summary>
    private static List<Track> Mix(
        IReadOnlyList<Track> primary, IReadOnlyList<Track> secondary, int take, int seed = 0)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pool = new List<Track>(primary.Count + secondary.Count);
        foreach (var t in primary.Concat(secondary))
        {
            if (t.Mid.Length == 0 || !seen.Add(t.Mid))
                continue;
            pool.Add(t);
        }

        if (seed != 0)
        {
            // 同一天同一个种子：刷新多次结果一致，隔天换一批。
            var rng = new Random(seed);
            for (var i = pool.Count - 1; i > 0; i--)
            {
                var j = rng.Next(i + 1);
                (pool[i], pool[j]) = (pool[j], pool[i]);
            }
        }

        return pool.Count <= take ? pool : pool[..take];
    }

    /// <summary>老 CGI 只发 GET，回包是 JSON（个别接口会包一层 callback，这里不管）。</summary>
    private static async Task<JsonElement?> GetJsonAsync(string url, string? cookie, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", WebUserAgent);
        req.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/");
        if (cookie is not null)
            req.Headers.TryAddWithoutValidation("Cookie", cookie);

        using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        res.EnsureSuccessStatusCode();

        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        try
        {
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            // 有些老接口错误时回 HTML 错误页，别让上层炸在解析上。
            return null;
        }
    }

    /// <summary>
    /// QQ 那套 <c>g_tk</c>：从 5381 起头的滚动哈希，取低 31 位。
    /// 已购订单接口必须带，否则回 1000 之类的权限错误。
    /// </summary>
    private static long Hash33(string input, long seed)
    {
        long hash = seed & 0x7FFFFFFF;
        foreach (var ch in input)
        {
            hash += (hash << 5) + ch;
            hash &= 0x7FFFFFFF;
        }
        return hash;
    }

    /// <summary>接口偶尔给 http 的封面地址，Avalonia 侧统一用 https 加载。</summary>
    private static string Https(string url) =>
        url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            ? "https://" + url["http://".Length..]
            : url;
}
