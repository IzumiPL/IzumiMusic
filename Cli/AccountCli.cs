using System;
using System.Linq;
using System.Threading.Tasks;
using IzumiMusic.Services.QQMusic;
using IzumiMusic.Models;

namespace IzumiMusic.Cli;

/// <summary>
/// 账号相关的命令行入口。界面没开也能查状态 / 试播会员曲，
/// 排查「登录了为什么还播不了」时比点界面快。
///
/// 登录本身只走扫码（界面上的两种扫码），这里不再提供导入凭证的旁路。
/// </summary>
public static class AccountCli
{
    /// <summary>打印当前账号与会员状态。</summary>
    public static int Show()
    {
        QQMusicClient.RestoreAccount();
        if (!QQMusicClient.IsLoggedIn)
        {
            Console.WriteLine("未登录：匿名模式，只能播免费曲。");
            Console.WriteLine($"凭证文件：{CredentialStore.Path}");
            return 0;
        }

        var s = QQMusicClient.Account!;
        Console.WriteLine($"QQ {s.Uin}（{(s.LoginType == 1 ? "微信登录" : "QQ 登录")}）");
        Console.WriteLine($"凭证文件：{CredentialStore.Path}");

        // 昵称 / 头像：手动粘 Cookie 登录时换票那一步没走，本地是空的，
        // 这里顺手把主页接口查一次打出来，界面上补的就是它。
        try
        {
            var profile = QQMusicClient.QueryProfileAsync().GetAwaiter().GetResult();
            if (profile is { } p)
                Console.WriteLine($"昵称：{p.Nickname}（头像 {(p.AvatarUrl.Length > 0 ? "有" : "无")}）");
            else
                Console.WriteLine("昵称：主页接口没给（凭证可能过期）");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"昵称查询失败：{ex.Message}");
        }

