using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Lunote.Models;
using Lunote.ViewModels;
using Lunote.Views;
using Lunote.Views.Controls;

namespace Lunote.Cli;

/// <summary>
/// 把曲目行的右键菜单搭出来, 逐项打印, 并且真的打开一次量尺寸。
///
/// 菜单是 Flyout, 渲染在独立的 Popup 窗口里, 普通截图拍不到, 所以这里直接渲染
/// PopupRoot 本身, 顺手存一张图便于肉眼确认。
///
/// 两条回归:
/// 1) 宽度: 长专辑名曾经把菜单撑成一条横贯屏幕的宽条, 现在表头限宽, 菜单也不该超过 320px;
/// 2) 箭头: 有子菜单的那一项必须露出 chevron. 曾经因为共享列尺寸拿不到, 箭头被裁成两个像素点。
/// 只搭不点, 不改账号里的任何数据。
/// </summary>
public static class RowMenuCheck
{
    /// <summary>菜单允许的最大实际宽度。超过这个数就说明表头限宽失效了。</summary>
    private const double MaxMenuWidth = 320;

    /// <summary>子菜单的最小宽度, 和 MenuItem 模板里的 MinWidth 对齐。</summary>
    private const double MinSubMenuWidth = 180;

    public static async Task<int> RunAsync(Window window, MainViewModel vm)
    {
        var list = await FindListOnSomePageAsync(window, vm);
        if (list is null)
        {
            Console.WriteLine("找不到可见的曲目表，没法验证右键菜单。");
            return 1;
        }

        // 挑专辑名最长的那一行：宽度问题就是被它撑出来的。
        var row = vm.Tracks.OrderByDescending(track => track.Album.Length).First();
        Console.WriteLine($"当前页 {vm.Page}，行样本「{row.Title}」— 专辑「{row.Album}」");
        Console.WriteLine("菜单：");

        var menu = list.BuildRowMenu(row);
        Dump(menu.Items, "  ");
        Console.WriteLine($"  MinWidth={menu.MinWidth} MaxWidth={menu.MaxWidth}");

        // 歌单只许待在「添加到」的二级菜单里。平铺到一级是最早的样子：
        // 账号里几十张歌单时菜单会被顶到屏幕外面，一级也全是歌单名，看不出在加什么。
        var addTo = menu.Items.OfType<MenuItem>().FirstOrDefault(item => HeaderText(item) == "添加到");
        if (addTo is null)
        {
            Console.WriteLine("一级菜单里没有「添加到」入口。");
            menu.Close();
            return 7;
        }

        if (addTo.Items.Count == 0)
        {
            Console.WriteLine("「添加到」下面一个歌单项都没有（未登录时也应该有一条提示项）。");
            menu.Close();
            return 8;
        }

        Console.WriteLine($"  「添加到」二级菜单 {addTo.Items.Count} 项");

        if (menu.Items.OfType<MenuItem>().Any(item => HeaderText(item).StartsWith("添加到歌单", StringComparison.Ordinal)))
        {
            Console.WriteLine("歌单又平铺到一级菜单里了，应该收进「添加到」。");
            menu.Close();
            return 9;
        }

        // 真开一次量尺寸。打开的是列表本身而不是某一行，只为量尺寸，不点任何一项。
        menu.Open(list);
        await Task.Delay(400);

        var width = menu.Bounds.Width;
        Console.WriteLine($"  实测宽度 {width:F0}px");
        if (width > MaxMenuWidth)
        {
            Console.WriteLine($"菜单宽度超过 {MaxMenuWidth}px，表头限宽失效了。");
            menu.Close();
            return 2;
        }

        // 每一行都该一样宽: 短项被拉齐, 长项不溢出。
        var rows = menu.GetVisualDescendants().OfType<MenuItem>().ToList();
        var widths = rows.Select(item => Math.Round(item.Bounds.Width, 1)).Distinct().ToList();
        foreach (var item in rows)
        {
            var chevron = Chevron(item);
            Console.WriteLine(
                $"    [{HeaderText(item)}] 宽 {item.Bounds.Width:F0} 子项 {item.Items.Count} " +
                $"箭头 {(chevron is null ? "缺失" : chevron.IsVisible ? "有" : "收起")}");
        }

        if (widths.Count > 1)
        {
            Console.WriteLine($"各行的宽度不一样：{string.Join(" / ", widths)}");
            menu.Close();
            return 3;
        }

        // 有子菜单的那一行必须露出箭头, 而且要在菜单里面(不能被右侧裁掉)。
        var parent = rows.FirstOrDefault(item => item.Items.Count > 0);
        if (parent is not null)
        {
            var chevron = Chevron(parent);
            if (chevron is null || !chevron.IsVisible)
            {
                Console.WriteLine("有子菜单的那一项没有箭头。");
                menu.Close();
                return 4;
            }

            var at = chevron.TranslatePoint(new Point(0, 0), (Visual)TopLevel.GetTopLevel(menu)!);
            if (at is { } p && p.X + chevron.Bounds.Width > width)
            {
                Console.WriteLine($"箭头被菜单右边裁掉了：x={p.X:F0} 宽 {chevron.Bounds.Width:F0} 菜单 {width:F0}");
                menu.Close();
                return 5;
            }
            Console.WriteLine($"  箭头位置 x={at?.X:F0}，在菜单 {width:F0}px 之内");
        }

        // 子菜单: 短名字也不该窄成一条。
        if (parent is not null)
        {
            parent.IsSubMenuOpen = true;
            await Task.Delay(500);
            foreach (var popup in menu.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.Popup>())
            {
                if (!popup.IsOpen || popup.Child is null)
                    continue;
                if (TopLevel.GetTopLevel(popup.Child) is not Visual subRoot || subRoot.Bounds.Width <= 1)
                    continue;

                Console.WriteLine($"  子菜单 {subRoot.Bounds.Width:F0}x{subRoot.Bounds.Height:F0}px");
                if (subRoot.Bounds.Width < MinSubMenuWidth)
                {
                    Console.WriteLine($"子菜单窄于 {MinSubMenuWidth}px。");
                    parent.IsSubMenuOpen = false;
                    menu.Close();
                    return 6;
                }

                Save(subRoot, "izumi-rowmenu-sub.png");
            }
            parent.IsSubMenuOpen = false;
        }

        // 拍一张主菜单图, 方便肉眼核对。
        if (TopLevel.GetTopLevel(menu) is Visual root && root.Bounds.Width > 1)
            Save(root, "izumi-rowmenu.png");

        menu.Close();
        Console.WriteLine("右键菜单检查通过。");

        // 播放岛是独立窗口, 曲目表那套菜单(挂在主窗口的可视树里)借用不了,
        // 它自己搭一份: 添加到我喜欢 / 添加到(二级歌单) / 从播放列表移除.
        // 这里只验结构, 不点任何一项 - 点下去会动账号里的真实数据.
        var island = new PlayIslandWindow() { DataContext = vm };
        var sample = vm.QueueItems.FirstOrDefault() ?? vm.Tracks[0];
        var islandMenu = island.BuildQueueRowMenu(vm, sample);
        Console.WriteLine($"\n播放岛队列行菜单（「{sample.Title}」）：");
        Dump(islandMenu.Items, "  ");

        var islandTop = islandMenu.Items.OfType<MenuItem>().ToList();

        if (!islandTop.Any(item => HeaderText(item) is "添加到我喜欢" or "从「我喜欢」移除"))
        {
            Console.WriteLine("播放岛右键里没有「添加到我喜欢」。");
            return 12;
        }

        var islandAddTo = islandTop.FirstOrDefault(item => HeaderText(item) == "添加到");
        if (islandAddTo is null || islandAddTo.Items.Count == 0)
        {
            Console.WriteLine("播放岛右键里没有可用的「添加到」二级菜单。");
            return 13;
        }

        Console.WriteLine($"  「添加到」二级菜单 {islandAddTo.Items.Count} 项");

        if (!islandTop.Any(item => HeaderText(item) == "从播放列表移除"))
        {
            Console.WriteLine("播放岛右键里没有「从播放列表移除」。");
            return 14;
        }

        Console.WriteLine("播放岛队列行菜单检查通过。");

        // 歌单页：那里应该多一条「从…移除」。
        await vm.ShowPageAsync(MusicPage.Playlists);
        for (var i = 0; i < 120 && vm.IsBusy; i++)
            await Task.Delay(150);
        await Task.Delay(500);

        if (vm.Tracks.Count == 0 || FindList(window) is not { } playlistList)
        {
            Console.WriteLine("歌单页没有内容，跳过第二遍（未登录时正常）。");
            return 0;
        }

        Console.WriteLine($"\n歌单页（{vm.SelectedPlaylist?.Name}）菜单：");
        Dump(playlistList.BuildRowMenu(vm.Tracks[0]).Items, "  ");

        // 本地页：应该有一条「从列表中移除」，而且不该有「从…移除」。
        if (vm.LocalFolders.Count > 0)
        {
            await vm.ShowPageAsync(MusicPage.Local);
            for (var i = 0; i < 200 && vm.IsBusy; i++)
                await Task.Delay(150);
            await Task.Delay(400);

            if (FindList(window) is { } localList && vm.Tracks.Count > 0)
            {
                Console.WriteLine("\n本地页菜单：");
                Dump(localList.BuildRowMenu(vm.Tracks[0]).Items, "  ");
            }
            else
            {
                Console.WriteLine("\n本地页没有可显示的曲目（目录可能是空的）。");
            }
        }

        return 0;
    }

