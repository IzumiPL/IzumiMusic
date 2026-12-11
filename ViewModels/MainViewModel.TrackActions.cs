using System;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using IzumiMusic.Models;
using IzumiMusic.Services;
using IzumiMusic.Services.QQMusic;
using IzumiMusic.ViewModels.Pages;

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
            SayWarn("本地文件不能收藏到「我喜欢」");
            return;
        }

        if (!IsLoggedIn)
        {
            SayWarn("登录后才能收藏到「我喜欢」");
            return;
        }

        // 状态以全局索引为准：同一条歌在别的页面可能正显示着相反的心形。
        var target = !IsLiked(row.Track.Mid);

        // 先改界面再发请求：心形要立刻跟手，失败再翻回去。
        SetLikedLocal(row.Track, target);
        try
        {
            await QQMusicClient.SetLikedAsync(row.Track, target);
            SaySuccess(target ? $"已收藏「{row.Title}」" : $"已从「我喜欢」移除「{row.Title}」");

            // 正停在「我喜欢」页时取消收藏，这一行就该从当前列表里消失，
            // 不然用户看到的是「心空了但歌还在」。
            if (!target && IsFavoritePage)
                DropRow(row);

            PlaylistsPage.AdjustFavoriteCount(target ? 1 : -1);
            OnPropertyChanged(nameof(LikedToolTip));
            OnPropertyChanged(nameof(LikedData));
            // OnPropertyChanged(nameof(HasCurrentLyric));
            // OnPropertyChanged(nameof(IsCurrentLiked));
        }
        catch (Exception ex)
        {
            SetLikedLocal(row.Track, !target);
            SayError($"收藏失败：{ex.Message}");
        }
    }

    private bool IsFavoritePage =>
        CurrentPage is PlaylistsPageViewModel { SelectedPlaylist.IsFavorite: true };

    // ---------------------------------------------------------------- 歌单

    /// <summary>把一行加进某个歌单。「我喜欢」走同一个接口，只是 dirId 固定 201。</summary>
    public async Task AddToPlaylistAsync(TrackRow row, PlaylistRow playlist)
    {
        if (row.Track.IsLocal)
        {
            SayWarn("本地文件不能加进在线歌单");
            return;
        }

        if (!IsLoggedIn)
        {
            SayWarn("登录后才能改歌单");
            return;
        }

        var dirId = playlist.IsFavorite ? QQMusicClient.FavoriteDirId : playlist.Brief.DirId;
        if (dirId <= 0)
        {
            SayWarn($"「{playlist.Name}」没有可用的编号，先刷新一下歌单");
            return;
        }

        try
        {
            await QQMusicClient.SetSongInPlaylistAsync(dirId, row.Track, add: true);
            playlist.AddSongCount(1);
            if (playlist.IsFavorite)
                SetLikedLocal(row.Track, true);

            SaySuccess($"已把「{row.Title}」加进「{playlist.Name}」");
        }
        catch (Exception ex)
        {
            SayError($"加进歌单失败：{ex.Message}");
        }
    }

    /// <summary>从当前打开的这个歌单里移除一行。移完顺手把列表里的序号重排。</summary>
    public async Task RemoveFromCurrentPlaylistAsync(TrackRow row)
    {
        if (PlaylistsPage.SelectedPlaylist is not { } playlist)
        {
            SayWarn("当前没有打开的歌单");
            return;
        }

        var dirId = playlist.IsFavorite ? QQMusicClient.FavoriteDirId : playlist.Brief.DirId;
        if (dirId <= 0)
        {
            SayWarn($"「{playlist.Name}」没有可用的编号，先刷新一下");
            return;
        }

        try
        {
            await QQMusicClient.SetSongInPlaylistAsync(dirId, row.Track, add: false);
            playlist.AddSongCount(-1);
            if (playlist.IsFavorite)
                SetLikedLocal(row.Track, false);

            DropRow(row);
            SaySuccess($"已从「{playlist.Name}」移除「{row.Title}」");
        }
        catch (Exception ex)
        {
            SayError($"移除失败：{ex.Message}");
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
            SayWarn("只有本地文件才能从列表里移除");
            return Task.CompletedTask;
        }

        AppSettings.Current.HideLocalTrack(row.Track.LocalPath);
        DropRow(row);
        SaySuccess($"已从本地列表移除「{row.Title}」, 到设置里可以恢复");
        return Task.CompletedTask;
    }

    /// <summary>
    /// 从当前页面列表里摘掉一行并重排序号。
    /// 队列里也有一份同样的行（它是播放时拍的快照），一并不动声色地去掉，
    /// 免得自动续播又把它翻出来。
    /// </summary>
    private void DropRow(TrackRow row)
    {
        var tracks = CurrentPage.Tracks;
        var index = tracks.IndexOf(row);
        if (index < 0)
            return;

        tracks.RemoveAt(index);
        for (var i = index; i < tracks.Count; i++)
            tracks[i].Index = i + 1;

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
            SayWarn("这一项没有名字可搜");
            return;
        }

        Query = keyword;
        await SearchAsync("");
    }
}
