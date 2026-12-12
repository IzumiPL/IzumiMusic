using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using IzumiMusic.Messaging;
using IzumiMusic.Models;
using IzumiMusic.Services;
using IzumiMusic.Services.Runtime;

namespace IzumiMusic.ViewModels.Pages;

/// <summary>
/// 本地音乐页。
///
/// 目录列表在共享状态 <see cref="LocalCatalog"/> 里，这一页只负责
/// 「按当前选中的目录扫一遍、把结果装进列表」。侧栏点「本地音乐」是全部目录合在一起，
/// 点某个目录只看那一个——两者的区别只有 <c>ActiveFolderId</c> 一个字段。
///
/// 扫描走 <see cref="LocalLibrary"/>，在后台线程做，期间页面显示加载遮罩，
/// 和在线页面完全一致——用户不需要知道哪些是本地、哪些是网络的。
/// </summary>
public sealed class LocalPageViewModel : PageViewModel
{
    public LocalPageViewModel()
    {
        // 设置页改完目录之后要重扫，但它拿不到这一页的对象，只能发消息。
        AppMessage.Handle<LocalRescanRequestMessage>(this, message =>
        {
            Reset();
            message.Completion = ScanAsync();
        });

        // 侧栏换目录：先改筛选并作废缓存的列表，紧接着那次导航才会真的重扫。
        // 只作废不在这里扫——导航本来就会走 LoadAsync，重扫一次就够了。
        AppMessage.Handle<LocalFolderSelectedMessage>(this, message =>
        {
            if (string.Equals(ActiveFolderId, message.FolderId, StringComparison.Ordinal))
            {
                // 点的是当前这一行：当成「重新刷一遍」。
                Invalidate();
                return;
            }

            SelectFolder(message.FolderId);
        });
    }

    public override MusicPage Kind => MusicPage.Local;

    public override string Title => "本地音乐";

    public override string Subtitle
    {
        get
        {
            if (!HasFolder)
                return "还没有添加目录";

            return Tracks.Count > 0
                ? $"{ActiveFolderName} · 共 {Tracks.Count} 首"
                : ActiveFolderName;
        }
    }

    /// <summary>本地音乐不需要登录，也不该显示登录引导。</summary>
    public override bool NeedsLogin => false;

    /// <summary>右键菜单里多一条「从列表中移除」。</summary>
    public override bool CanRemoveFromLocal => true;

    /// <summary>当前筛的目录；null 表示「全部本地音乐」。</summary>
    public string? ActiveFolderId => LocalCatalog.Current.ActiveFolderId;

    public string ActiveFolderName => ActiveFolderId is { } id
        ? LocalCatalog.Current.Find(id)?.Name ?? "本地音乐"
        : "全部本地音乐";

    public bool HasFolder => TargetFolders.Count > 0;

    /// <summary>这次要扫的目录。全部模式下是所有目录，单目录模式下就那一条。</summary>
    private IReadOnlyList<LocalFolder> TargetFolders => ActiveFolderId is { } id
        ? LocalCatalog.Current.Items.Where(folder => folder.Id == id).ToList()
        : [.. LocalCatalog.Current.Items];

    /// <summary>
    /// 切到某个目录。只改「看哪个」，不在这里发扫描——调用方（侧栏点击 / 设置页）
    /// 统一走导航，由页面自己的 LoadAsync 决定要不要扫。
    /// </summary>
    public void SelectFolder(string? id)
    {
        if (string.Equals(ActiveFolderId, id, StringComparison.Ordinal))
            return;

        LocalCatalog.Current.SetActive(id);
        Invalidate();

        OnFolderChanged();
    }

    /// <summary>目录集合或筛选变了之后的公共通知。</summary>
    private void OnFolderChanged()
    {
        OnPropertyChanged(nameof(ActiveFolderId));
        OnPropertyChanged(nameof(ActiveFolderName));
        OnPropertyChanged(nameof(HasFolder));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(IsEmptyVisible));
    }

    public override async Task LoadAsync(bool force = false)
    {
        if (Loaded && !force)
            return;

        await ScanAsync();
    }

    /// <summary>重新扫一遍。设置页改完目录之后也走这里。</summary>
    public async Task ScanAsync()
    {
        OnFolderChanged();

        var folders = TargetFolders;
        if (folders.Count == 0)
        {
            ClearTracks();
            EmptyText = "还没有本地音乐目录：到「设置 → 本地音乐」里添加一个";
            Status = "未添加本地音乐目录";
            MarkLoaded();
            return;
        }

        var name = ActiveFolderName;

        // 目录被删 / 移动硬盘没插：直接说清楚，不要转圈转十几秒再报「0 首」。
        var missing = folders.Where(folder => !Directory.Exists(folder.Path)).ToList();
        if (missing.Count == folders.Count)
        {
            ClearTracks();
            EmptyText = $"「{name}」现在打不开，可能目录被删了，或者磁盘没接上";
            Status = "目录不存在";
            MarkLoaded();
            return;
        }

        EmptyText = $"「{name}」暂时读不出内容";

        var progress = new Progress<string>(text => Status = text);
        await LoadTracksAsync($"正在扫描「{name}」…", async ct =>
        {
            var all = new List<Track>();

            foreach (var folder in folders)
            {
                ct.ThrowIfCancellationRequested();

                // 一个目录读不出来不该拖垮整份列表：跳过，剩下的照扫。
                if (!Directory.Exists(folder.Path))
                    continue;

                var tracks = await LocalLibrary.ScanAsync(folder.Path, progress, ct);
                all.AddRange(tracks);
            }

            // 两条目录可能是父子关系（父目录本来就包含子目录），同一首会被扫到两次。
            // Track.Key 在本地文件上就是完整路径，按它去重最准。
            // 用户右键移除过的文件也要跳过，否则「移除了又回来」会像功能没生效。
            var hidden = new HashSet<string>(AppSettings.Current.HiddenLocalTracks, StringComparer.OrdinalIgnoreCase);

            return all
                .GroupBy(track => track.Key, StringComparer.Ordinal)
                .Select(group => group.First())
                .Where(track => !hidden.Contains(track.LocalPath))
                .OrderBy(track => track.ArtistName, StringComparer.CurrentCulture)
                .ThenBy(track => track.Name, StringComparer.CurrentCulture)
                .ToList();
        });

        MarkLoaded();
        OnPropertyChanged(nameof(Subtitle));
    }

    /// <summary>目录增删之后把这一页作废，下次进来重新扫。</summary>
    public void Reset()
    {
        Invalidate();
        ClearTracks();
        OnFolderChanged();
    }

    protected override void OnTracksFilled()
    {
        // 「都被移除了」要按当前这一页的目录算：别的目录藏了多少首和这里无关，
        // 设置页也是一行目录一个恢复按钮，恢复的是哪一份得能对上。
        var hiddenHere = TargetFolders.Sum(folder => AppSettings.Current.CountHiddenLocalTracksIn(folder.Path));

        if (Tracks.Count == 0 && hiddenHere > 0)
        {
            EmptyText = "这个目录里的歌都被你从列表移除了, 到「设置 → 本地音乐」这一行右边点「恢复」";
            Status = "已移除全部曲目";
        }
        else
        {
            Status = Tracks.Count == 0
                ? "目录里没有能读出来的音频文件"
                : $"已加载 {Tracks.Count} 首本地音乐";
        }

        OnPropertyChanged(nameof(Subtitle));
    }
}
