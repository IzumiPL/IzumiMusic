using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IzumiMusic.Models;
using IzumiMusic.Services;
using IzumiMusic.Services.QQMusic;

namespace IzumiMusic.ViewModels.Pages;

/// <summary>
/// 我的歌单。侧栏展开后的子项和这个页面共用 <see cref="MainViewModel.Playlists"/>，
/// 选中状态挂在 <see cref="PlaylistRow.IsSelected"/> 上，所以两处高亮天然同步。
/// </summary>
public sealed partial class PlaylistsPageViewModel : PageViewModel
{
    /// <summary>歌单列表只允许一个人拉：侧栏预取和切页可能同时发生。</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// 当前铺的是首页 / 精选里点开的「别人的歌单」。
    ///
    /// 它不属于当前账号，所以不进 <see cref="MainViewModel.Playlists"/>，
    /// 侧栏「我的歌单」里也不会凭空多出一行；但页面要能正常显示，
    /// 所以这个状态下不能因为「没登录」就把整页换成登录引导。
    /// </summary>
    private bool _isRecommended;

    public PlaylistsPageViewModel(MainViewModel shell) : base(shell)
    {
    }

    public override MusicPage Kind => MusicPage.Playlists;

    public override string Title => _isRecommended ? "推荐歌单" : "我的歌单";

    public override string Subtitle => SelectedPlaylist is { } p
        // 推荐歌单读完之前不知道首数，先只报名字，免得标题栏闪一下「空歌单」。
        ? _isRecommended ? p.Name : $"{p.Name} · {p.CountText}"
        : "你自己建的歌单";

    /// <summary>推荐歌单不需要账号，所以这个状态下一律认为「不需要登录」。</summary>
    public override bool NeedsLogin => !_isRecommended;

    /// <summary>抬头那颗「…」菜单管的是自己的歌单（刷新 / 改名），推荐歌单上没有这些动作。</summary>
    public bool IsRecommended => _isRecommended;

    /// <summary>抬头那行来源说明：自己的歌单是同步来的，推荐歌单是首页挑出来的。</summary>
    public string PlaylistSourceText => _isRecommended ? "来自推荐" : "同步自 QQ 音乐";

    public override bool CanRemoveFromPlaylist => true;

    public override string GateText => "登录后读取你在 QQ 音乐里的歌单";

    [ObservableProperty]
    public partial PlaylistRow? SelectedPlaylist { get; set; }

    /// <summary>换封面是一次上传加一次写接口, 期间别让用户连点。</summary>
    [ObservableProperty]
    public partial bool IsCoverBusy { get; set; }

    public bool HasSelectedPlaylist => SelectedPlaylist is not null;

    partial void OnSelectedPlaylistChanged(PlaylistRow? value)
    {
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(HasSelectedPlaylist));
    }

    public override async Task LoadAsync(bool force = false)
    {
        if (Loaded && !force)
            return;

        if (!Shell.IsLoggedIn && !_isRecommended)
        {
            ShowGate("未登录：歌单需要账号");
            return;
        }

        await _gate.WaitAsync();
        try
        {
            if (!_isRecommended && (Playlists.Count == 0 || force))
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
            ?? Playlists.FirstOrDefault(p => p.Brief.SongCount > 0)
            ?? Playlists.FirstOrDefault());
    }

    /// <summary>只改选中状态，不动列表。</summary>
    public void SetSelected(PlaylistRow? row)
    {
        SelectedPlaylist = row;
        foreach (var p in Playlists)
            p.IsSelected = ReferenceEquals(p, row);
    }

    /// <summary>
    /// 首页 / 精选里点开一张推荐歌单：切到这一页，把整张铺进列表，不自动播。
    ///
    /// 它和「我的歌单」共用一个页面但不是一个东西：不进侧栏列表，也不改当前账号的歌单缓存，
    /// 只是临时占住选中项——点别的歌单、刷新或退出登录就会换掉。
    /// </summary>
    public async Task ShowRecommendedAsync(PlaylistBrief brief)
    {
        SetRecommended(true);
        SetSelected(new PlaylistRow(brief));
        MarkLoaded();

        await Shell.SwitchToAsync(this);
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
        if (_isRecommended == value)
            return;

        _isRecommended = value;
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
        await Shell.SwitchToAsync(this);
        await LoadSelectedAsync();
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
            : _isRecommended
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

    /// <summary>「我喜欢」那一行的首数跟着加减，不用为了一首歌重拉整张列表。</summary>
    public void AdjustFavoriteCount(int delta)
    {
        var favorite = Playlists.FirstOrDefault(p => p.IsFavorite);
        if (favorite is null || delta == 0)
            return;

        favorite.AddSongCount(delta);
        if (ReferenceEquals(SelectedPlaylist, favorite))
            OnPropertyChanged(nameof(Subtitle));
    }

    /// <summary>改名成功后就地改显示名，不重拉列表（重新拉会把顺序打乱）。</summary>
    public void ApplyRename(PlaylistRow row, string name) => row.Rename(name);

    // ---------------------------------------------------------------- 删除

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
            Shell.SayWarn("先选一个歌单");
            return false;
        }

        if (row.IsFavorite)
        {
            Shell.SayWarn("「我喜欢」是内置歌单，删不掉");
            return false;
        }

        if (_isRecommended)
        {
            Shell.SayWarn("这是别人的歌单，删不掉");
            return false;
        }

        if (row.Brief.DirId <= 0)
        {
            Shell.SayWarn("这个歌单还没同步好，先刷新一下再删");
            return false;
        }

        IsDeleting = true;
        try
        {
            await QQMusicClient.DeletePlaylistByDirIdAsync(row.Brief.DirId);
            AppSettings.Current.SetPlaylistCover(row.Brief.DissId, null);

            await LoadAsync(force: true);

            Shell.SaySuccess($"已删除歌单「{row.Name}」");
            return true;
        }
        catch (Exception ex)
        {
            Shell.SayError($"删除歌单失败: {ex.Message}");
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
            Shell.SaySuccess($"「{row.Name}」的封面已同步到 QQ 音乐");
            return true;
        }
        catch (Exception ex)
        {
            Shell.SayError($"换封面失败: {ex.Message}");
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
            Shell.SayWarn("「我喜欢」是内置歌单, 换不了封面");
            return false;
        }

        if (_isRecommended)
        {
            Shell.SayWarn("这是别人的歌单, 换不了封面");
            return false;
        }

        return true;
    }
}
