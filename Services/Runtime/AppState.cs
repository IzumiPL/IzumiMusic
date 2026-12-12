using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using Avalonia.Media.Imaging;
using IzumiMusic.Models;
using IzumiMusic.Services.QQMusic;

namespace IzumiMusic.Services.Runtime;

/// <summary>
/// 账号快照。页面只关心「登没登录、叫什么名字」，
/// 不再为了这两项去引用外壳 ViewModel。
/// 写入方只有一个：外壳在 <c>ApplyAccount</c> 里刷新完账号之后调用 <see cref="Apply"/>。
/// </summary>
public sealed class AccountState
{
    public static AccountState Current { get; } = new();

    public bool IsLoggedIn { get; private set; }

    public string Nickname { get; private set; } = "未登录";

    public string Subtitle { get; private set; } = "登录后可听会员曲";

    public string MembershipTag { get; private set; } = "";

    public bool IsVip { get; private set; }

    public string AvatarInitial { get; private set; } = "?";

    /// <summary>账号相关的东西变了。页面据此重算登录门禁、问候语这些派生属性。</summary>
    public event EventHandler? Changed;

    public void Apply(bool isLoggedIn, string nickname, string subtitle, string membershipTag, bool isVip, string avatarInitial)
    {
        IsLoggedIn = isLoggedIn;
        Nickname = nickname;
        Subtitle = subtitle;
        MembershipTag = membershipTag;
        IsVip = isVip;
        AvatarInitial = avatarInitial;

        Changed?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>
/// 「我喜欢」的全局索引。
///
/// 之前存在外壳 ViewModel 的私有集合里，页面只能通过 <c>Shell.IsLiked</c> 读。
/// 现在它是一份共享的只读索引：谁都能查，写入只有外壳和收藏动作两处。
/// </summary>
public sealed class LikedCatalog
{
    private readonly HashSet<string> _mids = new(StringComparer.Ordinal);

    public static LikedCatalog Current { get; } = new();

    /// <summary>某一首歌的收藏状态变了。</summary>
    public event EventHandler<LikedChangedEventArgs>? Changed;

    public bool IsLiked(string mid) => mid.Length > 0 && _mids.Contains(mid);

    public void Replace(IEnumerable<string> mids)
    {
        _mids.Clear();
        foreach (var mid in mids)
            _mids.Add(mid);

        Changed?.Invoke(this, new LikedChangedEventArgs("", false));
    }

    public void Clear()
    {
        _mids.Clear();
        Changed?.Invoke(this, new LikedChangedEventArgs("", false));
    }

    /// <summary>索引内容没变，只是要求所有行重算一遍（登录 / 退出之后）。</summary>
    public void Refresh() => Changed?.Invoke(this, new LikedChangedEventArgs("", false));

    /// <summary>改一首歌的收藏状态，并把变化广播出去。</summary>
    public void Set(string mid, bool liked)
    {
        if (mid.Length == 0)
            return;

        var changed = liked ? _mids.Add(mid) : _mids.Remove(mid);
        if (!changed)
            return;

        Changed?.Invoke(this, new LikedChangedEventArgs(mid, liked));
    }
}

public sealed class LikedChangedEventArgs(string mid, bool liked) : EventArgs
{
    /// <summary>空串表示「整份索引换了」，所有行都要重算，不是某一首。</summary>
    public string Mid { get; } = mid;

    public bool Liked { get; } = liked;
}

/// <summary>
/// 当前账号的歌单。侧栏子项、首页「我的歌单」、歌单页共用这一份。
///
/// 选中项也放在这里：页面、外壳、侧栏都要读「现在选的是哪个歌单」，
/// 放在任意一边都会逼另一边去引用它。
/// </summary>
public sealed class PlaylistCatalog
{
    public static PlaylistCatalog Current { get; } = new();

    public ObservableCollection<PlaylistRow> Items { get; } = [];

    /// <summary>选中的那一行，以及是否正看着一张「别人的推荐歌单」。</summary>
    public PlaylistRow? Selected { get; private set; }

    public bool IsRecommended { get; private set; }

    public event EventHandler? SelectionChanged;

    public PlaylistRow? Favorite => Items.FirstOrDefault(row => row.IsFavorite);

    public bool HasSelected => Selected is not null;

    // ------------------------------------------------------------ 「这首歌在不在里面」

    /// <summary>
    /// 本次会话里记得的「哪张歌单有哪些歌」，键是歌单编号（dissId）。
    ///
    /// 只为回答一个问题：用户点「添加到」的时候，这首是不是已经在里面了。
    /// 写接口（AddSonglist）对重复项是幂等的——照样返回成功、首数不变，
    /// 不自己判重，界面就会说「已加进 XX」而歌单里什么都没发生。
    /// 打开过歌单页就整份登记一次，之后加 / 删各改一笔，省得每点一次都去请求。
    /// </summary>
    private readonly Dictionary<long, HashSet<string>> _mids = [];

    /// <summary>这张歌单的曲目索引登记过没有。没登记过 ≠ 空歌单，别拿空的去判重。</summary>
    public bool TryGetMids(long dissId, out HashSet<string> mids)
    {
        if (_mids.TryGetValue(dissId, out var set))
        {
            mids = set;
            return true;
        }

        mids = [];
        return false;
    }

    /// <summary>整份登记（歌单页刚拉完列表 / 判重前临时拉了一次）。</summary>
    public void SetMids(long dissId, IEnumerable<string> mids)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mid in mids)
        {
            if (mid.Length > 0)
                set.Add(mid);
        }

        _mids[dissId] = set;
    }

