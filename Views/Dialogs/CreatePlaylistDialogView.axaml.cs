using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using IzumiMusic.Services;
using IzumiMusic.ViewModels;

namespace IzumiMusic.Views.Dialogs;

/// <summary>
/// 新建歌单表单。文字输入和创建逻辑在 MainViewModel 上, 这里多管一件事:
/// 选封面要 <see cref="TopLevel.StorageProvider"/>, ViewModel 拿不到。
/// </summary>
public partial class CreatePlaylistDialogView : UserControl
{
    /// <summary>系统文件对话框开着的时候再点一次会叠出第二个, 用它挡住。</summary>
    private bool _picking;

    public CreatePlaylistDialogView()
    {
        InitializeComponent();
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private async void OnPickCoverClick(object? sender, RoutedEventArgs e)
    {
        if (_picking || Vm is not { } vm)
            return;

        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider is null)
        {
            InfoBarService.InfoBarManager.Warning("警告", "这个平台打不开文件选择器");
            return;
        }

        _picking = true;
        try
        {
            var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择歌单封面",
                AllowMultiple = false,
                FileTypeFilter = [FilePickerFileTypes.ImageAll],
            });

            // 用户点了取消: 保留原来那张, 什么都别清。
            if (files.Count == 0 || files[0].TryGetLocalPath() is not { Length: > 0 } path)
                return;

            var bitmap = await RemoteImage.LoadLocalAsync(path, RemoteImage.PlaylistWidth);
            if (bitmap is null)
            {
                InfoBarService.InfoBarManager.Warning("警告", "这张图读不出来, 换一张试试");
                return;
            }

            vm.SetNewPlaylistCover(bitmap, path);
        }
        catch (TaskCanceledException)
        {
            // 选择器被关掉, 不是错误。
        }
        finally
        {
            _picking = false;
        }
    }

    private void OnClearCoverClick(object? sender, RoutedEventArgs e) => Vm?.ClearNewPlaylistCover();
}
