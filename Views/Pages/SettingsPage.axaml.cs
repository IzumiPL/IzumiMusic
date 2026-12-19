using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
// 只为了认出目录行那个数据项的类型（Tag 上挂的是 LocalFolderRow），
// 不在这里取任何 ViewModel 实例。
using IzumiUI.Controls;
using Lunote.Messaging;
using Lunote.Services;
using Lunote.ViewModels.Pages;
using Lunote.Views.Dialogs;

namespace Lunote.Views.Pages;

/// <summary>
/// 设置页：音质、主题、本地音乐与账号。
///
/// 这里做三类「视图才有资格做」的事：
/// <list type="bullet">
/// <item>文件夹选择器属于 TopLevel 的能力（StorageProvider），ViewModel 拿不到；</item>
/// <item>确认弹窗要挂到窗口的 OverlayLayer 上，也得有控件实例；</item>
/// <item>胶囊 / 滑杆只用单向绑定，用户操作由 Click 与 ValueChanged 转成消息。</item>
/// </list>
/// 一律发消息，不再 <c>DataContext as SettingsPageViewModel</c>：页面上的业务归 ViewModel，
/// 视图只负责把「用户做了什么」翻译成一条消息。
/// </summary>
public partial class SettingsPage : UserControl
{
    /// <summary>目录选择器开着的时候再点一次会叠出两个系统对话框，用它挡住。</summary>
    private bool _pickingFolder;

    /// <summary>缓存目录选择器单独一个标记：它和「本地音乐目录」是两个入口，不能互相锁。</summary>
    private bool _pickingCacheFolder;

    public SettingsPage()
    {
        InitializeComponent();
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        Avalonia.Threading.Dispatcher.UIThread.Post(() => SmoothScrollViewer.Offset = new Vector(0, 0), Avalonia.Threading.DispatcherPriority.Background);
    }

    /// <summary>
    /// 选目录 → 起名字 → 加进列表。
    ///
    /// 名字这一步是必要的：侧栏显示的是名字，而硬盘上的目录名经常是
    /// 「新建文件夹」「Music2」这种，直接拿来当导航项没法看。
    /// </summary>
    private async void OnPickLocalFolder(object? sender, RoutedEventArgs e)
    {
        if (_pickingFolder)
            return;

        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider is not { CanPickFolder: true })
        {
            InfoBarService.InfoBarManager.Warning("警告", "这个平台不支持选择文件夹");
            return;
        }

        _pickingFolder = true;
        try
        {
            var picked = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择本地音乐目录",
                AllowMultiple = false,
            });

            // 用户点了取消：什么都不做，别把已经加好的目录弄丢。
            if (picked.Count == 0 || picked[0].TryGetLocalPath() is not { Length: > 0 } path)
                return;

            var name = await DialogService.PromptAsync(
                this,
                "目录名称",
                "侧栏「本地」下面显示的名字，之后可以删掉重加来改。",
                LocalLibrary.FolderName(path),
                "添加");

            if (name is null)
                return;

            AppMessage.Send(new AddLocalFolderRequestMessage(path, name));
        }
        catch (TaskCanceledException)
        {
            // 选择器被关掉，不是错误。
        }
        finally
        {
            _pickingFolder = false;
        }
    }

    private async void OnDeleteLocalFolder(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { Tag: LocalFolderRow row })
            return;

        var ok = await DialogService.ConfirmAsync(
            this,
            "移除本地目录",
            $"「{row.Name}」会从侧栏「本地」里移除，磁盘上的文件不会被删。",
            "移除");

        if (ok)
            AppMessage.Send(new RemoveLocalFolderRequestMessage(row.Folder));
    }

    private void OnRescanLocalFolder(object? sender, RoutedEventArgs e)
        => AppMessage.Send(new RescanLocalFoldersRequestMessage());

    /// <summary>
    /// 目录行上的「恢复 N 首」：只放回这个目录里被移除的歌，别的目录不动。
    /// 恢复范围由行的路径决定，不在视图这层做筛选。
    /// </summary>
    private async void OnRestoreFolderHiddenLocal(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { Tag: LocalFolderRow row })
            return;

        var dialog = new ActionDialog
        {
            Title = "你确定要恢复该目录移除的音乐吗?", PrimaryButtonText = "确认", CancelButtonText = "取消",
            DefaultButton = ActionDialogButton.Primary
        };

        if (await dialog.ShowAsync(TopLevel.GetTopLevel(this)) == ActionDialogResult.Primary)
            AppMessage.Send(new RestoreHiddenLocalRequestMessage(row.Folder));
    }

    private void OnCheckedUpdate(object? sender, RoutedEventArgs e)
    {
        InfoBarService.InfoBarManager.Information("提示", "暂未实现更新功能 [( •̀ ω •́ )y]");
    }

    // ---------------------------------------------------------------- 缓存

    /// <summary>
    /// 「缓存上限」下拉换了一档。绑定是单向的，所以变化只能从事件读；
    /// 还没选中（-1）那一次是布局过程中的空状态，忽略。
    /// </summary>
    private void OnCacheLimitChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { SelectedIndex: >= 0 } combo)
            AppMessage.Send(new CacheLimitChangeMessage(combo.SelectedIndex));
    }

    private async void OnPickCacheDirectory(object? sender, RoutedEventArgs e)
    {
        if (_pickingCacheFolder)
            return;

        var provider = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (provider is not { CanPickFolder: true })
        {
            InfoBarService.InfoBarManager.Warning("警告", "这个平台不支持选择文件夹");
            return;
        }

        _pickingCacheFolder = true;
        try
        {
            var picked = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择缓存目录",
                AllowMultiple = false,
            });

            if (picked.Count == 0 || picked[0].TryGetLocalPath() is not { Length: > 0 } path)
                return;

            AppMessage.Send(new CacheDirectoryChangeMessage(path));
        }
        catch (TaskCanceledException)
        {
            // 选择器被关掉，不是错误。
        }
        finally
        {
            _pickingCacheFolder = false;
        }
    }

    private void OnResetCacheDirectory(object? sender, RoutedEventArgs e)
        => AppMessage.Send(new CacheDirectoryChangeMessage(null));

    private async void OnClearCache(object? sender, RoutedEventArgs e)
    {
        var dialog = new ActionDialog
        {
            Title = "清掉所有缓存？封面和听过的歌要重新下载，账号和歌单不受影响。",
            PrimaryButtonText = "清除",
            CancelButtonText = "取消",
            CloseButtonIsVisible = false,
            DefaultButton = ActionDialogButton.Primary,
        };

        if (await dialog.ShowAsync(TopLevel.GetTopLevel(this)) == ActionDialogResult.Primary)
            AppMessage.Send(new ClearCacheRequestMessage());
    }

    private async void OnShowConfirmLogoutDialog(object? sender, RoutedEventArgs e)
    {
        var dialog = new ActionDialog
        {
            Title = "你确认要退出登录吗?", PrimaryButtonText = "确定", CancelButtonText = "取消",
            DefaultButton = ActionDialogButton.Primary
        };

        if (await dialog.ShowAsync(TopLevel.GetTopLevel(this)) == ActionDialogResult.Primary)
            AppMessage.Send(new LogoutRequestMessage());
    }
}
