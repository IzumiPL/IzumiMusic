using System;
using System.Linq;
using Avalonia;
#if DEBUG
using Lunote.Cli;
#endif

namespace Lunote;

sealed class Program
{
    // 下面这一整块「自检 / 截图 / 接口探针」的开关只在 Debug 里存在。
    // Release 与发布包连参数解析都不做（见 <see cref="Main"/>），
    // 用户拿到的就是一个干净的播放器：没有任何能绕过单实例闸门、
    // 能改本机配置、能往账号里写歌单的隐藏入口。
#if DEBUG
    /// <summary>--shot 指定的输出路径；非空时启动后渲染一帧再退出。</summary>
    public static string? ShotPath { get; private set; }

    /// <summary>--shot 时顺便用来搜索一次的关键词，让截图里有内容。</summary>
    public static string? ShotQuery { get; private set; }

    /// <summary>--shot 时是否自动播第一首免费曲（验证声卡链路）。</summary>
    public static bool ShotPlay { get; private set; }

    /// <summary>--shot 时是否展开登录面板（验证那块覆盖层的布局）。</summary>
    public static bool ShotLoginPanel { get; private set; }

    /// <summary>--page 指定的页面：home / daily / toplist / purchased / playlists / settings。</summary>
    public static string? ShotPage { get; private set; }

    /// <summary>--login-panel 时默认展开哪个扫码标签页。</summary>
    public static Services.QQMusic.QrProvider ShotLoginProvider { get; private set; } = Services.QQMusic.QrProvider.Qq;

    /// <summary>--add-playlist 时开局就摊开「新建歌单」对话框，方便截图。</summary>
    public static bool ShotAddPlaylist { get; private set; }

    /// <summary>--queue 时截图前把播放列表抽屉拉出来。</summary>
    public static bool ShotQueue { get; private set; }

    /// <summary>--island 时截播放岛而不是主窗口(会先播一首, 再展开队列).</summary>
    public static bool ShotIsland { get; private set; }

    /// <summary>--album 时把已购页切到「专辑」分段。</summary>
    public static bool ShotAlbumTab { get; private set; }

    /// <summary>--radio 时开局就开一台电台，验证无限续播的队列。</summary>
    public static bool ShotRadio { get; private set; }

    /// <summary>--lyrics 时截歌词页（会先播一首，拿它的封面和歌词）。</summary>
    public static bool ShotLyrics { get; private set; }

    /// <summary>--idle-lyrics 时只摊开歌词页、不播放，验证「没在播时的主题色底」。</summary>
    public static bool ShotIdleLyrics { get; private set; }

    /// <summary>--lyric-scroll 时模拟用户滚歌词，验证「暂停跟随 → 几秒后回到当前行」。</summary>
    public static bool ShotLyricScroll { get; private set; }

    /// <summary>--desktop-lyrics 时顺便把桌面歌词窗口也渲染一张。</summary>
    public static bool ShotDesktopLyrics { get; private set; }

    /// <summary>--loading 时强制当前页处于加载态，用来确认统一的加载遮罩。</summary>
    public static bool ShotLoading { get; private set; }

    /// <summary>--scrollcheck 时验证「切页回来滚到当前曲目」和虚拟化，不截图。</summary>
    public static bool ScrollCheckMode { get; private set; }

    /// <summary>--hover 指定的行号（从 1 起）：截图前把这一行置为悬停态。</summary>
    public static int HoverRow { get; private set; }

    /// <summary>--rowmenu 时把右键菜单搭出来打一份，不截图。</summary>
    public static bool RowMenuMode { get; private set; }

    /// <summary>--steps 时验证上一首 / 下一首之后列表有没有同步选中。</summary>
    public static bool StepCheckMode { get; private set; }

    /// <summary>--stress 时跑播放稳定性回归，不截图。</summary>
    public static bool StressMode { get; private set; }

