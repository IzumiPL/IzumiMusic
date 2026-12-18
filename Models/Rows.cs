using System;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using IzumiUI.Icons;
using Lunote.Services;
using Lunote.Services.QQMusic;

namespace Lunote.Models;

/// <summary>左侧导航对应的页面。<see cref="Search"/> 不在导航里，搜索时临时切过去。</summary>
public enum MusicPage
{
    Home,
    Daily,
    Radio,
    Toplist,
    Purchased,
    Playlists,
    Local,
    Settings,
    Search,
    Detail,
}

/// <summary>
/// 排行榜卡片：两种封面、播放量、更新日期、前三首预览。
///
/// 全部来自一次 <see cref="ToplistInfo"/>（GetAll 目录接口）：
/// 顶部精选卡用 <see cref="Thumb"/>，下方「全部榜单」海报墙用 <see cref="Poster"/>。
/// 两张图分开存、分开加载，哪种卡片只取自己那张，不白占一份内存。
/// </summary>
public sealed partial class ToplistRow(ToplistInfo info) : ObservableObject
{
    public ToplistInfo Info { get; } = info;

    public ToplistEntry Entry { get; } = info.Entry;

    public string Name => Entry.Name;

    public string Caption => Entry.Caption;

    public int Id => Entry.Id;

    /// <summary>精选卡小封面地址（接口 frontPicUrl）。</summary>
    public string ThumbUrl => Info.ThumbUrl;

    /// <summary>全部榜单海报地址（接口 headPicUrl）。</summary>
    public string PosterUrl => Info.PosterUrl;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>顶部精选卡的小方图。闲置释放时一起摘掉。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasThumb))]
    public partial Bitmap? Thumb { get; set; }

    public bool HasThumb => Thumb is not null;

    /// <summary>「全部榜单」海报墙的大图。闲置释放时一起摘掉。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPoster))]
    public partial Bitmap? Poster { get; set; }

    public bool HasPoster => Poster is not null;

    /// <summary>播放量换算后的文字，例如「1930.0万」。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasListenCount))]
    public partial string PlayCountText { get; set; } = "";

    public bool HasListenCount => PlayCountText.Length > 0;

    /// <summary>更新日期，例如「12-18 更新」（列表态抬头副标题用）。</summary>
    [ObservableProperty]
    public partial string UpdateText { get; set; } = "";

    /// <summary>卡片下面的日期原文，例如「2026-12-18」。</summary>
    [ObservableProperty]
    public partial string DateText { get; set; } = "";

    /// <summary>封面是否已经加载完（成功或失败都算）。截图等待与闲置释放判断用。</summary>
    [ObservableProperty]
    public partial bool IsPreviewLoaded { get; set; }

    /// <summary>卡片右侧压着的前三首（名次 + 歌名 + 歌手）。</summary>
    public ObservableCollection<ToplistPreviewItem> TopTracks { get; } = [];

    /// <summary>闲置释放：把两种封面和前三首一起放掉，下次切回来重新取。</summary>
    public void ReleasePreview()
    {
        Thumb = null;
        Poster = null;
        TopTracks.Clear();
        PlayCountText = "";
        UpdateText = "";
        DateText = "";
        IsPreviewLoaded = false;
    }
}

/// <summary>榜单卡片上的一行预览：名次 + 歌名 + 歌手。</summary>
public sealed class ToplistPreviewItem(int rank, string title, string artist)
{
    public string RankText { get; } = rank.ToString();

    public string Title { get; } = title;

    public string Artist { get; } = artist;

    public string Text { get; } = artist.Length > 0 ? $"{title}  {artist}" : title;
}

/// <summary>
/// 首页的榜单卡片。
///
/// 它不带任何网络请求：底色是一组固定的渐变，名字和口径来自写死的榜单目录。
/// 这么做是有意的——首页要能在一屏内出结果，四张卡片各拉一次接口会拖慢首屏，
/// 而榜单的真实内容点进去看就行。
/// </summary>
public sealed class ChartCard(ToplistEntry entry, int index)
{
    /// <summary>卡片右下角那个大号序号，纯装饰。</summary>
    public string Badge => (index + 1).ToString("00");