    /// <summary>某首歌进了 / 出了这张歌单。没登记过就什么都不做——不确定就别乱猜。</summary>
    public void NoteSong(long dissId, string mid, bool present)
    {
        if (mid.Length == 0 || !_mids.TryGetValue(dissId, out var set))
            return;

        if (present)
            set.Add(mid);
        else
            set.Remove(mid);
    }

    public void Select(PlaylistRow? row, bool recommended)
    {
        Selected = row;
        IsRecommended = recommended;

        foreach (var item in Items)
            item.IsSelected = ReferenceEquals(item, row);

        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Clear()
    {
        Items.Clear();
        // 换了账号（登录 / 退出）之后旧的曲目索引一张都不能信，歌单编号也可能撞上。
        _mids.Clear();
        Select(null, recommended: false);
    }

    /// <summary>「我喜欢」那一行的首数加减，不用为了一首歌重拉整张列表。</summary>
    public void AdjustFavoriteCount(int delta)
    {
        var favorite = Favorite;
        if (favorite is null || delta == 0)
            return;

        favorite.AddSongCount(delta);
        if (ReferenceEquals(Selected, favorite))
            SelectionChanged?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>
/// 本地音乐目录。侧栏「本地」分组、设置页列表、本地页都读这一份，
/// 持久化也只在这里做一次。
/// </summary>
public sealed class LocalCatalog
{
    public static LocalCatalog Current { get; } = new();

    public ObservableCollection<LocalFolder> Items { get; } = [];

    /// <summary>本地页当前筛的目录；null 表示全部。</summary>
    public string? ActiveFolderId { get; private set; }

    public event EventHandler? Changed;

    /// <summary>
    /// 目录清单本身变了（增删 / 启动读盘）。和 <see cref="Changed"/> 分开：
    /// 那个连「切到某个目录」也发，而侧栏重建、重新数文件这两件事只在清单变时才该做。
    /// </summary>
    public event EventHandler? FoldersChanged;

    public bool HasFolders => Items.Count > 0;

    /// <summary>启动时从配置读一次。</summary>
    public void Load()
    {
        Items.Clear();
        foreach (var folder in AppSettings.Current.LocalFolders)
            Items.Add(folder);

        FoldersChanged?.Invoke(this, EventArgs.Empty);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public LocalFolder? Find(string id) => Items.FirstOrDefault(folder => folder.Id == id);

    public bool Has(string path) =>
        Items.Any(folder => string.Equals(folder.Path, path, StringComparison.OrdinalIgnoreCase));

    public void Add(LocalFolder folder)
    {
        Items.Add(folder);
        Persist();
        FoldersChanged?.Invoke(this, EventArgs.Empty);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public bool Remove(LocalFolder folder)
    {
        if (!Items.Remove(folder))
            return false;

        if (ActiveFolderId == folder.Id)
            SetActive(null);

        Persist();
        FoldersChanged?.Invoke(this, EventArgs.Empty);
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void SetActive(string? id)
    {
        if (string.Equals(ActiveFolderId, id, StringComparison.Ordinal))
            return;

        ActiveFolderId = id;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static void Persist()
    {
        AppSettings.Current.LocalFolders = [.. Current.Items];
        AppSettings.Current.Save();
    }
}

/// <summary>
/// 标题栏搜索框的状态。
///
/// 关键词既是「输入框里现在写的字」，也是「搜索页该搜什么」。
/// 放在共享服务里，外壳和搜索页读的是同一个值，不用互相引用。
/// </summary>
public sealed class SearchState
{
    public static SearchState Current { get; } = new();

    public string Query { get; private set; } = "";

    public event EventHandler? Changed;

    public void Set(string query)
    {
        if (Query == query)
            return;

        Query = query;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>
/// 每日推荐抬头的封面与首数。
///
/// 日推页负责取，首页那张「每日推荐」大卡只借来展示——两个页面之间
/// 不该为了这一张图互相认识，所以中间放一个只读的小状态。
/// </summary>
public sealed class DailyHighlight
{
    public static DailyHighlight Current { get; } = new();

    public Bitmap? Cover { get; private set; }

    public int TrackCount { get; private set; }

    public event EventHandler? Changed;

    public void Publish(Bitmap? cover, int trackCount)
    {
        Cover = cover;
        TrackCount = trackCount;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>
/// 播放状态的只读快照。
///
/// 写入方只有外壳（它握着音频会话），读的人是电台卡片、曲目表、系统媒体卡。
/// 以前这些人都去读外壳 ViewModel，于是页面和外壳互相耦合；
/// 现在它们读同一份快照，谁也不需要认识谁。
/// </summary>
public sealed class PlaybackSnapshot
{
    public static PlaybackSnapshot Current { get; } = new();

    public string NowPlayingKey { get; private set; } = "";

    public TrackRow? Track { get; private set; }

    public bool IsPlaying { get; private set; }

    public bool IsRadioMode { get; private set; }

    public Bitmap? LyricsCover { get; private set; }

    public int QueueCount { get; private set; }

    public string Title { get; private set; } = "未在播放";

    public string Artist { get; private set; } = "选一首歌开始";

    public bool HasTrack => NowPlayingKey.Length > 0;

    /// <summary>快照变了。监听者不要缓存整份快照，用的时候现读。</summary>
    public event EventHandler? Changed;

    public void Publish(
        string nowPlayingKey,
        TrackRow? track,
        bool isPlaying,
        bool isRadioMode,
        Bitmap? lyricsCover,
        int queueCount,
        string title,
        string artist)
    {
        NowPlayingKey = nowPlayingKey;
        Track = track;
        IsPlaying = isPlaying;
        IsRadioMode = isRadioMode;
        LyricsCover = lyricsCover;
        QueueCount = queueCount;
        Title = title;
        Artist = artist;

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