    /// <summary>--stress 用的搜索词。</summary>
    public static string? StressQuery { get; private set; }

    /// <summary>--autonext 时验证「播完自动下一首」，不截图。</summary>
    public static bool AutoNextMode { get; private set; }

    /// <summary>--autonext 用的搜索词。</summary>
    public static string? AutoNextQuery { get; private set; }

    /// <summary>--seekcheck 时验证进度条跳转，不截图。</summary>
    public static bool SeekCheckMode { get; private set; }

    /// <summary>--seekcheck 用的搜索词。</summary>
    public static string? SeekCheckQuery { get; private set; }

    /// <summary>--traycheck 时打印托盘菜单文案。</summary>
    public static bool TrayCheckMode { get; private set; }

    /// <summary>--localcheck 时验证本地多目录：侧栏子项、全部 / 单目录行数。</summary>
    public static bool LocalCheckMode { get; private set; }

    /// <summary>--morecheck 时验证搜索 / 榜单的滚动分页。</summary>
    public static bool MoreCheckMode { get; private set; }

    public static string? MoreCheckQuery { get; private set; }

    /// <summary>--infobarcheck 时验证提示条：播放不弹、换内容弹新条。</summary>
    public static bool InfoBarCheckMode { get; private set; }

    public static string? InfoBarCheckQuery { get; private set; }

    /// <summary>--volumecheck 时验证音量改成 int 0–100 后整条链路仍正确。</summary>
    public static bool VolumeCheckMode { get; private set; }

    /// <summary>--gradientcheck 时验证换主题色后横幅渐变的三个 stop 同步更新。</summary>
    public static bool GradientCheckMode { get; private set; }

    /// <summary>--closecheck 时验证默认关闭行为是「收进托盘」且四处同步。</summary>
    public static bool CloseCheckMode { get; private set; }

    /// <summary>--settingscheck 时验证设置页的「显示值 = 落盘值 = 生效值」。</summary>
    public static bool SettingsCheckMode { get; private set; }

    /// <summary>--playbackcheck 时验证「退出存现场、下次接着听」。</summary>
    public static bool PlaybackCheckMode { get; private set; }

    /// <summary>--likecheck 时验证播放条的心跟着共享索引走、「添加到」判重索引可用。</summary>
    public static bool LikeCheckMode { get; private set; }

    /// <summary>--exitcheck 时真实复现「选退出程序 → 点 ✕」是否能结束进程。</summary>
    public static bool ExitCheckMode { get; private set; }

    /// <summary>--homecheck 时验证首页登录引导显隐与电台横幅三层图标。</summary>
    public static bool HomeCheckMode { get; private set; }

    /// <summary>--lyricsposcheck 时验证桌面歌词关窗后记住最后显示位置。</summary>
    public static bool LyricsPositionCheckMode { get; private set; }

    /// <summary>--lyriccheck 时离线验证译文歌词解析, 开关联动与桌面第二行规则.</summary>
    public static bool LyricTranslationCheckMode { get; private set; }

    /// <summary>--queuecheck 时验证播放列表的增删与抽屉打开定位。</summary>
    public static bool QueueCheckMode { get; private set; }

    /// <summary>--skipcheck 时验证播放失败自动接上下一首。</summary>
    public static bool SkipCheckMode { get; private set; }

    /// <summary>--memcheck 时反复切页, 看封面缓存与页面行数有没有失控。</summary>
    public static bool MemoryCheckMode { get; private set; }

    /// <summary>--editcheck 时验证本地歌从列表移除能落盘、能还原。</summary>
    public static bool EditCheckMode { get; private set; }

    /// <summary>--covercheck 时验证歌单封面能上传并同步到 QQ 音乐(临时歌单, 跑完删掉)。</summary>
    public static bool CoverCheckMode { get; private set; }

    /// <summary>--delcheck 时验证删除歌单(临时歌单, 跑完删掉)。</summary>
    public static bool DeleteCheckMode { get; private set; }

