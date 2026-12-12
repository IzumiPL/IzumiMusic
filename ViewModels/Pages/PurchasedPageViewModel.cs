using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IzumiMusic.Messaging;
using IzumiMusic.Models;
using IzumiMusic.Services;
using IzumiMusic.Services.QQMusic;
using IzumiMusic.Services.Runtime;

namespace IzumiMusic.ViewModels.Pages;

/// <summary>
/// 已购音乐：买过的数字专辑与单曲，要登录。
///
/// 两个分段：
/// <list type="bullet">
/// <item>单曲 —— 订单接口 <c>type=2</c>，就是原来那张列表；</item>
/// <item>专辑 —— <c>type=1</c>，点一张卡片整张播，曲目另外从专辑详情接口取。</item>
/// </list>
/// 两边的数据量差很多（单曲几千、专辑可能为零），所以各拉各的，
/// 切到专辑时才去请求，不必为了看一眼列表把订单翻两遍。
/// </summary>
public sealed partial class PurchasedPageViewModel : PageViewModel
{
    private bool _albumsLoaded;

    public PurchasedPageViewModel()
    {
    }

    public override MusicPage Kind => MusicPage.Purchased;

    public override string Title => "已购音乐";

    public override string Subtitle => IsAlbumTab ? "买过的数字专辑" : "买过的数字单曲";

    public override bool NeedsLogin => true;

    public override string GateText => "登录后查看买过的数字专辑与单曲";

    /// <summary>买过的数字专辑。</summary>
    public ObservableCollection<AlbumCard> Albums { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSongTab))]
    [NotifyPropertyChangedFor(nameof(Subtitle))]
    [NotifyPropertyChangedFor(nameof(AlbumEmptyVisible))]
    public partial bool IsAlbumTab { get; set; }

    public bool IsSongTab => !IsAlbumTab;

    public bool HasAlbums => Albums.Count > 0;

    /// <summary>专辑那一栏的空状态；单曲的空状态由基类的 IsEmptyVisible 管。</summary>
    public bool AlbumEmptyVisible => IsAlbumTab && Albums.Count == 0 && !IsBusy && !IsGateVisible;

    [ObservableProperty]
    public partial int CurrentPageIndex { get; set; }

    partial void OnCurrentPageIndexChanged(int value)
    {
        switch (value)
        {
            case 0:
                IsAlbumTab = false;
                break;
            case 1:
                IsAlbumTab = true;
                _=LoadAlbumsAsync(force: false);
                break;
        }
    }

    public override async Task LoadAsync(bool force = false)
    {
        if (Loaded && !force)
            return;

        EmptyText = "这个账号还没有买过数字单曲";

        if (!IsLoggedIn)
        {
            Albums.Clear();
            OnPropertyChanged(nameof(HasAlbums));
            ShowGate("未登录：已购列表需要账号");
            return;
        }

        await LoadAlbumsAsync(force);

        // 单曲放最后拉：它会写 Status，先拉专辑才不会被覆盖成「已加载 N 张」。
        await LoadTracksAsync("正在读取已购…", QQMusicClient.GetPurchasedAsync);
    }

    private async Task LoadAlbumsAsync(bool force)
    {
        if (_albumsLoaded && !force)
            return;

        if (!IsLoggedIn)
            return;

        IsBusy = true;
        try
        {
            var albums = await QQMusicClient.GetPurchasedAlbumsAsync();

            Albums.Clear();
            foreach (var album in albums)
                Albums.Add(new AlbumCard(album));

            _albumsLoaded = true;
        }
        catch (Exception ex)
        {
            Albums.Clear();
            FailStatus($"读取已购专辑失败：{ex.Message}");
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(HasAlbums));
            OnPropertyChanged(nameof(AlbumEmptyVisible));
        }
    }

    // ---------------------------------------------------------------- 闲置释放

    /// <summary>专辑卡片也是数据：曲目表空着不代表这一页没东西可放。</summary>
    protected override bool HasCachedData => Loaded || _albumsLoaded || Albums.Count > 0;

    /// <summary>
    /// 闲置释放：专辑卡片（每张一个封面）扔掉，连同「专辑已加载」的标记，
    /// 下次切回来重新读一遍。已购单曲的曲目行由基类清。
    /// </summary>
    protected override void ReleasePageData()
    {
        Albums.Clear();
        _albumsLoaded = false;

        OnPropertyChanged(nameof(HasAlbums));
        OnPropertyChanged(nameof(AlbumEmptyVisible));
    }

    /// <summary>点专辑卡片：整张读下来直接播，队列就是这张专辑。</summary>
    [RelayCommand]
    private async Task PlayAlbumAsync(AlbumCard? card)
    {
        if (card is null)
            return;

        // 过程提示写自己的状态就够了（页头 / 加载遮罩会显示），不弹条、也不打扰别处。
        Status = $"正在读取专辑「{card.Name}」…";
        try
        {
            var tracks = await QQMusicClient.GetAlbumSongsAsync(card.Info.AlbumMid);
            if (tracks.Count == 0)
            {
                InfoBarService.Warn("这张专辑读不到曲目，可能已经下架");
                return;
            }

            var rows = tracks.Select((t, i) => new TrackRow(i + 1, t) { IsLiked = LikedCatalog.Current.IsLiked(t.Mid) })
                .ToList();

            AppMessage.PlayList(rows);
            Status = $"正在播放专辑「{card.Name}」（{rows.Count} 首）";
        }
        catch (Exception ex)
        {
            InfoBarService.Error($"读取专辑失败：{ex.Message}");
        }
    }
}
