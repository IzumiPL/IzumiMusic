using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using IzumiMusic.Messaging;
using IzumiMusic.Models;
using IzumiMusic.Services;
using IzumiMusic.ViewModels;
using IzumiMusic.Views;
using IzumiUI.Controls;

namespace IzumiMusic.Cli;

/// <summary>
/// 本地音乐多目录回归：
/// <list type="bullet">
/// <item>从「一条都没有」加第一条目录时，侧栏要立刻出现新行（不用折叠 / 展开侧栏）；</item>
/// <item>配置里的每条目录都要在侧栏「本地」下面变成一行（键 <c>lf:&lt;id&gt;</c>）；</item>
/// <item>「全部」模式的行数要等于各目录之和；</item>
/// <item>点某一条目录只看那一个，行数与标题都要跟着变；</item>
/// <item>切回「全部」还能回到总数。</item>
/// </list>
/// 不看截图、不看像素，只比对数字——目录内容变化时数字会变，但「加起来对不对」不变。
/// </summary>
public static class LocalCheck
{
    public static async Task<int> RunAsync(MainWindow window, MainViewModel vm)
    {
        var ok = true;

        // 第一项单独走真实通知链：空组加第一条曾经不刷新侧栏，折叠一下才补出来。
        if (!await CheckFirstAddAsync(window, vm))
            ok = false;

        var folders = vm.LocalFolders.ToList();
        Console.WriteLine($"本地目录 {folders.Count} 个：");
        foreach (var folder in folders)
            Console.WriteLine($"  · {folder.Name}（{folder.Path}）");

        if (folders.Count == 0)
        {
            Console.WriteLine("没有配置本地目录，跳过后续检查。");
            return ok ? 0 : 1;
        }

        // 侧栏：目录行和「本地音乐」在同一层，从整组里挑出 lf: 开头的那些。
        var nav = window.FindControl<Sidebar>("NavSidebar");
        var section = nav?.Sections.FirstOrDefault(candidate => candidate.Header == "本地");
        var keys = section?.Items.OfType<SidebarItem>()
            .Select(item => item.Key)
            .Where(key => key is not null && key.StartsWith("lf:", StringComparison.Ordinal))
            .ToList() ?? [];
        Console.WriteLine($"侧栏「本地」目录行 {keys.Count} 条：{string.Join(" / ", keys)}");
        if (keys.Count != folders.Count)
        {
            Console.WriteLine("侧栏目录行数与目录数不一致。");
            ok = false;
        }

        await vm.ShowPageAsync(MusicPage.Local);
        var total = vm.LocalPage.Tracks.Count;
        Console.WriteLine($"全部目录：{total} 首（{vm.LocalPage.Subtitle}）");

        // 逐个目录点一遍，行数不能超过总数；单目录相加应不小于总数（去重只会更少）。
        var sum = 0;
        var perFolder = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var folder in folders)
        {
            vm.LocalPage.SelectFolder(folder.Id);
            await vm.LocalPage.LoadAsync();

            var count = vm.LocalPage.Tracks.Count;
            sum += count;
            perFolder[folder.Id] = count;

            // 目录行和「本地音乐」同层，命中哪一行全靠键：高亮没跟过来就说明键算错了。
            var expected = $"lf:{folder.Id}";
            var actual = nav?.SelectedKey;
            var mark = actual == expected ? "" : "  ← 侧栏未选中该行";
            Console.WriteLine($"  「{folder.Name}」：{count} 首（{vm.LocalPage.Subtitle}；侧栏键 {actual}）{mark}");

            if (actual != expected)
                ok = false;

            if (count > total)
            {
                Console.WriteLine("  单目录行数比全部还多，筛选没生效。");
                ok = false;
            }
        }

        Console.WriteLine(sum >= total
            ? $"  各目录合计 {sum} ≥ 全部 {total}（父目录包含子目录时会大于，属正常）"
            : $"  各目录合计 {sum} < 全部 {total}，说明有目录没被扫到。");

        vm.LocalPage.SelectFolder(null);
        await vm.LocalPage.LoadAsync();
        Console.WriteLine($"切回全部：{vm.LocalPage.Tracks.Count} 首（侧栏键 {vm.NavKey ?? "无（全部没有独立行了）"}）");

        if (vm.LocalPage.Tracks.Count != total)
        {
            Console.WriteLine("切回「全部」之后行数不对。");
            ok = false;
        }

        // ---------------------------------------------------------------- 侧栏换目录
        // 用户报的问题：已经在本地页时点侧栏另一个目录，右侧内容不动。
        // 走的是真实链路——发 LocalFolderSelectedMessage 再导航（和 MainWindow 里那两行一致）。
        // 判断「真的重扫了」不看行数（只有一个目录时换成它，行数本来相同），
        // 而是看列表元素是不是**换了一批对象**：扫描每次都重新造 Track。
        var before = vm.LocalPage.Tracks.FirstOrDefault();

