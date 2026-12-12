using System.Collections.ObjectModel;
using System.Linq;
using IzumiMusic.Messaging;
using IzumiMusic.Models;
using IzumiMusic.Services;
using IzumiMusic.Services.Runtime;

namespace IzumiMusic.ViewModels;

/// <summary>
/// 本地音乐目录：侧栏「本地」下的子项、设置页的目录列表都读这一份。
///
/// 数据本身在 <see cref="LocalCatalog"/> 里——它是共享状态，不是 ViewModel，
/// 设置页增删、侧栏建行、本地页扫哪个目录、命令行自检按 Id 找目录，四处读的都是它。
/// 外壳这里只保留转发入口，给绑定和自检用。
/// </summary>
public partial class MainViewModel
{
    public ObservableCollection<LocalFolder> LocalFolders => LocalCatalog.Current.Items;

    public bool HasLocalFolders => LocalCatalog.Current.HasFolders;

    public LocalFolder? FindLocalFolder(string id) => LocalCatalog.Current.Find(id);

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
        LocalCatalog.Current.Add(folder);
        OnPropertyChanged(nameof(HasLocalFolders));

        // 下次进本地页重新扫；已经在本地页的话由本地页自己响应重扫消息。
        AppMessage.Send(new LocalRescanRequestMessage());
    }

    public void RemoveLocalFolder(LocalFolder folder)
    {
        if (!LocalCatalog.Current.Remove(folder))
            return;

        OnPropertyChanged(nameof(HasLocalFolders));
        AppMessage.Send(new LocalRescanRequestMessage());
    }

    public bool HasLocalFolder(string path) => LocalCatalog.Current.Has(path);
}
