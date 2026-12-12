using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IzumiMusic.Messaging;
using IzumiMusic.Services;
using IzumiMusic.Services.QQMusic;
using IzumiMusic.Services.Runtime;

namespace IzumiMusic.ViewModels;

/// <summary>
/// 歌单的两个对话框：新建、改名。
///
/// 它们都盖在整窗口上（OverlayHost 里），所以状态放在外壳上，
/// 不放在歌单页的 ViewModel 里——窗口的 DataContext 才是外壳。
/// </summary>
public partial class MainViewModel
{
    // ---------------------------------------------------------------- 新建

    [ObservableProperty]
    public partial bool IsAddPlaylistOpen { get; set; }

    [ObservableProperty]
    public partial string NewPlaylistName { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlaylistError))]
    public partial string PlaylistError { get; set; } = "";

    [ObservableProperty]
    public partial bool IsCreatingPlaylist { get; set; }

    public bool HasPlaylistError => PlaylistError.Length > 0;

    /// <summary>
    /// 新建歌单时挑的那张封面。
    ///
    /// 建完歌单之后立刻上传并写进歌单, 所以账号里看到的就是这张;
    /// 本机配置里也留一份, 重开应用不用再下一次图。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNewPlaylistCover))]
    public partial Bitmap? NewPlaylistCover { get; set; }

    public bool HasNewPlaylistCover => NewPlaylistCover is not null;

    /// <summary>封面源文件路径。空串表示没选, 建完歌单就按接口给的封面走。</summary>
    public string NewPlaylistCoverPath { get; private set; } = "";

    /// <summary>视图选完文件后把解码好的图交回来。路径单独记一份, 建歌单成功后要写进配置。</summary>
    public void SetNewPlaylistCover(Bitmap bitmap, string path)
    {
        if (path.Length == 0)
            return;

        NewPlaylistCover = bitmap;
        NewPlaylistCoverPath = path;
    }

    public void ClearNewPlaylistCover()
    {
        NewPlaylistCover = null;
        NewPlaylistCoverPath = "";
    }

    [RelayCommand]
    private void OpenAddPlaylist()
    {
        if (!IsLoggedIn)
        {
            InfoBarService.Warn("登录后才能新建歌单");
            return;
        }

        NewPlaylistName = "";
        PlaylistError = "";
        ClearNewPlaylistCover();
        IsAddPlaylistOpen = true;
        AppMessage.OpenDialog(DialogKind.CreatePlaylist);
    }

    [RelayCommand]
    private void CloseAddPlaylist()
    {
        IsAddPlaylistOpen = false;
        IsCreatingPlaylist = false;
        AppMessage.CloseDialog(DialogKind.CreatePlaylist);
    }

    [RelayCommand]
    private async Task CreatePlaylistAsync()
    {
        if (IsCreatingPlaylist)
            return;

        var name = NewPlaylistName.Trim();
        if (name.Length == 0)
        {
            PlaylistError = "给歌单起个名字";
            return;
        }

        IsCreatingPlaylist = true;
        PlaylistError = "";
        try
        {
            var tid = await QQMusicClient.CreatePlaylistAsync(name);

            // 建歌单的接口带不上封面, 只能建完再补一步:
            // 先按 tid 换到 dirId, 传图 + 写 picurl, 最后本地也记一份映射。
            if (NewPlaylistCoverPath is { Length: > 0 } coverPath)
                await SyncNewPlaylistCoverAsync(tid, coverPath);

            // 这里不自己关对话框：窗口那一侧看到没有错误就让 ActionDialog 正常关闭，
            // 两条路各自只做一件事，免得同一个弹窗被关两次。
            AppMessage.Send(new PlaylistReloadRequestMessage(tid, Force: true));

            InfoBarService.Success($"已创建歌单「{name}」");
        }
        catch (Exception ex)
        {
            PlaylistError = ex.Message;
        }
        finally
        {
            IsCreatingPlaylist = false;
        }
    }

    /// <summary>
    /// 给刚建好的歌单补封面。失败不影响歌单本身, 只把原因说出来。
    /// </summary>
    private async Task SyncNewPlaylistCoverAsync(long tid, string path)
    {
        try
        {
            var brief = (await QQMusicClient.GetMyPlaylistsAsync())
                .FirstOrDefault(p => p.DissId == tid);

            // 刚建好的歌单偶尔还没出现在列表里, 这时只能先记在本机。
            if (brief is { DirId: > 0 })
                await QQMusicClient.SetPlaylistCoverAsync(brief.DirId, path);
        }
        catch (Exception ex)
        {
            InfoBarService.Warn($"歌单建好了, 封面没同步上去: {ex.Message}");
        }

        AppSettings.Current.SetPlaylistCover(tid, path);
    }

    // ---------------------------------------------------------------- 改名

    [ObservableProperty]
    public partial bool IsRenameOpen { get; set; }

    [ObservableProperty]
    public partial string RenameText { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRenameError))]
    public partial string RenameError { get; set; } = "";

    [ObservableProperty]
    public partial bool IsRenaming { get; set; }

    public bool HasRenameError => RenameError.Length > 0;

    public string RenameTitle => $"重命名「{PlaylistCatalog.Current.Selected?.Name}」";

    partial void OnIsRenameOpenChanged(bool value)
    {
        if (value)
            OnPropertyChanged(nameof(RenameTitle));
    }

    /// <summary>歌单页「…」里的改名：预填当前名字，改的永远是当前打开的那个歌单。</summary>
    [RelayCommand]
    private void OpenRename()
    {
        if (PlaylistCatalog.Current.Selected is not { } playlist)
        {
            InfoBarService.Warn("先选一个歌单");
            return;
        }

        if (playlist.IsFavorite)
        {
            InfoBarService.Warn("「我喜欢」是内置歌单，改不了名字");
            return;
        }

        RenameText = playlist.Name;
        RenameError = "";
        IsRenameOpen = true;
        AppMessage.OpenDialog(DialogKind.RenamePlaylist, RenameTitle);
    }

    [RelayCommand]
    private void CloseRename()
    {
        IsRenameOpen = false;
        IsRenaming = false;
        AppMessage.CloseDialog(DialogKind.RenamePlaylist);
    }

    [RelayCommand]
    private async Task RenameAsync()
    {
        if (IsRenaming || PlaylistCatalog.Current.Selected is not { } playlist)
            return;

        var name = RenameText.Trim();
        if (name.Length == 0 || name.Length > 20)
        {
            RenameError = "歌单名要 1–20 个字";
            return;
        }

        if (name == playlist.Name)
            return;

        IsRenaming = true;
        RenameError = "";
        try
        {
            await QQMusicClient.RenamePlaylistAsync(playlist.Brief.DissId, name);
            AppMessage.Send(new PlaylistRenamedMessage(playlist, name));
            InfoBarService.Success($"已改名为「{name}」");
        }
        catch (Exception ex)
        {
            RenameError = ex.Message;
        }
        finally
        {
            IsRenaming = false;
        }
    }
}
