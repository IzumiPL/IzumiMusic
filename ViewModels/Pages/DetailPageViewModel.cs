using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Lunote.Messaging;
using Lunote.Models;
using Lunote.Services;
using Lunote.Services.QQMusic;
using Lunote.Services.Runtime;

namespace Lunote.ViewModels.Pages;

/// <summary>
/// 专辑 / 歌手详情页: 搜索页点专辑或歌手卡片切到这里.
///
/// 和推荐歌单页同一套路: 抬头是封面 / 头像 / 名字 / 元信息 + 播放全部 / 随机播放,
/// 下面是 TrackList 曲目表. 返回统一走标题栏的返回箭头 (外壳的历史栈),
/// 页面里不再自己画返回按钮.
/// </summary>
public sealed partial class DetailPageViewModel : PageViewModel
{
    private enum DetailMode
    {
        None,
        Album,
        Singer,
    }

    /// <summary>歌手歌曲每页取这么多首, 接口上限 100 留点余量.</summary>
    private const int SingerPageSize = 50;

    private DetailMode _mode;
    private AlbumSearchResult? _album;
    private SingerSearchResult? _singer;
    private int _singerTotal;

    /// <summary>整次浏览的取消源: 首屏加载和滚动加载更多共用, 换专辑 / 歌手时一起取消.</summary>
    private CancellationTokenSource? _detailCts;

    /// <summary>封面异步回填的代数; 换了一项之后旧封面回来直接丢掉.</summary>
    private int _coverGeneration;

    public DetailPageViewModel()
    {
        AppMessage.Handle<OpenAlbumDetailMessage>(this, message => _ = OpenAlbumAsync(message.Album));
        AppMessage.Handle<OpenSingerDetailMessage>(this, message => _ = OpenSingerAsync(message.Singer));
    }

    public override MusicPage Kind => MusicPage.Detail;

    public bool IsSinger => _mode == DetailMode.Singer;

    public bool IsAlbum => _mode == DetailMode.Album;

    public string BadgeText => IsSinger ? "ARTIST" : "ALBUM";

    public override string Title => _mode switch
    {
        DetailMode.Album => _album?.Name ?? "专辑",
        DetailMode.Singer => _singer?.Name ?? "歌手",
        _ => "",
    };

    public override string Subtitle => MetaText;