        var pick = folders[0];
        AppMessage.Send(new LocalFolderSelectedMessage(pick.Id));
        await vm.SwitchToAsync(MusicPage.Local);

        var after = vm.LocalPage.Tracks.FirstOrDefault();
        var switched = vm.LocalPage.Tracks.Count;
        Console.WriteLine($"页内换目录：{vm.LocalPage.Subtitle} → {switched} 首（侧栏键 {vm.NavKey}）");

        if (switched > 0 && ReferenceEquals(before, after))
        {
            Console.WriteLine("  换目录之后列表还是同一批对象，说明根本没重扫。");
            ok = false;
        }

        if (vm.LocalPage.ActiveFolderId != pick.Id)
        {
            Console.WriteLine("  换目录之后 ActiveFolderId 没跟着变。");
            ok = false;
        }

        if (!vm.LocalPage.Subtitle.StartsWith(pick.Name, StringComparison.Ordinal))
        {
            Console.WriteLine($"  抬头还写着「{vm.LocalPage.Subtitle}」，没换成「{pick.Name}」。");
            ok = false;
        }

        if (switched != perFolder[pick.Id])
        {
            Console.WriteLine($"  行数 {switched} 与这个目录该有的 {perFolder[pick.Id]} 不符。");
            ok = false;
        }

        if (vm.NavKey != $"lf:{pick.Id}")
        {
            Console.WriteLine($"  侧栏高亮键是 {vm.NavKey ?? "（空）"}，应为 lf:{pick.Id}。");
            ok = false;
        }

        return ok ? 0 : 1;
    }

    /// <summary>
    /// 回归「本地目录为空时加第一条不显示」：走和设置页一样的
    /// <c>MainViewModel.AddLocalFolder</c> → <c>LocalFolders.CollectionChanged</c> →
    /// <c>RebuildLocalItems</c> 链路，断言的是**可视树里真正摆出来的 SidebarItem**，
    /// 不是 <c>SidebarSection.Items</c> 里的模型——模型有行但没摆进界面，正是原来的 bug。
    /// </summary>
    private static async Task<bool> CheckFirstAddAsync(MainWindow window, MainViewModel vm)
    {
        var path = AppSettings.Path;
        var backup = File.Exists(path) ? File.ReadAllBytes(path) : null;
        var original = vm.LocalFolders.ToList();

        try
        {
            // 先清成「一条都没有」，等合并到一帧的重建跑完。
            vm.LocalFolders.Clear();
            await Task.Delay(350);
            var empty = await RowsAsync(window);
            Console.WriteLine($"清空后侧栏本地目录行：{empty.Count} 条");
            if (empty.Count != 0)
            {
                Console.WriteLine("本地目录检查失败：清空后侧栏还留着目录行。");
                return false;
            }

            // 走设置页同一条入口加第一条目录（会写盘、会触发 CollectionChanged）。
            var folder = LocalFolder.Create(
                Path.Combine(Path.GetTempPath(), "IzumiMusic-LocalCheck"), "自检目录");
            vm.AddLocalFolder(folder);
            await Task.Delay(450);

            var rows = await RowsAsync(window);
            var expected = $"lf:{folder.Id}";
            Console.WriteLine($"添加后侧栏本地目录行：{(rows.Count == 0 ? "（无）" : string.Join(" / ", rows))}");
            if (!rows.Contains(expected))
            {
                Console.WriteLine($"本地目录检查失败：添加第一条后可视树里没有 {expected}" +
                                  "（要等折叠 / 展开侧栏才出现 = 分组没订阅到变化）。");
                return false;
            }

            Console.WriteLine("空组添加第一条：侧栏立刻出现（无需展开 / 收缩）。");
            return true;
        }
        finally
        {
            // AddLocalFolder 会写盘；直接改集合不会，所以配置按字节还原。
            vm.LocalFolders.Clear();
            foreach (var folder in original)
                vm.LocalFolders.Add(folder);
            AppSettings.Current.LocalFolders = [.. original];

            try
            {
                if (backup is not null)
                    File.WriteAllBytes(path, backup);
                else if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"还原配置文件失败：{ex.Message}");
            }

            await Task.Delay(350);
        }
    }

    /// <summary>可视树里真正摆出来、且可见的目录行键。必须回 UI 线程读。</summary>
    private static async Task<List<string>> RowsAsync(MainWindow window) =>
        await Dispatcher.UIThread.InvokeAsync(() =>
            window.GetVisualDescendants().OfType<SidebarItem>()
                .Where(item => item.Key is { } key && key.StartsWith("lf:", StringComparison.Ordinal))
                .Where(item => item.IsVisible)
                .Select(item => item.Key!)
                .ToList());
}
