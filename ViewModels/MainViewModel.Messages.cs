using System;
using System.Linq;
using System.Threading.Tasks;
using IzumiMusic.Messaging;
using IzumiMusic.Services;
using IzumiMusic.Services.Runtime;

namespace IzumiMusic.ViewModels;

/// <summary>
/// 外壳收的消息。
///
/// **所有消息处理器都在这里集中注册**：哪条消息由外壳负责、
/// 收到之后是改状态还是开弹窗，一眼能看全。
/// 页面只负责发消息和读共享状态，彼此的协作点都在这一张表里。
/// </summary>
public partial class MainViewModel
{
    private void RegisterMessages()
    {
        // ---------------------------------------------------------- 导航

        AppMessage.Handle<NavigationRequestMessage>(this, message => { _ = SwitchToAsync(message.Page, message.Force); });
        AppMessage.Handle<BackRequestMessage>(this, m => { _ = GoBackAsync(); });
        AppMessage.Handle<SearchRequestMessage>(this, message => { _ = SearchAsync(message.Query); });

        // ---------------------------------------------------------- 播放

        AppMessage.Handle<PlayTrackMessage>(this, message => { _ = PlayAsync(message.Row); });
        AppMessage.Handle<PlayTracksMessage>(this, message => { _ = PlayListAsync(message.Rows, message.Start); });
        AppMessage.Handle<PlaybackCommandMessage>(this, message =>
        {
            switch (message.Command)
            {
                case PlaybackCommandKind.Toggle:
                    TogglePlay();
                    break;
                case PlaybackCommandKind.Next:
                    _ = NextTrackAsync();
                    break;
                case PlaybackCommandKind.Previous:
                    _ = PrevTrackAsync();
                    break;
                case PlaybackCommandKind.Shuffle:
                    ToggleShuffle();
                    break;
                case PlaybackCommandKind.ShufflePlay:
                    _ = ShufflePlayAsync();
                    break;
                case PlaybackCommandKind.CycleRepeat:
                    CycleRepeat();
                    break;
                case PlaybackCommandKind.ToggleLikeCurrent:
                    _ = ToggleLikeCurrentAsync();
                    break;
                case PlaybackCommandKind.StartRadio:
                    _ = StartRadioAsync();
                    break;
            }
        });

        AppMessage.Handle<VolumeMessage>(this, message => Volume = Math.Clamp(message.Level, 0, 100));
        AppMessage.Handle<RemoveFromQueueMessage>(this, message => RemoveFromQueue(message.Row));

        // ---------------------------------------------------------- 收藏

        AppMessage.Handle<ToggleLikeRequestMessage>(this, message => { _ = ToggleLikeAsync(message.Row); });

        // ---------------------------------------------------------- 账号

        AppMessage.Handle<LoginRequestMessage>(this, _ => OpenLogin());
        AppMessage.Handle<LogoutRequestMessage>(this, m => { _ = LogoutAsync(); });

        // ---------------------------------------------------------- 状态与提示

        AppMessage.Handle<StatusMessage>(this, message =>
        {
            SetStatus(message.Text);

            if (!message.InfoBar)
                return;

            switch (message.Level)
            {
                case StatusLevel.Success:
                    InfoBarService.InfoBarManager.Success("成功", message.Text);
                    break;
                case StatusLevel.Warning:
                    InfoBarService.InfoBarManager.Warning("警告", message.Text);
                    break;
                case StatusLevel.Error:
                    InfoBarService.InfoBarManager.Error("错误", message.Text, duration: 5200);
                    break;
                default:
                    InfoBarService.InfoBarManager.Information("提示", message.Text);
                    break;
            }
        });

        // ---------------------------------------------------------- 弹窗

        AppMessage.Handle<DialogClosedMessage>(this, message =>
        {
            switch (message.Kind)
            {
                case DialogKind.Login:
                    if (IsLoginOpen)
                        CloseLogin();
                    break;
                case DialogKind.CreatePlaylist:
                    if (IsAddPlaylistOpen)
                        CloseAddPlaylist();
                    break;
                case DialogKind.RenamePlaylist:
                    if (IsRenameOpen)
                        CloseRename();
                    break;
            }
        });

        AppMessage.Handle<RenamePlaylistRequestMessage>(this, _ => OpenRename());
        AppMessage.Handle<NewPlaylistCoverMessage>(this, message =>SetNewPlaylistCover(message.Bitmap, message.Path));
        AppMessage.Handle<ClearNewPlaylistCoverMessage>(this, _ => ClearNewPlaylistCover());
        AppMessage.Handle<SubmitCreatePlaylistMessage>(this, message =>  message.Completion = SubmitCreatePlaylistAsync(message));
        AppMessage.Handle<SubmitRenamePlaylistMessage>(this, message => message.Completion = SubmitRenamePlaylistAsync(message));
        AppMessage.Handle<CloseLyricsRequestMessage>(this, _ => { IsLyricsOpen = false; });
        AppMessage.Handle<ShutdownMessage>(this, _ => Dispose());

        // ---------------------------------------------------------- 窗口

        AppMessage.Handle<ToggleDesktopLyricsMessage>(this, _ => ToggleDesktopLyrics());
        AppMessage.Handle<FullScreenButtonMessage>(this, message => FullScreenButtonIsVisible = message.Visible);
        AppMessage.Handle<DesktopLyricsClosedMessage>(this, _ => { if (IsDesktopLyricsOpen) IsDesktopLyricsOpen = false; });

        // 设置页直接写配置，外壳这边把绑在旧值上的属性重新喊一遍。
        AppMessage.Handle<DesktopLyricsStyleChangedMessage>(this, _ =>
        {
            OnPropertyChanged(nameof(IsDesktopLyricsTwoLine));
            OnPropertyChanged(nameof(DesktopLyricsFontSize));
            OnPropertyChanged(nameof(DesktopLyricsFont));
            OnPropertyChanged(nameof(DesktopLyricsFontFamily));
        });

        // ---------------------------------------------------------- 曲目右键菜单

        AppMessage.Handle<TrackMenuRequestMessage>(this, FillTrackMenu);
        AppMessage.Handle<TrackMenuInvokedMessage>(this, message => { _ = InvokeTrackMenuAsync(message); });
    }

