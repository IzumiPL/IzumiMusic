using System;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using IzumiMusic.Models;
using IzumiMusic.Messaging;
using IzumiMusic.Services;
using IzumiMusic.Services.QQMusic;
using IzumiMusic.Services.Runtime;

namespace IzumiMusic.ViewModels;

/// <summary>
/// 单曲上的动作：收藏、加进歌单、从歌单移除、按歌手 / 专辑去搜。
///
/// 这些都由「右键一行」或「点行尾那颗心」触发，彼此只有一处交集：
/// 做完之后要刷新歌单计数，所以放在一起。
/// </summary>
public partial class MainViewModel
{
    // ---------------------------------------------------------------- 我喜欢

    /// <summary>播放条 / 歌词页上那颗心：收的是「正在播的这首」。</summary>
    [RelayCommand]
    private Task ToggleLikeCurrentAsync()
    {
        return ToggleLikeAsync(CurrentTrack);
    }

    [RelayCommand]
    private async Task ToggleLikeAsync(TrackRow? row)
    {
        if (row is null)
            return;

        // 本地文件没有 mid，「我喜欢」是账号里的在线歌单，塞不进去。
        if (row.Track.IsLocal)
        {
            InfoBarService.Warn("本地文件不能收藏到「我喜欢」");
            return;
        }

        if (!IsLoggedIn)
        {
            InfoBarService.Warn("登录后才能收藏到「我喜欢」");
            return;
        }

        // 状态以全局索引为准：同一条歌在别的页面可能正显示着相反的心形。
        var target = !IsLiked(row.Track.Mid);

        // 先改界面再发请求：心形要立刻跟手，失败再翻回去。
        SetLikedLocal(row.Track, target);
        try
        {
            await QQMusicClient.SetLikedAsync(row.Track, target);
            InfoBarService.Success(target ? $"已收藏「{row.Title}」" : $"已从「我喜欢」移除「{row.Title}」");

            // 正停在「我喜欢」页时取消收藏，这一行就该从当前列表里消失，
            // 不然用户看到的是「心空了但歌还在」。
            if (!target && IsFavoritePage)
                DropRow(row);

            PlaylistCatalog.Current.AdjustFavoriteCount(target ? 1 : -1);

            // 心形的通知不在这里发：收藏索引一变，下面的 OnLikedCatalogChanged 会统一通知，
            // 不管这次是从心形按钮、右键菜单还是播放条 More 改的。
        }
        catch (Exception ex)
        {
            SetLikedLocal(row.Track, !target);
            InfoBarService.Error($"收藏失败：{ex.Message}");
        }
    }

    private static bool IsFavoritePage =>
        PageCatalog.Current.CurrentKind == MusicPage.Playlists
        && PlaylistCatalog.Current.Selected is { IsFavorite: true };

    /// <summary>
    /// 收藏索引变了：正在播的那首跟着重画。
    ///
    /// 播放条 / 歌词页那颗心绑的是 <see cref="IsCurrentLiked"/>，而它的值来自共享索引——
    /// 索引可能被三个入口改掉（心形按钮、曲目行右键、播放条 More 的「添加到 · 我喜欢」）。
    /// 以前只有「点心形」那条路径自己发一遍通知，于是从菜单里加进去之后，
    /// 索引变了、心却没变红。同一个状态有两套刷新逻辑，迟早会分叉，收在这里一份。
    /// </summary>
    private void OnLikedCatalogChanged(object? sender, LikedChangedEventArgs e)
    {
        // 空 mid 表示整份索引换了（登录 / 退出 / 全量刷新），所有行都要重算，不只是某一首。
        if (e.Mid.Length > 0 && !string.Equals(e.Mid, CurrentTrack?.Track.Mid, StringComparison.Ordinal))
            return;

        OnPropertyChanged(nameof(IsCurrentLiked));
        OnPropertyChanged(nameof(LikedToolTip));
        OnPropertyChanged(nameof(LikedData));
    }

    // ---------------------------------------------------------------- 歌单