    /// <summary>--radiocheck 时验证电台能一直往后补歌（队列不会停在最后一首）。</summary>
    public static bool RadioCheckMode { get; private set; }

    /// <summary>--cachecheck 时验证磁盘缓存：命中、超限淘汰、换目录搬家、清空。</summary>
    public static bool CacheCheckMode { get; private set; }

    /// <summary>--notifycheck 时验证系统媒体卡（MPRIS）挂载与双向链路，不截图。</summary>
    public static bool NotifyCheckMode { get; private set; }

    /// <summary>--singlecheck 时验证单实例闸门与桌面条目自动安装，不截图。</summary>
    public static bool SingleCheckMode { get; private set; }

    /// <summary>--audiocheck 时验证 PCM 环形缓冲、本地播放 / Seek / 快速切歌的生命周期。</summary>
    public static bool AudioCheckMode { get; private set; }
#endif

    /// <summary>主窗口。App 建好窗口后挂到这里：单实例收到「又启动了一次」时靠它把窗口抬出来。</summary>
    public static Views.MainWindow? MainWindow { get; set; }

    /// <summary>主实例的闸门。退出时 Dispose，把 socket 文件清掉。</summary>
    public static Services.SingleInstance? SingleInstance { get; private set; }

#if DEBUG
    /// <summary>
    /// 这一轮是不是自检 / 截图模式。
    ///
    /// 自检要能并发跑（你正开着软件、我这边还要截一张图），
    /// 所以这些模式必须绕开单实例闸门，否则会被在跑的窗口拦下来直接退出。
    /// 新加自检标志时记得加进这里。
    /// </summary>
    public static bool AnySelfCheck =>
        ShotPath is not null || ShotQuery is not null || ShotPage is not null || ShotPlay ||
        ShotLoginPanel || ShotAddPlaylist || ShotQueue || ShotAlbumTab || ShotRadio ||
        ShotIsland ||
        ShotLyrics || ShotIdleLyrics || ShotLyricScroll || ShotDesktopLyrics || ShotLoading ||
        HoverRow > 0 ||
        ScrollCheckMode || RowMenuMode || StepCheckMode || StressMode || AutoNextMode ||
        SeekCheckMode || TrayCheckMode || LocalCheckMode || MoreCheckMode || InfoBarCheckMode ||
        VolumeCheckMode || GradientCheckMode || CloseCheckMode || ExitCheckMode || HomeCheckMode ||
        LyricsPositionCheckMode || LyricTranslationCheckMode || QueueCheckMode || SkipCheckMode || MemoryCheckMode ||
        EditCheckMode || CoverCheckMode || DeleteCheckMode || RadioCheckMode || CacheCheckMode ||
        NotifyCheckMode || SingleCheckMode || SettingsCheckMode || PlaybackCheckMode || LikeCheckMode ||
        AudioCheckMode;
#else
    /// <summary>
    /// 发布版没有自检模式：恒假。
    /// 保留这两个属性是为了让 ViewModel 里的判断不用到处写 <c>#if DEBUG</c>
    /// （它们只影响「要不要存播放现场 / 要不要跳过单实例」这类内部行为）。
    /// </summary>
    public static bool AnySelfCheck => false;

    public static bool PlaybackCheckMode => false;
#endif