        try
        {
            var info = QQMusicClient.QueryAccountAsync().GetAwaiter().GetResult();
            if (info is null)
            {
                Console.WriteLine("会员状态：接口没有返回");
                return 1;
            }

            s.Membership = info.Membership;
            Console.WriteLine($"会员状态：{s.MembershipText}" +
                              (info.IsVip is null ? "（接口未明确）" : info.IsVip.Value ? "（可播会员曲）" : "（不能播会员曲）"));
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"会员查询失败：{ex.Message}");
            Console.WriteLine("凭证可能已过期，重新登录一次即可。");
            return 1;
        }
    }

    /// <summary>
    /// 直接拿一个授权码换 session，不落盘、不覆盖现有凭证。
    ///
    /// 用来验证「换票接口选对了没有」：拿一个假码跑，应该得到「码无效」这类业务错误，
    /// 而不是「模块不存在」或参数错误——后者说明接口名/信封又挑错了。
    /// </summary>
    public static int ExchangeCode(string code)
    {
        Console.WriteLine($"用 code={code} 调 QQConnectLogin.LoginServer/QQLogin …");
        try
        {
            var s = QQMusicClient.LoginByQqCodeAsync(code).GetAwaiter().GetResult();
            Console.WriteLine($"成功：QQ {s.Uin}（{s.MembershipText}），key 长度 {s.Key.Length}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"失败：{ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// 按编号删一个歌单。自检残留、手滑建错的歌单用它清，
    /// 不用为了删一个歌单去翻手机端。
    /// </summary>
    public static int DeletePlaylist(long tid)
    {
        QQMusicClient.RestoreAccount();
        if (!QQMusicClient.IsLoggedIn)
        {
            Console.WriteLine("未登录：删歌单需要账号。");
            return 1;
        }

        try
        {
            QQMusicClient.DeletePlaylistAsync(tid).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"删除失败：{ex.Message}");
            return 1;
        }

        var after = QQMusicClient.GetMyPlaylistsAsync().GetAwaiter().GetResult();
        var still = after.FirstOrDefault(p => p.DissId == tid);
        if (still is null)
        {
            Console.WriteLine($"已删除 {tid}，当前共 {after.Count} 个歌单。");
            return 0;
        }

        Console.WriteLine($"删除后仍在列表里：{still.Name}（{tid}）");
        return 1;
    }

    /// <summary>
    /// 探「重复加歌」在服务端是什么反应。
    ///
    /// 这是「添加到」判重那条逻辑的证据：如果 AddSonglist 对重复项直接报错，
    /// 客户端只要把错误文案转出来就够；如果它照样返回成功（很可能），
    /// 那就必须自己先查一遍歌单里有没有这首，否则用户看到「已加进 XX」而列表没变化。
    ///
    /// 拿「我喜欢」里的第一首对它自己再 add 一次：它本来就在里面，
    /// 无论接口成不成功都不改动用户的数据，跑几遍都安全。
    /// </summary>
    public static int AddProbe()
    {
        QQMusicClient.RestoreAccount();
        if (!QQMusicClient.IsLoggedIn)
        {
            Console.WriteLine("未登录：写接口都需要账号。");
            return 1;
        }

        try
        {
            var before = QQMusicClient.GetLikedAsync(300).GetAwaiter().GetResult();
            var sample = before.FirstOrDefault(t => t.Id > 0 && t.Mid.Length > 0)
                         ?? throw new InvalidOperationException("「我喜欢」里没有带 songId 的歌可取样");

            Console.WriteLine($"样本：{sample.Name} — {sample.ArtistName}（mid={sample.Mid}，本就在「我喜欢」里）");
            Console.WriteLine($"加之前「我喜欢」：{before.Count} 首");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                QQMusicClient.SetLikedAsync(sample, true).GetAwaiter().GetResult();
                Console.WriteLine($"重复 add：接口返回成功（{sw.ElapsedMilliseconds}ms）"
                                  + " → 客户端必须自己判重");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"重复 add：接口抛错（{sw.ElapsedMilliseconds}ms）— {ex.Message}");
            }

            var after = QQMusicClient.GetLikedAsync(300).GetAwaiter().GetResult();
            var hit = after.Count(t => t.Mid == sample.Mid);
            Console.WriteLine($"加之后「我喜欢」：{after.Count} 首，样本出现 {hit} 次"
                              + (hit == 1 ? "（没有重复条目）" : "（出现了重复条目）"));
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"取样失败：{ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// 实测「收藏单曲 / 加歌进歌单 / 从歌单删歌」三个写接口。
    ///
    /// 每次加完立刻删掉，账号里不留痕迹；界面上的右键菜单和心形按钮走的就是这几步。
    /// </summary>
    public static int FavProbe()    {
        QQMusicClient.RestoreAccount();
        if (!QQMusicClient.IsLoggedIn)
        {
            Console.WriteLine("未登录：写接口都需要账号。");
            return 1;
        }

        try
        {
            var lists = QQMusicClient.GetMyPlaylistsAsync().GetAwaiter().GetResult();
            var source = lists.FirstOrDefault(p => !p.IsFavorite && p.SongCount > 0)
                         ?? throw new InvalidOperationException("没有可用的歌单取样");

            // 取一首有 songId 的歌当样本。
            var songs = QQMusicClient.GetPlaylistSongsAsync(source.DissId, 5).GetAwaiter().GetResult();
            var sample = songs.FirstOrDefault(t => t.Id > 0)
                         ?? throw new InvalidOperationException("歌单里没有带 songId 的歌");
            Console.WriteLine($"样本：{sample.Name} — {sample.ArtistName}（songId={sample.Id}，mid={sample.Mid}）");

            // 1. 收藏单曲（也就是往 dirId=201 里加歌）
            try
            {
                QQMusicClient.SetLikedAsync(sample, true).GetAwaiter().GetResult();
                var liked = QQMusicClient.GetLikedAsync().GetAwaiter().GetResult();
                Console.WriteLine($"收藏单曲：成功，「我喜欢」现在 {liked.Count} 首"
                                  + (liked.Any(t => t.Id == sample.Id) ? "（含样本）" : "（不含样本，可能还没同步）"));

                QQMusicClient.SetLikedAsync(sample, false).GetAwaiter().GetResult();
                var after = QQMusicClient.GetLikedAsync().GetAwaiter().GetResult();
                Console.WriteLine($"取消收藏：{(after.All(t => t.Id != sample.Id) ? "成功" : "取消了但还在列表里")}"
                                  + $"，现在 {after.Count} 首");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"收藏单曲：失败 {ex.Message}");
            }

            // 2. 加进歌单 / 从歌单移除
            var target = lists.FirstOrDefault(p => !p.IsFavorite && p.DirId > 0 && p.DissId != source.DissId)
                         ?? source;
            if (target.DirId <= 0)
            {
                Console.WriteLine($"改歌单：跳过，{target.Name} 没有 dirId");
                return 1;
            }

            try
            {
                var before = QQMusicClient.GetPlaylistSongsAsync(target.DissId, 300).GetAwaiter().GetResult();
                QQMusicClient.SetSongInPlaylistAsync(target.DirId, sample, add: true).GetAwaiter().GetResult();
                var added = QQMusicClient.GetPlaylistSongsAsync(target.DissId, 300).GetAwaiter().GetResult();
                Console.WriteLine($"加进「{target.Name}」：{before.Count} → {added.Count} 首"
                                  + (added.Count > before.Count ? "（已增加）" : "（数量没变，可能本来就有）"));

                QQMusicClient.SetSongInPlaylistAsync(target.DirId, sample, add: false).GetAwaiter().GetResult();
                var removed = QQMusicClient.GetPlaylistSongsAsync(target.DissId, 300).GetAwaiter().GetResult();
                Console.WriteLine($"从「{target.Name}」移除：{added.Count} → {removed.Count} 首"
                                  + (removed.Count < added.Count || removed.All(t => t.Id != sample.Id)
                                      ? "（已移除）"
                                      : "（还在里面，请手动清理）"));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"改歌单：失败 {ex.Message}");
                return 1;
            }

            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"取样失败：{ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// 建一个歌单再删掉，验证写入链路（界面上那个「新建歌单」按钮走的就是这两步）。
    /// 用完即删，不在账号里留垃圾。
    /// </summary>
    public static int PlaylistRoundTrip()
    {
        QQMusicClient.RestoreAccount();
        if (!QQMusicClient.IsLoggedIn)
        {
            Console.WriteLine("未登录：建歌单需要账号。");
            return 1;
        }

        var name = $"izumi 自检 {DateTime.Now:HHmmss}";
        long tid;
        try
        {
            tid = QQMusicClient.CreatePlaylistAsync(name).GetAwaiter().GetResult();
            Console.WriteLine($"新建成功：{name}（tid={tid}）");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"新建失败：{ex.Message}");
            return 1;
        }

        try
        {
            var lists = QQMusicClient.GetMyPlaylistsAsync().GetAwaiter().GetResult();
            var created = lists.FirstOrDefault(p => p.DissId == tid);
            Console.WriteLine(created is null
                ? "列表里没找到刚建的歌单（可能还没同步）"
                : $"列表已包含：{created.Name}，dirId={created.DirId}");

            // 顺带验一下改名（歌单页「…」里那一项走的就是这个接口）。
            var renamed = $"{name} 改";
            try
            {
                QQMusicClient.RenamePlaylistAsync(tid, renamed).GetAwaiter().GetResult();
                var afterRename = QQMusicClient.GetMyPlaylistsAsync().GetAwaiter().GetResult();
                var hit = afterRename.FirstOrDefault(p => p.DissId == tid);
                Console.WriteLine(hit?.Name == renamed
                    ? $"改名成功：{renamed}"
                    : $"改名后读到的是「{hit?.Name}」");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"改名失败：{ex.Message}");
            }

            QQMusicClient.DeletePlaylistAsync(tid).GetAwaiter().GetResult();

            var after = QQMusicClient.GetMyPlaylistsAsync().GetAwaiter().GetResult();
            var gone = after.All(p => p.DissId != tid);
            Console.WriteLine(gone ? "删除成功，账号里没有留下测试歌单" : "删除后仍在列表里，请手动清理");
            return gone ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"清理失败：{ex.Message}（请手动删除「{name}」）");
            return 1;
        }
    }

    /// <summary>
    /// 逐个打一遍「我的音乐」那几页的数据接口，只用终端不截图。
    ///
    /// 这几页全是登录态才有的内容，界面里点了没反应时先跑这个，
    /// 能一眼看出是「接口回空」还是「界面没刷新」。
    /// </summary>
    public static int Library()
    {
        QQMusicClient.RestoreAccount();
        if (!QQMusicClient.IsLoggedIn)
        {
            Console.WriteLine("未登录：日推 / 已购 / 我喜欢 / 歌单都需要账号。");
            return 1;
        }

        var s = QQMusicClient.Account!;
        Console.WriteLine($"账号 QQ {s.Uin}（{s.MembershipText}）");

        void Report(string name, Func<Task<System.Collections.Generic.IReadOnlyList<Track>>> fetch)
        {
            try
            {
                var list = fetch().GetAwaiter().GetResult();
                Console.WriteLine($"{name}：{list.Count} 首"
                                  + (list.Count > 0 ? $"　例：{list[0].Name} — {list[0].ArtistName}" : ""));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"{name}：失败 {ex.Message}");
            }
        }

        Report("每日推荐", () => QQMusicClient.GetDailyAsync());
        Report("我喜欢", () => QQMusicClient.GetLikedAsync());
        Report("已购音乐", () => QQMusicClient.GetPurchasedAsync());

        try
        {
            var lists = QQMusicClient.GetMyPlaylistsAsync().GetAwaiter().GetResult();
            Console.WriteLine($"我的歌单：{lists.Count} 个");
            foreach (var p in lists)
                Console.WriteLine($"   {p.DissId} {p.Name} {p.CountText}{(p.IsFavorite ? "（我喜欢）" : "")}");

            var normal = lists.FirstOrDefault(p => !p.IsFavorite && p.SongCount > 0);
            if (normal is not null)
                Report($"歌单「{normal.Name}」", () => QQMusicClient.GetPlaylistSongsAsync(normal.DissId));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"我的歌单：失败 {ex.Message}");
        }

        return 0;
    }

    /// <summary>
    /// 搜一首会员曲并试着取地址 —— 这是「会员权益是否真的生效」的直接证据。
    /// vkey 返回空 purl 就说明账号没权限，返回地址就说明能播。
    /// </summary>
    public static int TryVip(string query)
    {
        QQMusicClient.RestoreAccount();
        Console.WriteLine(QQMusicClient.IsLoggedIn
            ? $"当前账号 QQ {QQMusicClient.Account!.Uin}（{QQMusicClient.Account.MembershipText}）"
            : "当前匿名（未登录），下面的失败是预期的");

        var tracks = QQMusicClient.SearchSongsAsync(query).GetAwaiter().GetResult();
        Console.WriteLine($"搜索「{query}」：{tracks.Count} 条，其中会员曲 {tracks.Count(t => !t.IsFree)} 条");

        var vip = tracks.FirstOrDefault(t => !t.IsFree);
        if (vip is null)
        {
            Console.WriteLine("这次没搜到会员曲，换一个关键词试试（比如周杰伦、Taylor Swift）。");
            return 3;
        }

        Console.WriteLine($"目标：{vip.Name} — {vip.ArtistName}");
        QQMusicClient.StreamInfo? stream;
        try
        {
            stream = QQMusicClient.GetStreamAsync(vip).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"请求失败：{ex.Message}");
            return 1;
        }

        if (stream is null)
        {
            Console.WriteLine("结果：拿不到播放地址（purl 为空）—— 账号没有这首的权益，或已过期。");
            return 1;
        }

        Console.WriteLine($"结果：拿到地址了。音质 {stream.QualityText}，"
                          + $"声明大小 {stream.ExpectedBytes / 1024} KiB");
        Console.WriteLine($"原始 URL：{stream.Url}");
        return 0;
    }
}
