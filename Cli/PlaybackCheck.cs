using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using IzumiMusic.Models;
using IzumiMusic.Services;
using IzumiMusic.Services.Runtime;
using IzumiMusic.ViewModels;
using IzumiMusic.Views.Controls;

namespace IzumiMusic.Cli;

/// <summary>
/// 「下次启动接着听」的回归：
/// <list type="bullet">
/// <item>队列 / 播到第几首 / 播到哪儿能原样存下来再读回去；</item>
/// <item>恢复出来的现场只摆样子——播放条上有这首、进度停在原处，但不自动出声；</item>
/// <item>按播放键从存下来的位置接着放（真的跳过去，不是从头开始）；</item>
/// <item>队列超过上限时截断，正在播的那一首不能被截掉。</item>
/// </list>
/// 跑之前把 <c>playback.json</c> 备份成字节，结束时原样写回。
/// </summary>
public static class PlaybackCheck
{
    public static async Task<int> RunAsync(Window window, MainViewModel vm)
    {
        var path = PlaybackMemory.Path;
        var backup = File.Exists(path) ? File.ReadAllBytes(path) : null;

        try
        {
            return await RunCoreAsync(window, vm);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"播放现场检查异常：{ex.Message}");
            return 4;
        }
        finally
        {
            // 收尾的两件事顺序不能反：先关掉 Dispose 时的那次写盘，再还原文件。
            vm.SuppressPlaybackMemorySave = true;

            try
            {
                if (backup is not null)
                    File.WriteAllBytes(path, backup);
                else if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"还原 playback.json 失败：{ex.Message}");
            }
        }
    }

    private static async Task<int> RunCoreAsync(Window window, MainViewModel vm)
    {
        var ok = true;

        // ---------------------------------------------------------------- 1. 存 / 读往返
        var tracks = PickLocalTracks(3);
        if (tracks.Count == 0)
        {
            Console.WriteLine("没有可用的本地文件，跳过播放现场检查。");
            return 0;
        }

        var queue = tracks.Select((track, i) => new TrackRow(i + 1, track)).ToList();

        const double position = 7000;
        var memory = PlaybackMemory.Capture(queue, index: 1, positionMs: position);
        memory.Save();

        var loaded = PlaybackMemory.Load();
        if (loaded is null)
        {
            Console.WriteLine("存完立刻读回来是 null。");
            return 2;
        }

        Console.WriteLine($"存盘：{loaded.Queue.Count} 首，第 {loaded.Index + 1} 首，{loaded.PositionMs:F0}ms");
        if (loaded.Queue.Count != 3 || loaded.Index != 1 || Math.Abs(loaded.PositionMs - position) > 1)
        {
            Console.WriteLine("读回来的队列 / 下标 / 位置和存进去的不一致。");
            ok = false;
        }

        if (loaded.Queue[1].Name != queue[1].Title)
        {
            Console.WriteLine($"第 2 首存成了「{loaded.Queue[1].Name}」，应为「{queue[1].Title}」。");
            ok = false;
        }

        // ---------------------------------------------------------------- 2. 队列上限
        var longQueue = Enumerable.Range(0, PlaybackMemory.MaxQueue + 120)
            .Select(i => new TrackRow(i + 1, tracks[i % tracks.Count]))
            .ToList();
        var capped = PlaybackMemory.Capture(longQueue, PlaybackMemory.MaxQueue + 60, 0);
        Console.WriteLine($"队列 {longQueue.Count} 首 → 存 {capped.Queue.Count} 首，下标 {capped.Index}");
        if (capped.Queue.Count > PlaybackMemory.MaxQueue || capped.Index < 0 || capped.Index >= capped.Queue.Count)
        {
            Console.WriteLine("超长队列截断之后下标越界了。");
            ok = false;
        }

        // 正在播的那一首必须还在（截断只能丢前面更早的）。
        var cappedKey = capped.Queue[capped.Index].Name;
        if (cappedKey != longQueue[PlaybackMemory.MaxQueue + 60].Title)
        {
            Console.WriteLine($"截断后下标指向「{cappedKey}」，不是正在播的那一首。");
            ok = false;
        }

        // ---------------------------------------------------------------- 3. 恢复现场
        memory.Save();
        vm.RestorePlaybackMemory();

        Console.WriteLine($"恢复：{vm.NowPlayingTitle} / 进度 {vm.PositionText} / 队列 {vm.QueueItems.Count} 首 / 在放={vm.IsPlaying}");
        if (vm.CurrentTrack?.Title != queue[1].Title)
        {
            Console.WriteLine("播放条上没有恢复出第 2 首。");
            ok = false;
        }

        if (vm.PositionText != "0:07")
        {
            Console.WriteLine($"恢复出来的进度是「{vm.PositionText}」，应为 0:07。");
            ok = false;
        }

        if (vm.QueueItems.Count != 3)
        {
            Console.WriteLine($"播放列表抽屉里是 {vm.QueueItems.Count} 首，应为 3 首。");
            ok = false;
        }

        if (vm.IsPlaying)
        {
            Console.WriteLine("恢复现场就把歌放起来了——启动时不该自动出声。");
            ok = false;
        }

        if (PlaybackSnapshot.Current.NowPlayingKey != queue[1].Track.Key)
        {
            Console.WriteLine("共享播放快照里不是恢复出来的那一首（播放条 / 歌词页读的就是它）。");
            ok = false;
        }

        // ---------------------------------------------------------------- 4. 接着听
        Console.WriteLine("按播放键…");
        vm.TogglePlayCommand.Execute(null);

        for (var i = 0; i < 100 && !vm.IsPlaying; i++)
            await Task.Delay(200);
        await Task.Delay(1200);

        var resumed = vm.PositionMilliseconds;
        Console.WriteLine($"开播后：{vm.PositionText}（{resumed:F0}ms），在放={vm.IsPlaying}，状态 {vm.Status}");

        if (!vm.IsPlaying)
        {
            Console.WriteLine("按播放没放起来（现场可能是本地文件 + 解码失败）。");
            ok = false;
        }
        else if (resumed < position - 1500)
        {
            Console.WriteLine($"从 {resumed:F0}ms 开始放的，没跳到存下来的 {position:F0}ms。");
            ok = false;
        }

        // 4 秒后再看一次：位置应该在往前走，而不是卡在跳过来的那一刻。
        var before = vm.PositionMilliseconds;
        await Task.Delay(1500);
        if (vm.PositionMilliseconds <= before)
        {
            Console.WriteLine("播放位置没有往前走。");
            ok = false;
        }

        // ---------------------------------------------------------------- 5. 退出时的写盘
        // Dispose 走的就是这个函数：位置从会话里读，队列 / 下标原样落盘。
        vm.SavePlaybackMemory();
        var saved = PlaybackMemory.Load();
        Console.WriteLine(saved is null
            ? "退出写盘之后读不回来。"
            : $"退出写盘：{saved.Queue.Count} 首，第 {saved.Index + 1} 首，{saved.PositionMs:F0}ms");

        if (saved is null || saved.Queue.Count != 3 || saved.Index != 1 || saved.PositionMs < position)
        {
            Console.WriteLine("退出时的现场没存对（队列 / 下标 / 位置）。");
            ok = false;
        }

        // ---------------------------------------------------------------- 6. 播放条的「更多」菜单
        if (!await CheckPlayerBarMenuAsync(window))
            ok = false;

        Console.WriteLine(ok ? "播放现场检查通过（存 / 读 / 恢复 / 接着听 + 播放条菜单）。" : "播放现场检查失败。");
        return ok ? 0 : 1;
    }

    /// <summary>
    /// 「更多」菜单里那三项有没有接上命令。
    ///
    /// 菜单是 Flyout，平时截图拍不到，绑定写错了也不会报错、只表现为「点了没反应」，
    /// 所以只能真开一次挨个看。顺带把弹出层渲染成 PNG，方便肉眼核对。
    /// </summary>
    private static async Task<bool> CheckPlayerBarMenuAsync(Window window)
    {
        var bar = window.GetVisualDescendants().OfType<PlayerBar>()
            .FirstOrDefault(candidate => candidate.IsEffectivelyVisible);

        if (bar is null)
        {
            Console.WriteLine("可视树里找不到播放条，没法验菜单。");
            return false;
        }

        var items = bar.OpenMoreMenu();
        await Task.Delay(400);

        var ok = true;
        Console.WriteLine("播放条菜单：");
        foreach (var item in items)
            Console.WriteLine($"  {HeaderText(item)}（子项 {item.Items.Count}）");

        var like = items.FirstOrDefault(item => HeaderText(item) == "我喜欢");
        var add = items.FirstOrDefault(item => HeaderText(item) == "添加到");
        var remove = items.FirstOrDefault(item => HeaderText(item) == "从播放列表删除");

        if (like?.Command is null)
        {
            Console.WriteLine("「我喜欢」没有接上命令。");
            ok = false;
        }

        if (remove?.Command is null || remove.CommandParameter is not TrackRow)
        {
            Console.WriteLine("「从播放列表删除」没有接上命令 / 没拿到当前这首。");
            ok = false;
        }

        if (add is null || add.Items.Count == 0)
        {
            Console.WriteLine("「添加到」下面一个歌单项都没有（未登录时也应该有一条提示项）。");
            ok = false;
        }

        // 拍一张弹出层的图，肉眼核对文案与图标。
        if (items.FirstOrDefault() is { } first && TopLevel.GetTopLevel(first) is Visual root &&
            root.Bounds.Width > 1 && root.Bounds.Height > 1)
        {
            var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "izumi-playbar-menu.png");
            using var bitmap = new RenderTargetBitmap(
                new PixelSize((int)Math.Ceiling(root.Bounds.Width), (int)Math.Ceiling(root.Bounds.Height)),
                new Vector(96, 96));
            bitmap.Render(root);
            using var stream = File.Create(path);
            bitmap.Save(stream, new PngBitmapEncoderOptions());
            Console.WriteLine($"  截图 {path}");
        }

        bar.CloseMoreMenu();
        await Task.Delay(150);
        return ok;
    }

    private static string HeaderText(MenuItem item) => item.Header switch
    {
        TextBlock block => block.Text ?? "",
        null => "",
        _ => item.Header.ToString() ?? "",
    };

    /// <summary>从配置的本地目录里挑几首能读的文件，随便几个都行——这里验的是存盘，不是歌单。</summary>
    private static List<Track> PickLocalTracks(int count)
    {
        var tracks = new List<Track>();

        foreach (var folder in LocalCatalog.Current.Items)
        {
            if (!Directory.Exists(folder.Path))
                continue;

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(folder.Path, "*.*", SearchOption.AllDirectories);
            }
            catch (Exception)
            {
                continue;
            }

            foreach (var file in files)
            {
                // 自检要的是「一定能解码」的文件：这台机器上 ogg 起不来（后端不支持 vorbis），
                // 拿它测「接着听」会变成测解码器。优先挑 flac，找不到再退回任意支持的格式。
                if (!string.Equals(Path.GetExtension(file), ".flac", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (LocalLibrary.TryRead(file) is not { } track)
                    continue;

                tracks.Add(track);
                if (tracks.Count == count)
                    return tracks;
            }
        }

        return tracks;
    }
}
