using System.Collections.ObjectModel;
using System.Linq;
using IzumiMusic.Models;
using IzumiMusic.Services;

namespace IzumiMusic.ViewModels;

/// <summary>
/// 本地音乐目录：侧栏「本地」下的子项、设置页的目录列表都读这一份。
///
/// 放在外壳而不是页面里，是因为它有四个消费者：设置页增删、侧栏建行、
/// 本地页扫哪个目录、托盘 / 命令行自检按 Id 找目录。
/// 一份数据、多个视图，改动只走这里，配置落盘也只在这里做一次。
/// </summary>
public partial class MainViewModel
{
    public ObservableCollection<LocalFolder> LocalFolders { get; } = [];

    public bool HasLocalFolders => LocalFolders.Count > 0;

    /// <summary>启动时从配置读一次。之后增删都先改这个集合，再写盘。</summary>
    private void LoadLocalFolders()
    {
        LocalFolders.Clear();
        foreach (var folder in AppSettings.Current.LocalFolders)
            LocalFolders.Add(folder);
    }

    public LocalFolder? FindLocalFolder(string id) =>
        LocalFolders.FirstOrDefault(folder => folder.Id == id);

    /// <summary>
    /// 本地页换了筛选目录之后，侧栏的高亮键也跟着变（<c>lf:&lt;id&gt;</c> / <c>local</c>）。
    /// NavKey 是由页面状态算出来的，没有自己的通知源，所以这里替它喊一声。
    /// </summary>
    internal void RefreshNavKey() => OnPropertyChanged(nameof(NavKey));

    /// <summary>
    /// 添一条目录。同一个路径重复添加没有意义（列表里会出现两份一样的歌），
    /// 所以调用方先问 <see cref="HasLocalFolder"/>。
    /// </summary>
    public void AddLocalFolder(LocalFolder folder)
    {
        LocalFolders.Add(folder);
        PersistLocalFolders();
        OnPropertyChanged(nameof(HasLocalFolders));

        // 下次进本地页重新扫；已经在本地页的话由调用方负责再拉一次。
        LocalPage.Reset();
    }

    public void RemoveLocalFolder(LocalFolder folder)
    {
        if (!LocalFolders.Remove(folder))
            return;

        PersistLocalFolders();
        OnPropertyChanged(nameof(HasLocalFolders));

        // 删掉的正好是本地页当前筛的那一条，就退回「全部」，
        // 否则页面会一直停在一个已经不存在的 Id 上，标题显示成空的。
        if (LocalPage.ActiveFolderId == folder.Id)
            LocalPage.SelectFolder(null);

        LocalPage.Reset();
    }

    public bool HasLocalFolder(string path) =>
        LocalFolders.Any(folder => string.Equals(folder.Path, path, System.StringComparison.OrdinalIgnoreCase));

    private void PersistLocalFolders()
    {
        AppSettings.Current.LocalFolders = [.. LocalFolders];
        AppSettings.Current.Save();
    }
}