    private async Task SubmitCreatePlaylistAsync(SubmitCreatePlaylistMessage message)
    {
        await CreatePlaylistAsync();
        message.Error = HasPlaylistError ? PlaylistError : "";
    }

    private async Task SubmitRenamePlaylistAsync(SubmitRenamePlaylistMessage message)
    {
        await RenameAsync();
        message.Error = HasRenameError ? RenameError : "";
    }

    /// <summary>
    /// 外壳能提供的那几项右键动作。
    /// 页面上的差异（「从歌单移除」只在歌单页）用页面自己的声明判断，
    /// View 只管把这里给出的项画出来。
    /// </summary>
    private void FillTrackMenu(TrackMenuRequestMessage message)
    {
        message.Commands.Add(new TrackMenuCommand("复制歌名", TrackMenuAction.CopyTitle));
        message.Commands.Add(new TrackMenuCommand("复制歌名和歌手", TrackMenuAction.CopyTitleAndArtist));
        message.Commands.Add(new TrackMenuCommand($"查看歌手 {message.Row.Artist}", TrackMenuAction.ViewArtist));
        message.Commands.Add(new TrackMenuCommand($"查看专辑 {message.Row.Album}", TrackMenuAction.ViewAlbum));
        message.Commands.Add(new TrackMenuCommand("添加到播放列表", TrackMenuAction.AddToQueue));

        // 歌单不进一级菜单：换成二级「添加到」的子项（View 那边建菜单）。
        // 未登录时一条都不给，View 会摆一条灰的「登录后可加到歌单」说明为什么没有。
        if (IsLoggedIn)
        {
            foreach (var playlist in Playlists.ToList())
                message.PlaylistTargets.Add(new TrackMenuCommand(
                    playlist.Name, TrackMenuAction.AddToPlaylist, Playlist: playlist));
        }

        var page = PageCatalog.Current.CurrentPage;
        if (page is { CanRemoveFromPlaylist: true } && PlaylistCatalog.Current.Selected is { } current)
            message.Commands.Add(new TrackMenuCommand(
                $"从「{current.Name}」移除", TrackMenuAction.RemoveFromPlaylist, IsDanger: true, Playlist: current));

        if (page is { CanRemoveFromLocal: true })
            message.Commands.Add(new TrackMenuCommand("从列表中移除", TrackMenuAction.RemoveFromLocal, IsDanger: true));
    }

    private async Task InvokeTrackMenuAsync(TrackMenuInvokedMessage message)
    {
        switch (message.Action)
        {
            case TrackMenuAction.ViewArtist:
                await ViewArtistAsync(message.Row);
                break;
            case TrackMenuAction.ViewAlbum:
                await ViewAlbumAsync(message.Row);
                break;
            case TrackMenuAction.AddToQueue:
                await AddToQueueAsync(message.Row);
                break;
            case TrackMenuAction.AddToPlaylist when message.Playlist is { } playlist:
                await AddToPlaylistAsync(message.Row, playlist);
                break;
            case TrackMenuAction.RemoveFromPlaylist:
                await RemoveFromCurrentPlaylistAsync(message.Row);
                break;
            case TrackMenuAction.RemoveFromLocal:
                await RemoveLocalTrackAsync(message.Row);
                break;
        }
    }
}
