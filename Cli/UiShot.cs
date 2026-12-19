using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lunote.Models;
using Lunote.Services.QQMusic;
using Lunote.ViewModels;
using Lunote.ViewModels.Pages;
using Lunote.Views;
using Lunote.Views.Controls;

namespace Lunote.Cli;

/// <summary>
/// 把主窗口渲染成 PNG 后退出。
///
/// 用途是无人值守地确认「界面确实画出来了」——GNOME Wayland 下
/// 外部截图工具拿不到画面，而 <see cref="RenderTargetBitmap"/> 直接走
/// Avalonia 自己的渲染管线，有没有 compositor 都能出图。
///
/// 顺带把绑定也验证了：如果 XAML 里某个 Binding 写错，渲染出来的
/// 就是空白或异常占位，肉眼一看就知道。
/// </summary>
public static class UiShot
{
    public static async Task CaptureAsync(Window window, MainViewModel vm, string path, string? query,
        bool playFirst = false, bool openLogin = false,
        Services.QQMusic.QrProvider loginProvider = Services.QQMusic.QrProvider.WeChat,
        string? page = null, int hoverRow = 0)
    {
        // 启动时第一页就在后台拉数据，先等它安静下来；
        // 不然后面的搜索会因为 IsBusy 直接返回，截出来的还是首页。
        for (var i = 0; i < 160 && vm.IsBusy; i++)
            await Task.Delay(120);

        // 指定页面时直接切过去，等它把数据拉完再截。
        if (page is { Length: > 0 } && query is not { Length: > 0 })
        {
            var target = PageOf(page);
            Console.WriteLine($"切到页面 {target}…");
            try
            {
                await vm.ShowPageAsync(target);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"页面加载失败（截图继续）：{ex.Message}");
            }
        }