    public ToplistEntry Entry { get; } = entry;

    public string Name => Entry.Name;

    public string Caption => Entry.Caption;

    public IBrush Backdrop { get; } = Palette[index % Palette.Length];

    /// <summary>
    /// 四组渐变。颜色本身和主题无关，文字一律白色压在底色上，
    /// 所以深色主题下不用换一套，两套都对得上。
    /// </summary>
    private static readonly IBrush[] Palette =
    [
        Gradient("#0B3A66", "#0F6CBD"),
        Gradient("#3B1E6E", "#7A5AF8"),
        Gradient("#5C1A36", "#D0497F"),
        Gradient("#0C4A3C", "#12A594"),
    ];

    private static LinearGradientBrush Gradient(string from, string to) => new()
    {
        StartPoint = new Avalonia.RelativePoint(0, 0, Avalonia.RelativeUnit.Relative),
        EndPoint = new Avalonia.RelativePoint(1, 1, Avalonia.RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.Parse(from), 0),
            new GradientStop(Color.Parse(to), 1),
        },
    };
}

/// <summary>
/// 一张歌单。侧栏（展开后的子项）、首页卡片和歌单页共用同一批对象，
/// 所以选中状态只有一份，三个地方的高亮永远同步。
/// </summary>
public sealed partial class PlaylistRow : ObservableObject
{
    public PlaylistRow(PlaylistBrief brief)
    {
        Brief = brief;
        Name = brief.Name;
        SongCount = brief.SongCount;
        _ = LoadCoverAsync();
    }

    private async Task LoadCoverAsync()
    {
        // 用户换过封面就用本地那张, 读不出来再退回接口给的。
        var local = AppSettings.Current.GetPlaylistCover(Brief.DissId);
        if (local is not null)
        {
            var localBitmap = await RemoteImage.LoadLocalAsync(local, RemoteImage.PlaylistWidth);
            if (localBitmap is not null)
            {
                Cover = localBitmap;
                return;
            }
        }

        if (Brief.CoverUrl.Length == 0)
            return;

        var bitmap = await RemoteImage.LoadAsync(Brief.CoverUrl, RemoteImage.PlaylistWidth);
        if (bitmap is not null)
            Cover = bitmap;
    }

    /// <summary>
    /// 换一张封面并落盘。传 null 表示恢复成接口给的封面。
    /// 这里只改本机显示和本地映射; 同步到账号是调用方的事
    /// (先走 QQMusicClient.SetPlaylistCoverAsync 把图传上去, 再回来铺这一行)。
    /// </summary>
    public async Task ApplyPlaylistCoverAsync(string? path)
    {
        AppSettings.Current.SetPlaylistCover(Brief.DissId, path);

        if (path is null)
        {
            Cover = null;
            await LoadCoverAsync();
            return;
        }

        var bitmap = await RemoteImage.LoadLocalAsync(path, RemoteImage.PlaylistWidth);
        if (bitmap is not null)
            Cover = bitmap;
    }

    public PlaylistBrief Brief { get; }

    /// <summary>显示名。改过名之后和接口返回的不一样，所以单独存一份。</summary>
    [ObservableProperty]
    public partial string Name { get; set; }

    /// <summary>改名成功后就地更新，不用为了一行重拉整张列表。</summary>
    public void Rename(string name) => Name = name;

    /// <summary>首数单独存一份，加歌 / 删歌之后能就地加减，不用整张列表重拉。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText))]
    public partial int SongCount { get; set; }

    public string CountText => SongCount > 0 ? $"{SongCount} 首" : "空歌单";