    // Avalonia 初始化前不能碰任何 Avalonia/第三方 API，所以自检分支放在最前面。
    [STAThread]
    public static int Main(string[] args)
    {
#if DEBUG
        // 下面这些命令行入口只在 Debug 版里存在：自检、截图、接口探针、账号工具。
        // 它们能绕过单实例闸门、能改本机配置、能往账号里写歌单，发布包里不该有。
        if (args.Contains("--audiocheck"))
        {
            var files = args.SkipWhile(a => a != "--audiocheck").Skip(1)
                .Where(a => !a.StartsWith("--", StringComparison.Ordinal))
                .ToArray();
            return AudioCheck.RunAsync(files).GetAwaiter().GetResult();
        }

        if (args.Contains("--audionetcheck"))
        {
            var query = args.SkipWhile(a => a != "--audionetcheck").Skip(1)
                            .FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal))
                        ?? "周杰伦";
            return AudioNetCheck.RunAsync(query).GetAwaiter().GetResult();
        }

        if (args.Contains("--audiosoak"))
        {
            var values = args.SkipWhile(a => a != "--audiosoak").Skip(1)
                .TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal))
                .ToArray();
            if (values.Length == 0)
            {
                Console.WriteLine("用法：dotnet run -- --audiosoak <音频文件> [观察秒数]");
                return 2;
            }

            var seconds = values.Length > 1 && int.TryParse(values[1], out var parsed) ? parsed : 60;
            return AudioSoak.RunAsync(values[0], seconds).GetAwaiter().GetResult();
        }

        if (args.Contains("--selftest"))
        {
            var query = args.SkipWhile(a => a != "--selftest").Skip(1).FirstOrDefault() ?? "周杰伦";
            return SelfTest.RunAsync(query).GetAwaiter().GetResult();
        }

        // 账号相关：都不需要 Avalonia，放在初始化之前。
        if (args.Contains("--account"))
            return AccountCli.Show();

        if (args.Contains("--qr"))
        {
            // --qr qq / --qr wechat 选渠道，缺省走微信（路径短、成功率高）。
            // --qr-no-open 给纯终端环境用：只存图，不去调系统看图程序。
            var which = args.SkipWhile(a => a != "--qr").Skip(1).FirstOrDefault();
            var provider = string.Equals(which, "qq", StringComparison.OrdinalIgnoreCase)
                ? Services.QQMusic.QrProvider.Qq
                : Services.QQMusic.QrProvider.WeChat;

            return QrLoginCli.RunAsync(provider, openImage: !args.Contains("--qr-no-open"))
                .GetAwaiter().GetResult();
        }

        // --code 用来离线验证换票接口：给个假码也该得到「码无效」，而不是参数错误。
        if (args.Contains("--code"))
        {
            var code = args.SkipWhile(a => a != "--code").Skip(1)
                .FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
            if (string.IsNullOrWhiteSpace(code))
            {
                Console.WriteLine("用法：dotnet run -- --code <授权码>");
                return 2;
            }

            return AccountCli.ExchangeCode(code);
        }

        if (args.Contains("--lib"))
            return AccountCli.Library();

        if (args.Contains("--newlist"))
            return AccountCli.PlaylistRoundTrip();

        if (args.Contains("--favprobe"))
            return AccountCli.FavProbe();

        // --addprobe：探重复加歌，服务端是报错还是静默成功（判重逻辑的依据）。
        if (args.Contains("--addprobe"))
            return AccountCli.AddProbe();

        // --dellist <编号>：清掉自检或手滑建的歌单。
        if (args.Contains("--dellist"))
        {
            var raw = args.SkipWhile(a => a != "--dellist").Skip(1)
                .FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
            if (!long.TryParse(raw, out var tid) || tid <= 0)
            {
                Console.WriteLine("用法：dotnet run -- --dellist <歌单编号>");
                return 2;
            }

            return AccountCli.DeletePlaylist(tid);
        }

        if (args.Contains("--vip"))
        {
            var query = args.SkipWhile(a => a != "--vip").Skip(1)
                            .FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal))
                        ?? "周杰伦";
            return AccountCli.TryVip(query);
        }
#endif

        // --shot 是给 Avalonia 之外用的，先摘出去，剩下的原样传给框架。
