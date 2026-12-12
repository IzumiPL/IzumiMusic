using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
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
/// 我的歌单。侧栏展开后的子项和这个页面共用 <see cref="PlaylistCatalog"/>，
/// 选中状态挂在 <see cref="PlaylistRow.IsSelected"/> 上，所以两处高亮天然同步。
///
/// 它不认识首页、也不认识外壳：首页点开一张推荐歌单是发
/// <see cref="OpenRecommendedPlaylistMessage"/>，侧栏点歌单是发
/// <see cref="PlaylistSelectedMessage"/>，这一页自己认领。
/// </summary>
public sealed partial class PlaylistsPageViewModel : PageViewModel
{
    /// <summary>歌单列表只允许一个人拉：侧栏预取和切页可能同时发生。</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    public PlaylistsPageViewModel()
    {
        PlaylistCatalog.Current.SelectionChanged += (_, _) => OnSelectionChanged();

        AppMessage.Handle<OpenRecommendedPlaylistMessage>(this, message => _ = ShowRecommendedAsync(message.Brief));
        AppMessage.Handle<PlaylistSelectedMessage>(this, message => _ = SelectPlaylistAsync(message.Row));
        AppMessage.Handle<PlaylistReloadRequestMessage>(this, message => _ = ReloadAsync(message.SelectDissId, message.Force));
        AppMessage.Handle<PlaylistRenamedMessage>(this, message => ApplyRename(message.Row, message.Name));
        AppMessage.Handle<PlaylistDeleteInfoRequestMessage>(this, message => FillDeleteInfo(message));
        AppMessage.Handle<ConfirmDeletePlaylistMessage>(this, m => { _ = DeleteSelectedAsync(); });
        AppMessage.Handle<ChangePlaylistCoverMessage>(this, m => { _ = ApplySelectedCoverAsync(m.Path); });
    }

    public override MusicPage Kind => MusicPage.Playlists;

    /// <summary>当前铺的是首页 / 精选里点开的「别人的歌单」。</summary>
    private static bool IsRecommendedMode => PlaylistCatalog.Current.IsRecommended;

    public override string Title => IsRecommendedMode ? "推荐歌单" : "我的歌单";

    public override string Subtitle => SelectedPlaylist is { } p
        // 推荐歌单读完之前不知道首数，先只报名字，免得标题栏闪一下「空歌单」。
        ? IsRecommendedMode ? p.Name : $"{p.Name} · {p.CountText}"
        : "你自己建的歌单";

    /// <summary>推荐歌单不需要账号，所以这个状态下一律认为「不需要登录」。</summary>
    public override bool NeedsLogin => !IsRecommendedMode;

    /// <summary>抬头那颗「…」菜单管的是自己的歌单（刷新 / 改名），推荐歌单上没有这些动作。</summary>
    public bool IsRecommended => IsRecommendedMode;

    /// <summary>抬头那行来源说明：自己的歌单是同步来的，推荐歌单是首页挑出来的。</summary>
    public string PlaylistSourceText => IsRecommendedMode ? "来自推荐" : "同步自 QQ 音乐";

    public override bool CanRemoveFromPlaylist => true;

    public override string GateText => "登录后读取你在 QQ 音乐里的歌单";

    /// <summary>选中项存在共享状态里，页面只投影出来给绑定用。</summary>
    public PlaylistRow? SelectedPlaylist => PlaylistCatalog.Current.Selected;

    /// <summary>换封面是一次上传加一次写接口, 期间别让用户连点。</summary>
    [ObservableProperty]
    public partial bool IsCoverBusy { get; set; }

    public bool HasSelectedPlaylist => SelectedPlaylist is not null;