    public bool IsFavorite => Brief.IsFavorite;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCover))]
    public partial Bitmap? Cover { get; set; }

    public bool HasCover => Cover is not null;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>加减首数，界面上那处「N 首」跟着动。</summary>
    public void AddSongCount(int delta) => SongCount = Math.Max(0, SongCount + delta);
}

/// <summary>
/// 列表里的一行。把 <see cref="Track"/> 包一层，
/// 加上序号、时长文本和封面，避免在 XAML 里做格式化。
/// </summary>
public sealed partial class TrackRow : ObservableObject
{
    public TrackRow(int index, Track track, CancellationToken ct = default)
    {
        Index = index;
        Track = track;

        // 封面异步补, 先出列表再说。加载失败保持 null, 界面走占位色块。
        // ct 跟着页面的这一批列表走: 列表被换掉时, 还在路上的封面直接作废,
        // 不然刷新几次会同时挂着几百个下载, 解码出来的图又立刻变成垃圾。
        _ = LoadCoverAsync(ct);
    }

    private async Task LoadCoverAsync(CancellationToken ct)
    {
        try
        {
            var bitmap = await RemoteImage.LoadAsync(Track.CoverUrl, RemoteImage.RowWidth, ct);
            if (bitmap is not null && !ct.IsCancellationRequested)
                Cover = bitmap;
        }
        catch (OperationCanceledException)
        {
            // 这一行所属的列表已经被换掉了, 不用再管这张图。
        }
    }

    public int Index { get; set; }

    public Track Track { get; }

    public string Title => Track.Name;

    public string Artist => Track.ArtistName;

    public string Album => Track.AlbumName;

    public string Duration => TimeSpan.FromMilliseconds(Track.DurationMs) is var d && d > TimeSpan.Zero
        ? $"{(int)d.TotalMinutes}:{d.Seconds:D2}"
        : "--:--";

    /// <summary>会员曲在列表上标出来，未登录时点了也不会播（匿名拿不到 purl）。</summary>
    public bool NeedsVip => !Track.IsLocal && !Track.IsFree;

    /// <summary>本地文件的收藏按钮直接不显示：没有 mid，在线歌单里放不了它。</summary>
    public bool CanLike => !Track.IsLocal;

    public string LikedToolTip => IsLiked ? "从我喜欢移除" : "添加到我喜欢";

    public Geometry LikedData => IsLiked ? IzumiIcon.HeartFill : IzumiIcon.Heart;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCover))]
    public partial Bitmap? Cover { get; set; }

    public bool HasCover => Cover is not null;

    /// <summary>是否正在播放这一行，列表上用来高亮。</summary>
    [ObservableProperty]
    public partial bool IsCurrent { get; set; }

    /// <summary>
    /// 这一行是不是「正在响」——不光是当前行，还得真在放。
    /// 播放列表抽屉里那个跳动的小条靠它决定继续跳还是冻住：
    /// 只绑 IsCurrent 的话，按了暂停小条还在动，看着像没停下来。
    /// </summary>
    [ObservableProperty]
    public partial bool IsPlayingNow { get; set; }

    /// <summary>是否已经收进「我喜欢」。进「我喜欢」页时整页都是 true。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LikedToolTip))]
    [NotifyPropertyChangedFor(nameof(LikedData))]
    public partial bool IsLiked { get; set; }

    /// <summary>
    /// 卡片尺寸的封面。列表行那份是按 72px 解码的，摊成 140 的卡片就糊了，
    /// 所以卡片模块单独要一张——按需加载，列表里那些行不必为此多占内存。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCardCover))]
    public partial Bitmap? CardCover { get; set; }

    public bool HasCardCover => CardCover is not null;

    private bool _cardCoverRequested;

    public void EnsureCardCover()
    {
        if (_cardCoverRequested || Track.AlbumMid.Length == 0)
            return;

        _cardCoverRequested = true;
        _ = LoadCardCoverAsync();
    }

    private async Task LoadCardCoverAsync()
    {
        // 源图直接要 500，解码收在 300：卡片显示 142，2 倍屏需要 284，
        // 拿到 264 还是差一点点，干脆多要一点——接口按 URL 里的数字现裁，不额外花钱。
        var bitmap = await RemoteImage.LoadAsync(Track.CoverUrlOf(500), 300);
        if (bitmap is not null)
            CardCover = bitmap;
    }
}

