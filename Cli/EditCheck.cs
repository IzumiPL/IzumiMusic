using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using IzumiMusic.Models;
using IzumiMusic.Services;
using IzumiMusic.ViewModels;

namespace IzumiMusic.Cli;

/// <summary>
/// 「从列表移除本地歌」这条链路: 行消失 → 路径写进配置 → 重扫不再冒出来 → 恢复后回来。
///
/// 跑完把配置原样还原, 用户的真实数据不受影响。
/// 歌单封面放到 <see cref="CoverCheck"/>: 那条会真的改账号, 得单独跑。
/// </summary>
public static class EditCheck
{
    public static async Task<int> RunAsync(MainViewModel vm)
    {
        // 窗口的提示条宿主是 Loaded 之后才注册的, 自检却从 Opened 就开始跑.
        // 不等一下就调 SaySuccess 会撞上空的管理器, 这里先等它挂好。
        for (var i = 0; i < 100 && InfoBarService.InfoBarManager is null; i++)
            await Task.Delay(100);

        // 备份会被改动的配置, 结束时原样写回。
        var backupHidden = AppSettings.Current.HiddenLocalTracks.ToList();

        try
        {
            var localCode = await CheckLocalRemovalAsync(vm);
            if (localCode != 0)
                return localCode;

            Console.WriteLine("OK");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"检查异常：{ex}");
            return 9;
        }
        finally
        {
            // 还原：先恢复内存里的名单, 再落盘。
            AppSettings.Current.HiddenLocalTracks.Clear();
            AppSettings.Current.HiddenLocalTracks.AddRange(backupHidden);
            AppSettings.Current.Save();
        }
    }

    // ---------------------------------------------------------------- 本地列表移除

    private static async Task<int> CheckLocalRemovalAsync(MainViewModel vm)
    {
        if (vm.LocalFolders.Count == 0)
        {
            Console.WriteLine("没有本地目录, 跳过移除检查。");
            return 0;
        }

        await vm.ShowPageAsync(MusicPage.Local);
        for (var i = 0; i < 200 && vm.IsBusy; i++)
            await Task.Delay(150);

        if (vm.LocalPage.Tracks.Count == 0)
        {
            Console.WriteLine("本地列表是空的, 跳过移除检查。");
            return 0;
        }

        var target = vm.LocalPage.Tracks[0];
        var path = target.Track.LocalPath;
        Console.WriteLine($"本地移除：「{target.Title}」→ {path}");

        var before = vm.LocalPage.Tracks.Count;
        await vm.RemoveLocalTrackAsync(target);

        if (vm.LocalPage.Tracks.Contains(target))
        {
            Console.WriteLine("移除之后这一行还在列表里。");
            return 7;
        }

        if (!AppSettings.Current.HiddenLocalTracks.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine("移除的路径没写进配置。");
            return 8;
        }

        // 重扫一遍: 藏起来的歌不该再冒出来。
        await vm.LocalPage.ScanAsync();
        for (var i = 0; i < 200 && vm.IsBusy; i++)
            await Task.Delay(150);

        if (vm.LocalPage.Tracks.Any(track => string.Equals(track.Track.LocalPath, path, StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine("重新扫描之后被移除的歌又回来了。");
            return 10;
        }

        Console.WriteLine($"重扫后仍被过滤: {before} → {vm.LocalPage.Tracks.Count} 首");

        // 恢复现在挂在「设置 → 本地音乐」的目录行上，一行一个目录。走界面那条路：
        // 找到含这首歌的那一行，点它自己的「恢复 N 首」，别的目录的记录不该被带走。
        var otherRoot = Path.Combine(Path.GetTempPath(), "izumi-other-folder");
        var otherHidden = Path.Combine(otherRoot, "other.mp3");
        AppSettings.Current.HiddenLocalTracks.Add(otherHidden);

        await vm.ShowPageAsync(MusicPage.Settings);

        var settings = vm.SettingsPage;
        var row = settings.LocalFolderRows.FirstOrDefault(candidate =>
            path.StartsWith(
                Path.TrimEndingDirectorySeparator(candidate.Folder.Path) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase));

        if (row is null)
        {
            Console.WriteLine("设置页里没找到这首歌所属的目录行。");
            return 11;
        }

        Console.WriteLine($"目录行：「{row.Name}」· {row.RestoreText}");
        if (!row.HasHidden || row.HiddenCount < 1)
        {
            Console.WriteLine("这一行的「恢复」按钮没显示出来(计数是 0)。");
            return 12;
        }

        await settings.RestoreHiddenLocalAsync(row.Folder);

        if (AppSettings.Current.HiddenLocalTracks.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine("恢复之后这首歌还在隐藏名单里。");
            return 13;
        }

        // 关键：另一个目录的记录必须原样留着，恢复是「按目录」的。
        if (!AppSettings.Current.HiddenLocalTracks.Contains(otherHidden, StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine("别的目录的移除记录被一起清掉了，恢复范围不对。");
            return 14;
        }

        if (row.HasHidden)
        {
            Console.WriteLine($"恢复之后行上的数字没归零：{row.RestoreText}");
            return 15;
        }

        AppSettings.Current.HiddenLocalTracks.RemoveAll(p =>
            string.Equals(p, otherHidden, StringComparison.OrdinalIgnoreCase));
        AppSettings.Current.Save();

        // RestoreHiddenLocalAsync 内部已经重扫过一次，这里直接看列表就行。
        if (!vm.LocalPage.Tracks.Any(track => string.Equals(track.Track.LocalPath, path, StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine("恢复之后这首歌没回来。");
            return 16;
        }

        Console.WriteLine("恢复后已重新出现在列表里, 且只动了这一个目录");
        return 0;
    }
}