    private static Control? Chevron(MenuItem item) =>
        item.GetVisualDescendants().OfType<Control>()
            .FirstOrDefault(c => c.Name == "PART_ChevronPath");

    /// <summary>把弹出层的根渲染成 PNG, 存到临时目录。</summary>
    private static void Save(Visual root, string fileName)
    {
        var size = root.Bounds.Size;
        if (size.Width < 1 || size.Height < 1)
            return;

        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), fileName);
        using var bitmap = new RenderTargetBitmap(
            new PixelSize((int)Math.Ceiling(size.Width), (int)Math.Ceiling(size.Height)),
            new Vector(96, 96));
        bitmap.Render(root);
        using var stream = System.IO.File.Create(path);
        bitmap.Save(stream, new PngBitmapEncoderOptions());
        Console.WriteLine($"  截图 {path}");
    }

    /// <summary>
    /// 找一个带曲目表的页面。首页是卡片排版、没有 <see cref="TrackList"/>，
    /// 所以先看当前页，没有就切到榜单页——那里不登录也有内容。
    /// </summary>
    private static async Task<TrackList?> FindListOnSomePageAsync(Window window, MainViewModel vm)
    {
        // 等当前页先把数据拉回来，控件才建得出来。
        for (var i = 0; i < 120 && vm.Tracks.Count == 0 && !vm.IsBusy; i++)
            await Task.Delay(150);

        if (FindList(window) is { } found)
            return found;

        Console.WriteLine("当前页没有曲目表，切到榜单页…");
        await vm.ShowPageAsync(MusicPage.Toplist);

        for (var i = 0; i < 150 && vm.Tracks.Count == 0; i++)
            await Task.Delay(150);

        // 榜单页现在默认是卡片墙，点开第一张榜才会露出曲目表。
        if (FindList(window) is null && vm.ToplistPage.Toplists.FirstOrDefault() is { } first)
        {
            await vm.ToplistPage.OpenToplistCommand.ExecuteAsync(first);
            for (var i = 0; i < 150 && vm.Tracks.Count == 0; i++)
                await Task.Delay(150);
        }

        await Task.Delay(500);
        return FindList(window);
    }

    private static TrackList? FindList(Window window) =>
        window.GetVisualDescendants()
            .OfType<TrackList>()
            .FirstOrDefault(t => t.IsEffectivelyVisible && t.DataContext is not null);

    private static string HeaderText(MenuItem item) => item.Header switch
    {
        // 表头现在是限宽的 TextBlock，直接 ToString 会打出类型名。
        TextBlock block => block.Text ?? "",
        null => "",
        _ => item.Header.ToString() ?? "",
    };

    private static void Dump(System.Collections.IEnumerable items, string indent)
    {
        foreach (var item in items)
        {
            switch (item)
            {
                case Separator:
                    Console.WriteLine($"{indent}----");
                    break;

                case MenuItem mi:
                    var disabled = mi.IsEnabled ? "" : "（不可用）";
                    Console.WriteLine($"{indent}{HeaderText(mi)}{disabled}");
                    if (mi.Items.Count > 0)
                        Dump(mi.Items, indent + "    ");
                    break;
            }
        }
    }
}
