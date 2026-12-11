using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using IzumiMusic.Services;
using IzumiMusic.ViewModels.Pages;
using IzumiMusic.Views.Dialogs;
using IzumiUI.Controls;

namespace IzumiMusic.Views.Pages;

/// <summary>我的歌单页：大封面抬头 + 曲目表。</summary>
public partial class PlaylistsPage : UserControl
{
    /// <summary>文件对话框开着时再点一次会叠出第二个，用它挡住。</summary>
    private bool _pickingCover;

    public PlaylistsPage()
    {
        InitializeComponent();
    }

    private PlaylistsPageViewModel? Vm => DataContext as PlaylistsPageViewModel;

    /// <summary>「…」里的刷新：整页重拉一遍，包括歌单列表。</summary>
    private async void OnRefreshClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm)
            await vm.LoadAsync(force: true);
    }

    /// <summary>「…」里的改名：对话框挂在窗口上，所以交给外壳去开。</summary>
    private void OnRenameClick(object? sender, RoutedEventArgs e)
    {
        Vm?.Shell.OpenRenameCommand.Execute(null);
    }

    /// <summary>
    /// 「…」里的换封面：选图 → 解码 → 交给 ViewModel 上传并写进歌单。
    /// QQ 音乐那边会跟着换，换台机器登录也能看到。
    /// </summary>
    private async void OnChangeCoverClick(object? sender, RoutedEventArgs e)
    {
        if (_pickingCover || Vm is not { } vm)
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
            await vm.ApplySelectedCoverAsync(path);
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
    /// ViewModel 那边还会再挡一次内置歌单，这里只负责问。
    /// </summary>
    private async void OnDeleteClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || vm.SelectedPlaylist is not { } row)
            return;

        // 内置歌单 / 别人的歌单在 ViewModel 里也会被挡，但先在这里说清楚，
        // 免得用户点了「删除」才看到一句「删不掉」。
        if (row.IsFavorite)
        {
            InfoBarService.InfoBarManager.Warning("警告", "「我喜欢」是内置歌单, 删不掉");
            return;
        }

        var message = row.SongCount > 0
            ? $"「{row.Name}」会从 QQ 音乐里删掉, 里面的 {row.SongCount} 首歌只是移出这个歌单, 不会从账号里消失。删掉的歌单找不回来。"
            : $"「{row.Name}」会从 QQ 音乐里删掉, 删掉之后找不回来。";

        var ok = await DialogService.ConfirmAsync(this, "删除歌单", message, "删除");
        if (ok)
            await vm.DeleteSelectedAsync();
    }
}