#if DEBUG
        var passthrough = new System.Collections.Generic.List<string>(args.Length);

        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--play")
            {
                ShotPlay = true;
                continue;
            }

            if (args[i] == "--login-panel")
            {
                ShotLoginPanel = true;

                // 可选值跟在后面：--login-panel qq / wechat。
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    ShotLoginProvider = string.Equals(args[++i], "qq", StringComparison.OrdinalIgnoreCase)
                        ? Services.QQMusic.QrProvider.Qq
                        : Services.QQMusic.QrProvider.WeChat;
                }

                continue;
            }

            if (args[i] == "--page")
            {
                // 可选值跟在后面：--page daily。
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    ShotPage = args[++i];
                continue;
            }

            if (args[i] == "--add-playlist")
            {
                ShotAddPlaylist = true;
                continue;
            }

            if (args[i] == "--queue")
            {
                // 抽屉里要有东西才看得出效果，所以顺便播一首。
                ShotQueue = true;
                ShotPlay = true;
                continue;
            }

            if (args[i] == "--island")
            {
                // 播放岛是另一个窗口: 输出路径还是 --shot 给的那个, 只是渲染对象换了.
                ShotIsland = true;
                continue;
            }

            if (args[i] == "--radio")
            {
                ShotRadio = true;
                continue;
            }

            if (args[i] == "--lyrics")
            {
                ShotLyrics = true;
                ShotPlay = true;
                continue;
            }

            if (args[i] == "--idle-lyrics")
            {
                ShotIdleLyrics = true;
                continue;
            }

            if (args[i] == "--lyric-scroll")
            {
                ShotLyricScroll = true;
                ShotLyrics = true;
                ShotPlay = true;
                continue;
            }

            if (args[i] == "--desktop-lyrics")
            {
                ShotDesktopLyrics = true;
                ShotPlay = true;
                continue;
            }

            if (args[i] == "--loading")
            {
                ShotLoading = true;
                continue;
            }

            if (args[i] == "--album")
            {
                ShotAlbumTab = true;
                continue;
            }

            if (args[i] == "--scrollcheck")
            {
                ScrollCheckMode = true;
                continue;
            }

            if (args[i] == "--hover")
            {
                if (i + 1 < args.Length && int.TryParse(args[i + 1], out var n))
                {
                    HoverRow = n;
                    i++;
                }

                continue;
            }

            if (args[i] == "--rowmenu")
            {
                RowMenuMode = true;
                continue;
            }

            if (args[i] == "--steps")
            {
                StepCheckMode = true;
                continue;
            }

            if (args[i] == "--stress")
            {
                StressMode = true;
                while (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    StressQuery = args[++i];
                continue;
            }

            if (args[i] == "--autonext")
            {
                AutoNextMode = true;
                while (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    AutoNextQuery = args[++i];
                continue;
            }

            if (args[i] == "--traycheck")
            {
                TrayCheckMode = true;
                continue;
            }

            if (args[i] == "--localcheck")
            {
                LocalCheckMode = true;
                continue;
            }

            if (args[i] == "--morecheck")
            {
                MoreCheckMode = true;
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    MoreCheckQuery = args[++i];
                continue;
            }

            if (args[i] == "--seekcheck")
            {
                SeekCheckMode = true;
                while (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    SeekCheckQuery = args[++i];
                continue;
            }

            if (args[i] == "--infobarcheck")
            {
                InfoBarCheckMode = true;
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    InfoBarCheckQuery = args[++i];
                continue;
            }

            if (args[i] == "--volumecheck")
            {
                VolumeCheckMode = true;
                continue;
            }

            if (args[i] == "--gradientcheck")
            {
                GradientCheckMode = true;
                continue;
            }

            if (args[i] == "--closecheck")
            {
                CloseCheckMode = true;
                continue;
            }

            if (args[i] == "--settingscheck")
            {
                SettingsCheckMode = true;
                continue;
            }

            if (args[i] == "--lyriccheck")
            {
                LyricTranslationCheckMode = true;
                continue;
            }

            if (args[i] == "--playbackcheck")
            {
                PlaybackCheckMode = true;
                continue;
            }

            if (args[i] == "--likecheck")
            {
                LikeCheckMode = true;
                continue;
            }

            if (args[i] == "--exitcheck")
            {
                ExitCheckMode = true;
                continue;
            }

            if (args[i] == "--homecheck")
            {
                HomeCheckMode = true;
                continue;
            }

            if (args[i] == "--lyricsposcheck")
            {
                LyricsPositionCheckMode = true;
                continue;
            }

            if (args[i] == "--queuecheck")
            {
                QueueCheckMode = true;
                continue;
            }

            if (args[i] == "--skipcheck")
            {
                SkipCheckMode = true;
                continue;
            }

            if (args[i] == "--memcheck")
            {
                MemoryCheckMode = true;
                continue;
            }

            if (args[i] == "--editcheck")
            {
                EditCheckMode = true;
                continue;
            }

            if (args[i] == "--covercheck")
            {
                CoverCheckMode = true;
                continue;
            }

            if (args[i] == "--delcheck")
            {
                DeleteCheckMode = true;
                continue;
            }

            if (args[i] == "--radiocheck")
            {
                RadioCheckMode = true;
                continue;
            }

            if (args[i] == "--cachecheck")
            {
                CacheCheckMode = true;
                continue;
            }

            if (args[i] == "--notifycheck")
            {
                NotifyCheckMode = true;
                continue;
            }

            if (args[i] == "--singlecheck")
            {
                SingleCheckMode = true;
                continue;
            }

            if (args[i] == "--audiocheck")
            {
                AudioCheckMode = true;
                continue;
            }

            if (args[i] != "--shot")
            {
                passthrough.Add(args[i]);
                continue;
            }

            var values = new System.Collections.Generic.List<string>();
            while (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                values.Add(args[++i]);

            ShotPath = values.ElementAtOrDefault(0) ?? "shot.png";
            ShotQuery = values.ElementAtOrDefault(1);
        }
#else
        // 发布版没有 --play / --shot / 各种 check：参数原样交给 Avalonia。
        var passthrough = new System.Collections.Generic.List<string>(args);
#endif

        // ---------------------------------------------------------------- 单实例
        // 点桌面图标、点系统媒体卡上的应用名，桌面都会再执行一次 Exec。
        // 没有这道闸门就会起第二个进程：它抢不到 MPRIS 名字（退成 instance<pid>），
        // 系统里多出一张空媒体卡，而且那张卡上的上一首/下一首对着一个没有队列的播放器，
        // 按了当然没反应。所以这里先问「是不是已经有人开着」。
        if (!AnySelfCheck)
        {
            var gate = Services.SingleInstance.TryAcquire(ActivateRunningInstance, out var single);

            if (gate == Services.SingleInstance.AcquireResult.AlreadyRunning)
                return 0;

            SingleInstance = single;

            // 进程被正常关闭 / Ctrl+C 时都要清掉 socket 文件，否则下次启动会先撞一次陈旧文件。
            AppDomain.CurrentDomain.ProcessExit += (_, _) => SingleInstance?.Dispose();
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime([.. passthrough]);
        return 0;
    }

    /// <summary>另一个进程要求「把已有窗口抬出来」时执行。从 socket 的后台线程来，得 post 回 UI 线程。</summary>
    private static void ActivateRunningInstance()
    {
        Console.WriteLine("[单实例] 收到第二次启动请求，把已有窗口抬出来");
        Avalonia.Threading.Dispatcher.UIThread.Post(() => MainWindow?.ActivateFromExternalRequest());
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .With(new Win32PlatformOptions
            {
                CompositionMode =
                [
                    Win32CompositionMode.WinUIComposition,
                    Win32CompositionMode.RedirectionSurface
                ],

                WinUICompositionBackdropCornerRadius = 42f
            })
            .LogToTrace();
}