    /// <summary>把一行加进某个歌单。「我喜欢」走同一个接口，只是 dirId 固定 201。</summary>
    public async Task AddToPlaylistAsync(TrackRow row, PlaylistRow playlist)
    {
        if (row.Track.IsLocal)
        {
            InfoBarService.Warn("本地文件不能加进在线歌单");
            return;
        }

        if (!IsLoggedIn)
        {
            InfoBarService.Warn("登录后才能改歌单");
            return;
        }

        var dirId = playlist.IsFavorite ? QQMusicClient.FavoriteDirId : playlist.Brief.DirId;
        if (dirId <= 0)
        {
            InfoBarService.Warn($"「{playlist.Name}」没有可用的编号，先刷新一下歌单");
            return;
        }

        // 已经在里面就别再调写接口。AddSonglist 对重复项是幂等的（照样返回成功、首数不变），
        // 不拦的话用户看到「已加进 XX」，切过去一看还是原来那几首。
        if (await IsAlreadyInPlaylistAsync(playlist, row.Track))
        {
            InfoBarService.Warn($"「{row.Title}」已经在「{playlist.Name}」里了");
            return;
        }

        try
        {
            await QQMusicClient.SetSongInPlaylistAsync(dirId, row.Track, add: true);
            playlist.AddSongCount(1);
            PlaylistCatalog.Current.NoteSong(playlist.Brief.DissId, row.Track.Mid, present: true);
            if (playlist.IsFavorite)
                SetLikedLocal(row.Track, true);

            InfoBarService.Success($"已把「{row.Title}」加进「{playlist.Name}」");
        }
        catch (Exception ex)
        {
            InfoBarService.Error($"加进歌单失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 这首歌是不是已经在这张歌单里。
    ///
    /// 「我喜欢」有全量索引（<see cref="LikedCatalog"/>）；别的歌单用会话内缓存
    /// （打开过歌单页就登记过）。缓存里没有就先拉一次——一次最多 300 首，
    /// 超过 300 首的大歌单只能拿已知的那部分判，没命中就照常添加，宁漏判不误拦。
    /// 拉不到（没网 / 接口回空）也照常添加：判重是为了少一次无效写入，不是拦截用户。
    /// </summary>
    private async Task<bool> IsAlreadyInPlaylistAsync(PlaylistRow playlist, Track track)
    {
        if (track.Mid.Length == 0)
            return false;

        if (playlist.IsFavorite)
            return LikedCatalog.Current.IsLiked(track.Mid);

        var dissId = playlist.Brief.DissId;
        if (dissId <= 0)
            return false;

        if (PlaylistCatalog.Current.TryGetMids(dissId, out var known))
            return known.Contains(track.Mid);

        try
        {
            var songs = await QQMusicClient.GetPlaylistSongsAsync(dissId, 300);
            if (songs.Count == 0)
                return false;

            PlaylistCatalog.Current.SetMids(dissId, songs.Select(song => song.Mid));
            return PlaylistCatalog.Current.TryGetMids(dissId, out known) && known.Contains(track.Mid);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>从当前打开的这个歌单里移除一行。移完顺手把列表里的序号重排。</summary>
    public async Task RemoveFromCurrentPlaylistAsync(TrackRow row)
    {
        if (PlaylistCatalog.Current.Selected is not { } playlist)
        {
            InfoBarService.Warn("当前没有打开的歌单");
            return;
        }

        var dirId = playlist.IsFavorite ? QQMusicClient.FavoriteDirId : playlist.Brief.DirId;
        if (dirId <= 0)
        {
            InfoBarService.Warn($"「{playlist.Name}」没有可用的编号，先刷新一下");
            return;
        }

        try
        {
            await QQMusicClient.SetSongInPlaylistAsync(dirId, row.Track, add: false);
            playlist.AddSongCount(-1);
            PlaylistCatalog.Current.NoteSong(playlist.Brief.DissId, row.Track.Mid, present: false);
            if (playlist.IsFavorite)
                SetLikedLocal(row.Track, false);

            DropRow(row);
            InfoBarService.Success($"已从「{playlist.Name}」移除「{row.Title}」");
        }
        catch (Exception ex)
        {
            InfoBarService.Error($"移除失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 右键「从列表中移除」, 本地音乐页专用。
    ///
    /// 只把这条记录从列表和配置里藏起来, 磁盘上的文件一个字节都不动;
    /// 藏过的路径会写进配置, 下次扫描也不会再冒出来, 设置页可以一键恢复。
    /// </summary>
    public Task RemoveLocalTrackAsync(TrackRow? row)
    {
        if (row is null)
            return Task.CompletedTask;

        if (!row.Track.IsLocal)
        {
            InfoBarService.Warn("只有本地文件才能从列表里移除");
            return Task.CompletedTask;
        }

        AppSettings.Current.HideLocalTrack(row.Track.LocalPath);
        DropRow(row);
        InfoBarService.Success($"已从本地列表移除「{row.Title}」, 到设置里可以恢复");
        return Task.CompletedTask;
    }

    /// <summary>
    /// 从当前页面列表里摘掉一行并重排序号。
    /// 队列里也有一份同样的行（它是播放时拍的快照），一并不动声色地去掉，
    /// 免得自动续播又把它翻出来。
    /// </summary>
    private void DropRow(TrackRow row)
    {
        // 行在哪个页面由页面自己认领，外壳不直接改别人的集合。
        AppMessage.Send(new DropTrackRowMessage(row));

        _queue.Remove(row);
        SyncQueueView();
        if (ReferenceEquals(Selected, row))
            Selected = null;
    }

    // ---------------------------------------------------------------- 歌手 / 专辑

    /// <summary>右键「查看歌手」：把歌手名丢进搜索框，跳到搜索页。</summary>
    public Task ViewArtistAsync(TrackRow row) => SearchForAsync(row.Artist);

    /// <summary>右键「查看专辑」：同上，用专辑名搜。</summary>
    public Task ViewAlbumAsync(TrackRow row) => SearchForAsync(row.Album);

    private async Task SearchForAsync(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword))
        {
            InfoBarService.Warn("这一项没有名字可搜");
            return;
        }

        Query = keyword;
        await SearchAsync(keyword);
    }
}