    public override async Task LoadAsync(bool force = false)
    {
        if (Loaded && !force)
            return;

        if (!IsLoggedIn && !IsRecommendedMode)
        {
            ShowGate("未登录：歌单需要账号");
            return;
        }

        await _gate.WaitAsync();
        try
        {
            if (!IsRecommendedMode && (Playlists.Count == 0 || force))
            {
                IsBusy = true;
                Status = "正在读取歌单…";
                try
                {
                    ApplyPlaylists(await QQMusicClient.GetMyPlaylistsAsync());
                }
                catch (Exception ex)
                {
                    ClearTracks();
                    FailStatus($"读取歌单失败：{ex.Message}");
                    return;
                }
                finally
                {
                    IsBusy = false;
                }
            }

            if (SelectedPlaylist is null)
            {
                ClearTracks();
                Status = "这个账号还没有歌单";
                return;
            }

            await LoadSelectedAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 启动时先把歌单拉一遍。失败不打扰用户：真要看歌单时切页会再拉一次，那时才报错。
    /// </summary>
    public async Task PrefetchAsync()
    {
        if (Playlists.Count > 0)
            return;

        await _gate.WaitAsync();
        try
        {
            if (Playlists.Count > 0)
                return;

            var briefs = await QQMusicClient.GetMyPlaylistsAsync();
            if (briefs.Count > 0)
                ApplyPlaylists(briefs);
        }
        catch (Exception)
        {
            // 静默。
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>重建歌单集合，尽量保住原来的选中项。</summary>
    private void ApplyPlaylists(IReadOnlyList<PlaylistBrief> briefs)
    {
        var keep = SelectedPlaylist?.Brief.DissId ?? -1;

        Playlists.Clear();
        foreach (var brief in briefs)
            Playlists.Add(new PlaylistRow(brief));

        SetSelected(
            Playlists.FirstOrDefault(p => p.Brief.DissId == keep)
            ?? Playlists.FirstOrDefault(p => p.SongCount > 0)
            ?? Playlists.FirstOrDefault());
    }

    /// <summary>只改选中状态，不动列表。</summary>
    public void SetSelected(PlaylistRow? row)
        => PlaylistCatalog.Current.Select(row, IsRecommendedMode);

    /// <summary>
    /// 首页 / 精选里点开一张推荐歌单：切到这一页，把整张铺进列表，不自动播。
    ///
    /// 它和「我的歌单」共用一个页面但不是一个东西：不进侧栏列表，也不改当前账号的歌单缓存，
    /// 只是临时占住选中项——点别的歌单、刷新或退出登录就会换掉。
    /// </summary>
    private async Task ShowRecommendedAsync(PlaylistBrief brief)
    {
        SetRecommended(true);
        SetSelected(new PlaylistRow(brief));
        MarkLoaded();

        await PageCatalog.Current.ActivateAsync(this, force: false);
        await LoadSelectedAsync();

        // 接口不给推荐歌单的首数，读完才知道；补上之后抬头那行小字才对得上。
        if (SelectedPlaylist is { } row && row.Brief.DissId == brief.DissId && Tracks.Count > 0)
        {
            row.SongCount = Tracks.Count;
            OnPropertyChanged(nameof(Subtitle));
        }
    }

    /// <summary>换推荐 / 换回自己的歌单：抬头标题、登录门禁都要跟着变。</summary>
    private void SetRecommended(bool value)
    {
        if (IsRecommendedMode == value)
            return;

        PlaylistCatalog.Current.Select(SelectedPlaylist, value);
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(NeedsLogin));
        OnPropertyChanged(nameof(IsRecommended));
        OnPropertyChanged(nameof(PlaylistSourceText));
        OnPropertyChanged(nameof(IsGateVisible));
        OnPropertyChanged(nameof(IsEmptyVisible));
    }

    /// <summary>点侧栏子项或歌单页里的某一项：选中它、切到歌单页、拉歌。</summary>
    [RelayCommand]
    private async Task SelectPlaylistAsync(PlaylistRow? row)
    {
        if (row is null)
            return;

        SetRecommended(false);
        SetSelected(row);
        MarkLoaded();

        AppMessage.Navigate(MusicPage.Playlists);
        await LoadSelectedAsync();
    }

    /// <summary>整页重拉一遍，可指定重拉之后选中哪个歌单（新建歌单之后用）。</summary>
    private async Task ReloadAsync(long selectDissId, bool force)
    {
        await LoadAsync(force);

        if (selectDissId >= 0 && Playlists.FirstOrDefault(p => p.Brief.DissId == selectDissId) is { } created)
            await SelectPlaylistAsync(created);
    }

    public async Task LoadSelectedAsync()
    {
        if (SelectedPlaylist is not { } p)
        {
            ClearTracks();
            return;
        }

        EmptyText = p.IsFavorite
            ? "「我喜欢」里还没有歌"
            // 歌单广场里有一部分歌单老接口读不出曲目（实测整张回空），别让用户以为是自己的歌单空了。
            : IsRecommendedMode
                ? "这张歌单读不到歌，回首页换一张试试"
                : "这个歌单里还没有歌";

        if (p.IsFavorite)
        {
            // 「我喜欢」是内置目录，歌走 CgiGetDiss（dirid=201），不是普通歌单那套接口。
            await LoadTracksAsync($"正在加载「{p.Name}」…", ct => QQMusicClient.GetLikedAsync(ct: ct));
        }
        else
        {
            await LoadTracksAsync($"正在加载「{p.Name}」…",
                ct => QQMusicClient.GetPlaylistSongsAsync(p.Brief.DissId, 300, ct));
        }
    }

    /// <summary>
    /// 列表到手，把这张歌单的曲目记进共享索引。
    ///
    /// 右键 / 播放条「添加到」判重读的就是这份索引：写接口对重复项幂等，
    /// 不判重的话用户会看到「已加进 XX」而歌单没变化。打开过一次就够，之后不用再拉。
    /// 空列表不登记——「没读到」和「一首都没有」是两回事，登记成空会把后来的添加全当成不存在。
    /// </summary>
    protected override void OnTracksFilled()
    {
        if (SelectedPlaylist is not { } playlist || playlist.Brief.DissId <= 0 || Tracks.Count == 0)
            return;

        // 接口一次最多给 300 首，更大的歌单这里只登记了前 300；判重时没命中就照常添加。
        PlaylistCatalog.Current.SetMids(playlist.Brief.DissId, Tracks.Select(row => row.Track.Mid));
    }

    /// <summary>「我喜欢」那一行的首数跟着加减，不用为了一首歌重拉整张列表。</summary>
    public void AdjustFavoriteCount(int delta) => PlaylistCatalog.Current.AdjustFavoriteCount(delta);

    /// <summary>改名成功后就地改显示名，不重拉列表（重新拉会把顺序打乱）。</summary>
    public void ApplyRename(PlaylistRow row, string name)
    {
        row.Rename(name);
        OnPropertyChanged(nameof(Subtitle));
    }

    private void OnSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedPlaylist));
        OnPropertyChanged(nameof(HasSelectedPlaylist));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(NeedsLogin));
        OnPropertyChanged(nameof(IsRecommended));
        OnPropertyChanged(nameof(PlaylistSourceText));
        OnPropertyChanged(nameof(IsGateVisible));
        OnPropertyChanged(nameof(IsEmptyVisible));
    }

    // ---------------------------------------------------------------- 删除

    /// <summary>
    /// 把「能不能删、叫什么、多少首」填回给视图，由它组织确认框的文案。
    /// 判断逻辑只写这一份，真正删除时再走 <see cref="DeleteSelectedAsync"/> 复用它。
    /// </summary>
    private void FillDeleteInfo(PlaylistDeleteInfoRequestMessage message)
    {
        if (SelectedPlaylist is not { } row)
        {
            message.Reason = "当前没有打开的歌单";
            return;
        }

        message.Name = row.Name;
        message.SongCount = row.SongCount;
        message.IsFavorite = row.IsFavorite;

        if (row.IsFavorite)
            message.Reason = "「我喜欢」是内置歌单，删不掉";
        else if (IsRecommendedMode)
            message.Reason = "这是别人的歌单，删不掉";
        else if (row.Brief.DirId <= 0)
            message.Reason = "这个歌单还没同步好，先刷新一下再删";
        else
            message.CanDelete = true;
    }

    /// <summary>删除请求在路上。确认框是模态的，这个只管挡住二次触发。</summary>
    [ObservableProperty]
    public partial bool IsDeleting { get; set; }

    /// <summary>
    /// 删除当前歌单。确认框由视图先弹，这里只负责真正动手。
    ///
    /// 删完整页重拉，而不是自己从集合里摘一行：侧栏、抬头、选中项、首数都从同一份
    /// 列表派生，重拉一次就不用逐个去对齐；顺序也会跟账号里一致。
    /// 本地那张封面映射一起清掉，免得 dissId 被复用时顶着别人的旧图。
    /// </summary>
    public async Task<bool> DeleteSelectedAsync()
    {
        if (IsDeleting)
            return false;

        if (SelectedPlaylist is not { } row)
        {
            InfoBarService.Warn("先选一个歌单");
            return false;
        }

        if (row.IsFavorite)
        {
            InfoBarService.Warn("「我喜欢」是内置歌单，删不掉");
            return false;
        }

        if (IsRecommendedMode)
        {
            InfoBarService.Warn("这是别人的歌单，删不掉");
            return false;
        }

        if (row.Brief.DirId <= 0)
        {
            InfoBarService.Warn("这个歌单还没同步好，先刷新一下再删");
            return false;
        }

        IsDeleting = true;
        try
        {
            await QQMusicClient.DeletePlaylistByDirIdAsync(row.Brief.DirId);
            AppSettings.Current.SetPlaylistCover(row.Brief.DissId, null);

            await LoadAsync(force: true);

            InfoBarService.Success($"已删除歌单「{row.Name}」");
            return true;
        }
        catch (Exception ex)
        {
            InfoBarService.Error($"删除歌单失败: {ex.Message}");
            return false;
        }
        finally
        {
            IsDeleting = false;
        }
    }

    // ---------------------------------------------------------------- 封面

    /// <summary>
    /// 换当前歌单的封面, 并同步到 QQ 音乐。
    ///
    /// 顺序是先传图再写歌单: 传图会返回一个图片地址, 写歌单时把这个地址塞进 picurl。
    /// 只有两步都成了才改本地映射, 免得界面上换了、账号里还是旧的。
    /// 本地映射仍然保留一份, 这样切页回来不用重新下这张图。
    /// </summary>
    public async Task<bool> ApplySelectedCoverAsync(string path)
    {
        if (SelectedPlaylist is not { } row)
            return false;

        if (!CanEditCover(row))
            return false;

        if (IsCoverBusy)
            return false;

        IsCoverBusy = true;
        try
        {
            await QQMusicClient.SetPlaylistCoverAsync(row.Brief.DirId, path);
            await row.ApplyPlaylistCoverAsync(path);
            InfoBarService.Success($"「{row.Name}」的封面已同步到 QQ 音乐");
            return true;
        }
        catch (Exception ex)
        {
            InfoBarService.Error($"换封面失败: {ex.Message}");
            return false;
        }
        finally
        {
            IsCoverBusy = false;
        }
    }

    /// <summary>「我喜欢」和别人的推荐歌单都不该被换封面。</summary>
    private bool CanEditCover(PlaylistRow row)
    {
        if (row.IsFavorite)
        {
            InfoBarService.Warn("「我喜欢」是内置歌单, 换不了封面");
            return false;
        }

        if (IsRecommendedMode)
        {
            InfoBarService.Warn("这是别人的歌单, 换不了封面");
            return false;
        }

        return true;
    }
}