        // 设置页的内容大多收在可展开卡片里，截图前全摊开，否则只能拍到几行标题。
        if (page == "settings")
        {
            await Task.Delay(700);

            var cards = await Dispatcher.UIThread.InvokeAsync(() => window.GetVisualDescendants()
                .OfType<IzumiUI.Controls.ExpanderSettingCard>()
                .ToList());

            // 先全摊开，等布局把新的高度算完，再滚到本地音乐那张卡：
            // 目录行和行上的恢复按钮在那里。反过来的话滚动位置会被后来的布局推走。
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                foreach (var card in cards)
                    card.IsExpanded = true;
            });
            await Task.Delay(700);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var card = cards.FirstOrDefault(item => (item.Header as string)?.Contains("本地音乐") == true);
                var scroll = card?.GetVisualAncestors()
                    .OfType<IzumiUI.Controls.SmoothScrollViewer>()
                    .FirstOrDefault();

                if (card is null || scroll?.Content is not Visual content)
                    return;

                // BringIntoView 会把卡片底边贴到视口底边；展开之后卡片很长，
                // 所以这里按卡片在滚动内容里的纵坐标直接定位，把标题留在视口上方一点。
                if (card.TranslatePoint(new Point(0, 0), content) is { } position)
                    scroll.Offset = new Vector(0, Math.Max(0, position.Y - 140));
            });
            await Task.Delay(700);
        }

        // 让界面先跑一次真实的搜索，截图里才有列表内容。
        if (query is { Length: > 0 })
        {
            vm.Query = query;
            try
            {
                await vm.SearchCommand.ExecuteAsync(null);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"搜索失败（截图继续）：{ex.Message}");
            }
        }

        // 封面是行内异步下载的，等大部分就绪再截，否则截出来全是占位图。
        if (vm.Tracks.Count > 0)
        {
            var want = vm.Tracks.Count * 3 / 4;
            for (var i = 0; i < 25 && vm.Tracks.Count(r => r.HasCover) < want; i++)
                await Task.Delay(120);
        }

        // 首页卡片封面是异步下的，等就位再截。
        if (vm.CurrentPage is HomePageViewModel home)
        {
            // 歌单墙的封面是按 300 解码的，比列表那份 72 慢，等一半就位再截，
            // 否则一半是占位音符。
            var covers = home.ForYou.Concat(home.Discover).ToList();
            var wantPl = Math.Max(1, covers.Count / 2);
            for (var i = 0; i < 30 && covers.Count(c => c.HasCover) < wantPl; i++)
                await Task.Delay(100);
        }

        // 排行榜卡片墙：封面 / 播放量 / 前三首都是异步取的，等预览齐了再截。
        if (vm.CurrentPage is ToplistPageViewModel toplist && toplist.IsCardsVisible)
        {
            for (var i = 0; i < 40 && toplist.Toplists.Any(row => !row.IsPreviewLoaded); i++)
                await Task.Delay(150);
        }

        // 已购页切到「专辑」分段，看卡片墙和空状态。
        if (Program.ShotAlbumTab)
        {
            vm.PurchasedPage.IsAlbumTab = true;
            await Task.Delay(900);
            Console.WriteLine($"已购专辑 {vm.PurchasedPage.Albums.Count} 张");
        }

        // 电台：验证种子队列与「按账号推荐」的取歌链路。
        if (Program.ShotRadio)
        {
            // 电台已经是独立页面了：先切过去，截到的才是用户看到的那一屏。
            await vm.SwitchToAsync(vm.RadioPage);
            await vm.StartRadioAsync();
            // 等封面下来，也等开台那条提示条自己走掉——截图里挂着一条提示很难看。
            await Task.Delay(3600);
            Console.WriteLine($"电台模式={vm.IsRadioMode}，队列 {vm.QueueItems.Count} 首");
        }

        // 自动播第一首：登录后优先挑会员曲，否则挑免费曲。
        // 电台已经开播了就别再插一脚——那会把电台的队列换成首页列表。
        if (playFirst && !Program.ShotRadio)
        {
            var row = (QQMusicClient.IsLoggedIn ? vm.Tracks.FirstOrDefault(r => r.NeedsVip) : null)
                      ?? vm.Tracks.FirstOrDefault(r => !r.NeedsVip);
            if (row is null)
            {
                Console.WriteLine("没有可匿名试听的曲目，跳过播放。");
            }
            else
            {
                Console.WriteLine($"自动播放：{row.Title} — {row.Artist}");
                try
                {
                    // 列表容器要等布局跑完才生成，否则找不到行内的按钮。
                    await Task.Delay(600);

                    // 优先点界面上的按钮，顺带验证 DataTemplate 里那个跨层级命令绑定。
                    if (!await ClickFirstPlayButtonAsync(window))
                        await vm.PlayCommand.ExecuteAsync(row);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"播放失败（截图继续）：{ex.Message}");
                }

                // 给解码器和进度定时器留出推进的时间。
                await Task.Delay(2600);
                Console.WriteLine($"音频后端 {vm.AudioBackend}，设备 {vm.DeviceFormat}");
                Console.WriteLine($"播放位置 {vm.PositionText} / {vm.DurationText}，进度 {vm.Progress:P0}");
            }
        }

        // IZUMI_SHOT_SWITCH=<页>：播完之后再切一页。
        // 用来拍「在放别的歌单时进电台页」这类跨页状态——先在某页播上，
        // 再切过去，才看得出卡片是不是把别人的播放状态挂到自己头上。
        if (Environment.GetEnvironmentVariable("IZUMI_SHOT_SWITCH") is { Length: > 0 } switchTo)
        {
            await vm.ShowPageAsync(PageOf(switchTo));
            await Task.Delay(800);
            Console.WriteLine($"已切到 {switchTo}（外壳 IsPlaying={vm.IsPlaying}，电台模式={vm.IsRadioMode}）");
        }

        // IZUMI_SHOT_FOCUS=<分组标题>：把那张卡滚到眼前。
        // 设置页一屏放不下，下半截（缓存、账号、关于）不滚就截不到。
        // 先找整张分组卡（GroupHeaderCard），没有再找组内那一行（GroupHeaderCardItem）——
        // 「缓存目录」这种只有一行的小分组，光按组名是找不到的（组本身不带标题）。
        if (Environment.GetEnvironmentVariable("IZUMI_SHOT_FOCUS") is { Length: > 0 } focus)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var candidates = window.GetVisualDescendants()
                    .OfType<IzumiUI.Controls.SettingCard>()
                    .Where(card => card.Header is string header && header.Contains(focus))
                    .ToList();

                if (candidates.Count == 0)
                    return;

                // 组内那一行的范围比整组小，滚过去之后标题正好在视口上方，别用整组把一行推到顶。
                var target = candidates.Count == 1
                    ? candidates[0]
                    : candidates.OrderBy(card => card.Bounds.Height).First();

                target.BringIntoView();
            });
            await Task.Delay(600);
        }

        // 等一帧稳定：搜索回来之后列表刚重建，布局要再跑一轮。
        await Task.Delay(400);

        // 想拍到提示条时给 IZUMI_INFOBAR_DEMO 一段文字：渲染前弹一条（截图回归用）。
        // 提示条自己几秒就走，所以要赶在渲染这一刻弹。
        if (Environment.GetEnvironmentVariable("IZUMI_INFOBAR_DEMO") is { Length: > 0 } demo)
        {
            Services.InfoBarService.InfoBarManager.Warning("警告", demo);
            await Task.Delay(500);
        }

        // 没在播时也要能看歌词页：底色应该退回主题色，而不是死黑。
        if (Program.ShotIdleLyrics)
        {
            vm.IsLyricsOpen = true;
            await Task.Delay(700);
        }

        // 拉开歌词页，确认底部滑出与排版。
        if (Program.ShotLyrics)
        {
            vm.IsLyricsOpen = true;

            // 歌词是随播放异步取的，等它回来再截，否则拍到的是「还没有歌词」。
            for (var i = 0; i < 30 && !vm.HasLyrics; i++)
                await Task.Delay(200);

            await Task.Delay(600);
            Console.WriteLine($"歌词页：{vm.Lyrics.Count} 行，当前行 {vm.CurrentLyricIndex}");

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var view = window.GetVisualDescendants().OfType<LyricsView>()
                    .FirstOrDefault();
                view?.DumpLayout();
            });

            // 手动滚一下：先确认「用户滚了就暂停跟随」，再等过 3 秒看它有没有自己回来。
            if (Program.ShotLyricScroll)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var view = window.GetVisualDescendants().OfType<LyricsView>()
                        .FirstOrDefault();
                    view?.ScrollForCheck(0);
                });

                await Task.Delay(700);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Console.WriteLine("用户滚动后：");
                    window.GetVisualDescendants().OfType<LyricsView>()
                        .FirstOrDefault()?.DumpLayout();
                });

                await Task.Delay(3400);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Console.WriteLine("恢复跟随后：");
                    window.GetVisualDescendants().OfType<LyricsView>()
                        .FirstOrDefault()?.DumpLayout();
                });
            }
        }

        // 桌面歌词是独立窗口，单独渲染一张，确认置顶浮窗的排版和文字。
        if (Program.ShotDesktopLyrics)
        {
            vm.IsDesktopLyricsOpen = true;
            await Task.Delay(900);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var extra = (Application.Current?.ApplicationLifetime as
                        Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
                    ?.Windows.OfType<DesktopLyricsWindow>()
                    .FirstOrDefault();

                if (extra is null)
                {
                    Console.WriteLine("桌面歌词窗口没有出现");
                    return;
                }

                using var bitmap = new RenderTargetBitmap(
                    new PixelSize((int)Math.Max(1, extra.Bounds.Width), (int)Math.Max(1, extra.Bounds.Height)),
                    new Vector(96, 96));
                bitmap.Render(extra);

                var path2 = path + ".desktop.png";
                using (var file = File.Create(path2))
                    bitmap.Save(file, new PngBitmapEncoderOptions());

                // 再把悬停态渲染一张：桌面歌词平时背景全透明，鼠标移上去才浮出卡片。
                if (extra.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "Frame") is { } frame)
                    ((IPseudoClasses)frame.Classes).Set(":pointerover", true);

                using var hover = new RenderTargetBitmap(
                    new PixelSize((int)Math.Max(1, extra.Bounds.Width), (int)Math.Max(1, extra.Bounds.Height)),
                    new Vector(96, 96));
                hover.Render(extra);

                var path3 = path + ".desktop.hover.png";
                using (var file = File.Create(path3))
                    hover.Save(file, new PngBitmapEncoderOptions());

                Console.WriteLine($"已渲染桌面歌词 {Path.GetFullPath(path2)}（{extra.Bounds.Width:F0}x{extra.Bounds.Height:F0}）");
                Console.WriteLine($"悬停态 {Path.GetFullPath(path3)}");
            });
        }

        // 托盘：原生菜单没法截图，只能把标题打出来看文案。
        if (Program.TrayCheckMode && window is MainWindow shell)
        {
            Console.WriteLine("托盘菜单（桌面歌词关）：");
            foreach (var line in shell.DumpTrayHeaders())
                Console.WriteLine("  " + line);

            vm.IsDesktopLyricsOpen = true;
            await Task.Delay(800);

            Console.WriteLine("托盘菜单（桌面歌词开）：");
            foreach (var line in shell.DumpTrayHeaders())
                Console.WriteLine("  " + line);

            vm.IsDesktopLyricsOpen = false;
            await Task.Delay(400);
        }

        // 摊开「新建歌单」对话框，用来验证那块覆盖层。
        if (Program.ShotAddPlaylist)
        {
            vm.OpenAddPlaylistCommand.Execute(null);
            await Task.Delay(300);
        }

        // 拉开播放列表抽屉。
        if (Program.ShotQueue)
        {
            vm.IsQueueOpen = true;
            await Task.Delay(600);
            Console.WriteLine($"播放列表抽屉：{vm.QueueItems.Count} 首");
        }

        // 手动给某一行挂上 :pointerover，用来验证「悬停时序号换成播放键」。
        // 无人值守环境没法真的移动鼠标，只能直接改伪类——样式链是同一套。
        //
        // 开着抽屉时作用在抽屉里的行上：那个列表没有序号列，
        // 悬停该浮出播放键、正在放的那一行该是律动条。
        if (hoverRow > 0)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var scope = Program.ShotQueue
                    ? window.FindControl<ScrollViewer>("QueueScroller")?.GetVisualDescendants().OfType<Button>()
                      ?? Enumerable.Empty<Button>()
                    : window.GetVisualDescendants().OfType<Button>();

                var rows = scope.Where(b => b.Classes.Contains("track")).ToList();

                if (rows.ElementAtOrDefault(hoverRow - 1) is not { } target)
                {
                    Console.WriteLine($"悬停：列表里只有 {rows.Count} 行，第 {hoverRow} 行不存在");
                    return;
                }

                ((IPseudoClasses)target.Classes).Set(":pointerover", true);
                var index = target.GetVisualDescendants().OfType<TextBlock>()
                    .FirstOrDefault(t => t.Classes.Contains("rowIndex"));
                var glyph = target.GetVisualDescendants()
                    .FirstOrDefault(c => c.Classes.Contains("rowGlyph"));
                Console.WriteLine(
                    $"悬停第 {hoverRow} 行：序号可见={index?.IsVisible.ToString() ?? "（无序号列）"}，播放键可见={glyph?.IsVisible}");
            });
            await Task.Delay(250);
        }

        // 展开登录面板，用来验证那块覆盖层的布局与绑定。
        if (openLogin)
        {
            // 先选渠道再开面板，否则申请到的是另一个渠道的二维码。
            vm.Provider = loginProvider;
            vm.OpenLoginCommand.Execute(null);

            // 二维码是异步申请的，等它真正到位再截图，否则拍到的是一块空白。
            for (var i = 0; i < 60 && vm.QrImage is null; i++)
                await Task.Delay(250);

            await Task.Delay(300);
            Console.WriteLine($"二维码：{(vm.QrImage is null ? "未加载" : "已加载")}，状态：{vm.QrStatusText}");
        }

        // 强制把当前页摆成加载态，确认「加载中不露内容 + 大圆环」这套遮罩。
        if (Program.ShotLoading)        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                vm.CurrentPage.IsBusy = true;
                vm.CurrentPage.Status = "正在加载这一页…";
            });
            await Task.Delay(400);
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var width = (int)Math.Max(window.Bounds.Width, window.Width);
            var height = (int)Math.Max(window.Bounds.Height, window.Height);
            if (width <= 0 || height <= 0)
                throw new InvalidOperationException($"窗口尺寸无效：{width}x{height}");

            using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
            bitmap.Render(window);

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            using var file = File.Create(path);
            bitmap.Save(file, new PngBitmapEncoderOptions());
        });

        Console.WriteLine($"已渲染 {Path.GetFullPath(path)}（{window.Bounds.Width:F0}x{window.Bounds.Height:F0}）");
        Console.WriteLine($"列表行数 {vm.Tracks.Count}，状态：{vm.Status}");
    }

    /// <summary>
    /// 播放岛截图: 先往队列里放几首(榜单第一首开播), 再点一下队列键展开, 最后渲染这个窗口.
    ///
    /// 点的是真按钮(走 XAML 里的 Click), 所以"展开 / 收起"这套逻辑本身也在验证范围里,
    /// 而不是直接把窗口高度写成一个数字了事.
    /// </summary>
    public static async Task CaptureIslandAsync(Window island, MainViewModel vm, string path)
    {
        for (var i = 0; i < 160 && vm.IsBusy; i++)
            await Task.Delay(120);

        // 首页没有曲目表, 换榜单: 匿名也能取到, 队列才填得满.
        try
        {
            await vm.ShowPageAsync(MusicPage.Toplist);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"榜单加载失败（截图继续）：{ex.Message}");
        }

        var row = vm.Tracks.FirstOrDefault(r => !r.NeedsVip) ?? vm.Tracks.FirstOrDefault();
        if (row is not null)
        {
            Console.WriteLine($"自动播放：{row.Title} — {row.Artist}");
            try
            {
                await vm.PlayCommand.ExecuteAsync(row);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"播放失败（截图继续）：{ex.Message}");
            }

            for (var i = 0; i < 60 && vm.QueueItems.Count == 0; i++)
                await Task.Delay(100);
        }
        else
        {
            Console.WriteLine("没取到曲目，播放岛会是空队列。");
        }

        // 标题位显示的是歌词, 不是歌名: 等第一句真的唱出来再拍.
        // 拍早了拍到的是"没歌词时回落成歌名"的那一版, 看不出这一项.
        for (var i = 0; i < 80 && !vm.HasCurrentLyric; i++)
            await Task.Delay(100);

        Console.WriteLine($"队列 {vm.QueueItems.Count} 首，歌名「{vm.NowPlayingTitle}」，" +
                          $"标题位「{vm.CurrentLyricText}」（第 {vm.CurrentLyricIndex + 1} / {vm.Lyrics.Count} 行）");

        // 先拍一张收起态: 那条 55 高的胶囊才是常态, 展开只是点开之后的样子.
        // 等一拍再拍, 开局那几次 Arrange 还没把宽度铺满, 早拍会拍到挤在左边的半成品.
        await Task.Delay(600);
        RenderIsland(island, path + ".collapsed.png");

        // 点真按钮展开. 高度是逐帧往上长的, 等它走到目标值再渲染,
        // 否则截到的是动画中途(只剩半截列表).
        if (island.FindControl<Button>("QueueToggleButton") is { } toggle)
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        else
            Console.WriteLine("没找到队列键（截图继续）。");

        var lastHeight = island.Bounds.Height;
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(100);

            var now = island.Bounds.Height;
            if (Math.Abs(now - lastHeight) < 0.5 && Math.Abs(now - island.Height) < 0.5)
                break;

            lastHeight = now;
        }

        await Task.Delay(200);
        Console.WriteLine($"展开后高度 {island.Bounds.Height:F0}（目标 {island.Height:F0}），" +
                          $"队列面板可见 {island.FindControl<Border>("QueueHost")?.IsVisible}");

        // 顺带在这个独立窗口里真弹一次队列行的右键菜单:
        // 菜单是 Popup, 截图拍不到它, 但至少能确认它在这个顶层窗口里建得起来, 量得出尺寸.
        if (island is Views.PlayIslandWindow islandWindow
            && vm.QueueItems.FirstOrDefault() is { } firstRow
            && island.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Classes.Contains("queueRow")) is { } rowButton)
        {
            var menu = islandWindow.BuildQueueRowMenu(vm, firstRow);
            menu.Open(rowButton);
            await Task.Delay(400);
            Console.WriteLine($"右键菜单 {menu.Bounds.Width:F0}x{menu.Bounds.Height:F0}，" +
                              $"一级 {menu.Items.Count} 项（含分隔线）");
            menu.Close();
        }

        RenderIsland(island, path);
    }

    /// <summary>把播放岛按当前尺寸渲染成 PNG.</summary>
    private static void RenderIsland(Window island, string path)
    {
        var width = (int)Math.Max(island.Bounds.Width, island.Width);
        var height = (int)Math.Max(island.Bounds.Height, island.Height);
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException($"播放岛尺寸无效：{width}x{height}");

        using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
        bitmap.Render(island);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var file = File.Create(path);
        bitmap.Save(file, new PngBitmapEncoderOptions());

        Console.WriteLine($"已渲染 {Path.GetFullPath(path)}（{width}x{height}）");
    }

    private static MusicPage PageOf(string name) => name.ToLowerInvariant() switch
    {
        "home" => MusicPage.Home,
        "daily" => MusicPage.Daily,
        "radio" => MusicPage.Radio,
        "toplist" => MusicPage.Toplist,
        "purchased" => MusicPage.Purchased,
        "playlists" => MusicPage.Playlists,
        "local" => MusicPage.Local,
        "settings" => MusicPage.Settings,
        _ => MusicPage.Home,
    };

    /// <summary>
    /// 找到列表第一行的「播放」按钮并触发它的命令。
    ///
    /// 之所以绕这么一圈：那个按钮的命令是通过
    /// <c>$parent[Window].DataContext</c> 跨层级绑上去的，最容易写错。
    /// 直接调 ViewModel 的命令验证不了绑定，点了才算数。
    /// </summary>
    private static async Task<bool> ClickFirstPlayButtonAsync(Window window)
    {
        Button? target = null;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            target = window.GetVisualDescendants()
                .OfType<Button>()
                .FirstOrDefault(b => b.Classes.Contains("track") && b.Command is not null);
        });

        if (target?.Command is not { } command)
            return false;

        var parameter = target.CommandParameter;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (command.CanExecute(parameter))
                command.Execute(parameter);
        });

        Console.WriteLine("已点击列表第一行");
        return true;
    }
}