/// <summary>
/// 首页「精选歌单」的一张卡片。
///
/// 封面单独按卡片尺寸解码（接口给的是 500），不用列表行那份 72px 的小图——
/// 卡片要放大到 140 以上，小图会糊成一片色块。
/// </summary>
public sealed partial class DiscoverCard : ObservableObject
{
    public DiscoverCard(DiscoverPlaylist playlist)
    {
        Info = playlist;
        _ = LoadCoverAsync();
    }

    public DiscoverPlaylist Info { get; }

    public string Name => Info.Name;

    public string Creator => Info.Creator;

    /// <summary>
    /// 卡片第二行。推荐流里的歌单没有作者，留空会让卡片比旁边矮一截；
    /// 退成播放量，至少还是条有用的信息。
    /// </summary>
    public string Caption => Creator.Length > 0
        ? Creator
        : PlayText.Length > 0 ? $"{PlayText} 次播放" : "推荐歌单";

    public string PlayText => Info.PlayText;

    public long DissId => Info.DissId;

    /// <summary>封面地址。首页点卡片跳去歌单页时要用它拼一个 <see cref="PlaylistBrief"/>。</summary>
    public string CoverUrl => Info.CoverUrl;

    [ObservableProperty]
    [NotifyPropertyChangedFor((nameof(HasCover)))]
    public partial Bitmap? Cover { get; set; }

    public bool HasCover => Cover is not null;

    private async Task LoadCoverAsync()
    {
        var bitmap = await RemoteImage.LoadAsync(Info.CoverUrl, 300);
        if (bitmap is not null)
            Cover = bitmap;
    }
}

/// <summary>
/// 已购专辑的一张卡片。封面按 300 取：专辑墙的格子比歌曲卡片大，
/// 用列表那份小图会糊。
/// </summary>
public sealed partial class AlbumCard : ObservableObject
{
    public AlbumCard(PurchasedAlbum album)
    {
        Info = album;
        _ = LoadCoverAsync();
    }

    public PurchasedAlbum Info { get; }

    public string Name => Info.Name;

    public string Artist => Info.Artist;

    public string SongCountText => Info.SongCountText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCover))]
    public partial Bitmap? Cover { get; set; }

    public bool HasCover => Cover is not null;

    private async Task LoadCoverAsync()
    {
        var bitmap = await RemoteImage.LoadAsync(Info.CoverUrlOf(500), 300);
        if (bitmap is not null)
            Cover = bitmap;
    }
}

/// <summary>
/// 歌手搜索结果卡片. 头像按 200 解码, 圆形裁剪在视图里做.
/// </summary>
public sealed partial class SingerCard : ObservableObject
{
    public SingerCard(SingerSearchResult info)
    {
        Info = info;
        _ = LoadCoverAsync();
    }

    public SingerSearchResult Info { get; }

    public string Name => Info.Name;

    public string MetaText
    {
        get
        {
            var songs = Info.SongCount > 0 ? $"{Info.SongCount} 首单曲" : "";
            var albums = Info.AlbumCount > 0 ? $"{Info.AlbumCount} 张专辑" : "";
            if (songs.Length > 0 && albums.Length > 0)
                return $"{songs} · {albums}";
            return songs.Length > 0 ? songs : albums.Length > 0 ? albums : "歌手";
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCover))]
    public partial Bitmap? Cover { get; set; }

    public bool HasCover => Cover is not null;

    private async Task LoadCoverAsync()
    {
        var bitmap = await RemoteImage.LoadAsync(Info.AvatarUrl, 200);
        if (bitmap is not null)
            Cover = bitmap;
    }
}
