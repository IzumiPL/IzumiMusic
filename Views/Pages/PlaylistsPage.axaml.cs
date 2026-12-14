using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using IzumiMusic.Messaging;
using IzumiMusic.Services;
using IzumiMusic.Views.Dialogs;

namespace IzumiMusic.Views.Pages;

/// <summary>
/// 我的歌单页：大封面抬头 + 曲目表。
///
/// 页面上的几个动作（刷新 / 改名 / 换封面 / 删除）都要落到 ViewModel 的业务上，
/// 但这里**不再持有 ViewModel**：一律发消息，由歌单页自己认领。
/// 唯一留在视图这边的是「文件选择器」和「确认框」——它们只有 TopLevel 才能做。
/// </summary>
public partial class PlaylistsPage : UserControl
{
    /// <summary>文件对话框开着时再点一次会叠出第二个，用它挡住。</summary>
    private bool _pickingCover;

    public PlaylistsPage()
    {
        InitializeComponent();
    }

    /// <summary>「…」里的刷新：整页重拉一遍，包括歌单列表。</summary>
    private void OnRefreshClick(object? sender, RoutedEventArgs e)
        => AppMessage.Send(new PlaylistReloadRequestMessage(-1, Force: true));

    /// <summary>「…」里的改名：对话框挂在窗口上，所以交给外壳去开。</summary>
    private void OnRenameClick(object? sender, RoutedEventArgs e)
        => AppMessage.Send(new RenamePlaylistRequestMessage());

    /// <summary>
    /// 「…」里的换封面：选图 → 解码 → 交给歌单页上传并写进歌单。
    /// QQ 音乐那边会跟着换，换台机器登录也能看到。
    /// </summary>
    private async void OnChangeCoverClick(object? sender, RoutedEventArgs e)
    {
        if (_pickingCover)
            return;

        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider is null)
        {
            InfoBarService.InfoBarManager.Warning("警告", "这个平台打不开文件选择器");
            return;
        }

        _pickingCover = true;
        try
        {
            var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择歌单封面",
                AllowMultiple = false,
                FileTypeFilter = [FilePickerFileTypes.ImageAll],
            });

            // 用户按了取消：当前封面不动。
            if (files.Count == 0 || files[0].TryGetLocalPath() is not { Length: > 0 } path)
                return;

            // 先确认这张图真能解出来，再改配置：读到坏图不该把原来的封面顶掉。
            // 这张只是探针，验证完就释放；真正显示的那张由 PlaylistRow 自己解。
            var probe = await RemoteImage.LoadLocalAsync(path, RemoteImage.PlaylistWidth);
            if (probe is null)
            {
                InfoBarService.InfoBarManager.Warning("警告", "这张图读不出来, 换一张试试");
                return;
            }

            probe.Dispose();
            AppMessage.Send(new ChangePlaylistCoverMessage(path));
        }
        catch (TaskCanceledException)
        {
            // 选择器被关掉，不是错误。
        }
        finally
        {
            _pickingCover = false;
        }
    }

    /// <summary>
    /// 「…」里的删除：先问一句再动手。
    ///
    /// 删除是账号上不可逆的动作，所以文案要写清「删的是歌单、不是歌」，
    /// 主按钮写「删除」而不是「确定」——确认框里得能一眼看出要发生什么。
    /// 「能不能删」的判断在歌单页那侧，这里只负责把结果翻译成一句人话。
    /// </summary>
    private async void OnDeleteClick(object? sender, RoutedEventArgs e)
    {
        var info = new PlaylistDeleteInfoRequestMessage();
        AppMessage.Send(info);

        if (!info.CanDelete)
        {
            if (info.Reason.Length > 0)
                InfoBarService.InfoBarManager.Warning("警告", info.Reason);
            return;
        }

        var message = info.SongCount > 0
            ? $"「{info.Name}」会从 QQ 音乐里删掉, 里面的 {info.SongCount} 首歌只是移出这个歌单, 不会从账号里消失。删掉的歌单找不回来。"
            : $"「{info.Name}」会从 QQ 音乐里删掉, 删掉之后找不回来。";

        var ok = await DialogService.ConfirmAsync(this, "删除歌单", message, "删除");
        if (ok)
            AppMessage.Send(new ConfirmDeletePlaylistMessage());
    }
}