    /// <summary>抬头第二行: 专辑是 '歌手 · N 首 · 发行日', 歌手是 'N 首单曲 · N 张专辑 · N 个 MV'.</summary>
    public string MetaText
    {
        get
        {
            if (_mode == DetailMode.Album && _album is { } album)
            {
                var parts = new List<string>(3);
                if (album.Artist.Length > 0)
                    parts.Add(album.Artist);
                if (album.SongCount > 0)
                    parts.Add($"{album.SongCount} 首");
                if (album.ReleaseDate.Length > 0)
                    parts.Add(album.ReleaseDate);
                return string.Join(" · ", parts);
            }

            if (_mode == DetailMode.Singer && _singer is { } singer)
            {
                var parts = new List<string>(3);
                if (singer.SongCount > 0)
                    parts.Add($"{singer.SongCount} 首单曲");
                if (singer.AlbumCount > 0)
                    parts.Add($"{singer.AlbumCount} 张专辑");
                if (singer.MvCount > 0)
                    parts.Add($"{singer.MvCount} 个 MV");
                return parts.Count > 0 ? string.Join(" · ", parts) : "歌手";
            }

            return "";
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCover))]
    public partial Bitmap? Cover { get; set; }

    public bool HasCover => Cover is not null;

    // ---------------------------------------------------------------- 打开

    private async Task OpenAlbumAsync(AlbumSearchResult album)
    {
        if (string.IsNullOrWhiteSpace(album.Mid))
            return;

        _mode = DetailMode.Album;
        _album = album;
        _singer = null;
        _singerTotal = 0;

        ResetForNewItem();
        BeginCoverLoad(AlbumCoverUrl(album));

        await PageCatalog.Current.ActivateAsync(this, force: false);
    }

    private async Task OpenSingerAsync(SingerSearchResult singer)
    {
        if (string.IsNullOrWhiteSpace(singer.Mid))
            return;

        _mode = DetailMode.Singer;
        _singer = singer;
        _album = null;
        _singerTotal = 0;

        ResetForNewItem();
        BeginCoverLoad(singer.AvatarUrl);

        await PageCatalog.Current.ActivateAsync(this, force: false);
    }

    /// <summary>换了一项: 停掉上一次的请求, 清空列表并作废加载标记, 让 Activate 时重新拉.</summary>
    private void ResetForNewItem()
    {
        CancelDetail();
        ClearTracks();
        Invalidate();
        HasMore = false;
        IsBusy = false;
        Status = "";
        RaiseHeaderChanged();
    }

    private void RaiseHeaderChanged()
    {
        OnPropertyChanged(nameof(IsSinger));
        OnPropertyChanged(nameof(IsAlbum));
        OnPropertyChanged(nameof(BadgeText));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(MetaText));
    }

    // ---------------------------------------------------------------- 加载

    public override async Task LoadAsync(bool force = false)
    {
        if (Loaded && !force)
            return;

        if (_mode == DetailMode.None)
            return;

        CancelDetail();
        var cts = new CancellationTokenSource();
        _detailCts = cts;
        var ct = cts.Token;

        IsBusy = true;
        HasMore = false;

        try
        {
            switch (_mode)
            {
                case DetailMode.Album when _album is { } album:
                {
                    EmptyText = "这张专辑没有可播放的曲目";
                    Status = $"正在读取专辑「{album.Name}」…";

                    var tracks = await QQMusicClient.GetAlbumSongsAsync(album.Mid, ct);
                    if (ct.IsCancellationRequested)
                        return;

                    FillTracks(tracks);
                    MarkLoaded();
                    Status = tracks.Count == 0
                        ? "这张专辑没有可播放的曲目"
                        : $"专辑「{album.Name}」共 {tracks.Count} 首";
                    break;
                }
                case DetailMode.Singer when _singer is { } singer:
                {
                    EmptyText = "这位歌手暂时没有可播放的歌曲";
                    Status = $"正在读取歌手「{singer.Name}」的歌曲…";

                    var page = await QQMusicClient.GetSingerSongsAsync(singer.Mid, 0, SingerPageSize, ct);
                    if (ct.IsCancellationRequested)
                        return;

                    var tracks = page.Tracks;
                    FillTracks(tracks);
                    _singerTotal = Math.Max(page.Total, tracks.Count);
                    HasMore = tracks.Count >= SingerPageSize && (page.Total <= 0 || tracks.Count < page.Total);
                    MarkLoaded();
                    Status = tracks.Count == 0
                        ? "没有找到这位歌手的歌曲"
                        : HasMore ? $"已加载 {tracks.Count} 首，滚到底继续加载" : $"已加载全部 {tracks.Count} 首";
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 换了一项 / 闲置释放 / 刷新取代了这次请求.
        }
        catch (Exception ex)
        {
            FillTracks([]);
            MarkLoaded();
            FailStatus(_mode == DetailMode.Album ? $"读取专辑失败：{ex.Message}" : $"读取歌手歌曲失败：{ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_detailCts, cts))
                IsBusy = false;
        }
    }

    /// <summary>歌手歌曲滚到底继续拉; 专辑一次给全, 没有下一页.</summary>
    protected override async Task FetchMoreAsync()
    {
        if (_mode != DetailMode.Singer || _singer is not { } singer)
        {
            HasMore = false;
            return;
        }

        var ct = _detailCts?.Token ?? CancellationToken.None;
        var page = await QQMusicClient.GetSingerSongsAsync(singer.Mid, Tracks.Count, SingerPageSize, ct);
        if (ct.IsCancellationRequested)
            return;

        if (page.Tracks.Count == 0)
        {
            HasMore = false;
            Status = $"已加载全部 {Tracks.Count} 首";
            return;
        }

        AppendTracks(page.Tracks);
        _singerTotal = Math.Max(page.Total, Tracks.Count);
        HasMore = page.Tracks.Count >= SingerPageSize && Tracks.Count < _singerTotal;
        Status = HasMore ? $"已加载 {Tracks.Count} 首，滚到底继续加载" : $"已加载全部 {Tracks.Count} 首";
    }

    // ---------------------------------------------------------------- 封面

    private void BeginCoverLoad(string url)
    {
        _coverGeneration++;
        var generation = _coverGeneration;
        Cover = null;

        if (url.Length > 0)
            _ = LoadCoverAsync(url, generation);
    }

    private async Task LoadCoverAsync(string url, int generation)
    {
        try
        {
            var bitmap = await RemoteImage.LoadAsync(url, 500);
            if (generation != _coverGeneration)
                return;

            Cover = bitmap;
        }
        catch (Exception)
        {
            // 封面只是装饰, 读不到就露占位图标.
        }
    }

    private static string AlbumCoverUrl(AlbumSearchResult album)
    {
        // 和专辑卡片一致用 T002 大图; 搜索接口给的 albumPic 尺寸偏小, 只在缺 mid 时兜底.
        if (album.Mid.Length > 0)
            return $"https://y.gtimg.cn/music/photo_new/T002R500x500M000{album.Mid}.jpg";
        return album.CoverUrl;
    }

    // ---------------------------------------------------------------- 清理

    private void CancelDetail()
    {
        _detailCts?.Cancel();
        _detailCts = null;
    }

    protected override bool HasCachedData =>
        Loaded || Tracks.Count > 0 || _mode != DetailMode.None;

    protected override void ReleasePageData()
    {
        CancelDetail();
        _mode = DetailMode.None;
        _album = null;
        _singer = null;
        _singerTotal = 0;
        _coverGeneration++;
        Cover = null;
        HasMore = false;
        IsBusy = false;
        RaiseHeaderChanged();
    }
}
