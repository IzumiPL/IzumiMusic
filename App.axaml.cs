using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
#if DEBUG
#endif
using Lunote.Services;
using Lunote.Utils;
using Lunote.ViewModels;
using Lunote.Views;

namespace Lunote;

public partial class App : Application
{
    // 30 秒一轮维护：先把闲置的封面 / 页面数据放掉，再决定要不要把内存还给系统。
    // 扫描本身只是遍历两个字典，比一轮 GC 便宜得多，所以频率可以比回收高。
    private readonly DispatcherTimer _maintenanceTimer = new() { Interval = TimeSpan.FromSeconds(30) };

    private int _maintenanceTicks;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);

        InitializeMaintenanceTimer();
    }

    private void InitializeMaintenanceTimer()
    {
        _maintenanceTimer.Tick += OnMaintenance;
        _maintenanceTimer.Start();
    }

    private void OnMaintenance(object? sender, EventArgs e)
    {
        var released = IdleRelease.Sweep();

        // 真放掉了东西才值得再收一趟（GC 最贵）；什么都没有时不打扰。
        // 另外每 4 轮（2 分钟）无条件收一次，维持原来「隔一阵回收一次」的节奏。
        _maintenanceTicks++;

        if (released || _maintenanceTicks % 4 == 0)
        {
            MemoryTrim.Request();
            Console.WriteLine($"Release Memory: {DateTime.UtcNow.ToString("HH:mm:ss")}");
        }   
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // 设置里的主题优先；截图回归时用 IZUMI_THEME=light/dark 覆盖，免得改配置再改回来。
        AppSettings.Load();

        // 配置里存的是下拉的取值（"System" / "Light" / "Dark"，首字母大写），
        // 比较前必须统一小写——只给环境变量做规范化会让 "Dark" 掉进 default 分支，
        // 表现就是「设置页明明选着深色，界面却是浅色」。
        var themeText = (Environment.GetEnvironmentVariable("IZUMI_THEME") ?? AppSettings.Current.Theme ?? "")
            .Trim().ToLowerInvariant();
        RequestedThemeVariant = themeText switch
        {
            "light" => ThemeVariant.Light,
            "dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };

        // 强调色走 IzumiUI 的 PrimaryColor：整条 Primary* 色阶由它派生，
        // 设置页改的也是这一个值，所以这里只需要在开窗前把它设好。
        // IZUMI_ACCENT 是截图回归用的临时覆盖（和 IZUMI_THEME 同一套路）。
        var accentText = Environment.GetEnvironmentVariable("IZUMI_ACCENT")
                         ?? AppSettings.Current.AccentColor;
        if (Avalonia.Media.Color.TryParse(accentText, out var accent))
        {
            IzumiUI.Styling.IzumiTheme.Instance.PreferSystemPrimaryColor = false;
            IzumiUI.Styling.IzumiTheme.Instance.PrimaryColor = accent;
        }

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // 桌面条目自己装：媒体卡的 DesktopEntry 只是一个文件名，
            // XDG 目录里没有对应 .desktop 时 GNOME 会显示 Unknown。
            // 自检不去动用户的真实文件，只跑逻辑。
            if (!Program.AnySelfCheck)
                DesktopEntryInstaller.Ensure();

            var vm = new MainViewModel();
            var window = new MainWindow { DataContext = vm };
            desktop.MainWindow = window;
            Program.MainWindow = window;

            // 播放岛归主窗口管(见 MainWindow.Island): 主窗口显示时浮上来, 关闭时一起收.
            // 它和主窗口共用同一份 DataContext, 不必另养一套状态.
#if DEBUG
            // 截图要在 Show 之前把 Opened 处理器挂上(Show 会同步触发 Opened),
            // 所以这里先把实例要出来; 真正的 Show 仍由主窗口的 OnOpened 做.
            if (Program.ShotIsland && Program.ShotPath is { } islandShotPath)
                AttachIslandShot(window.Island, vm, desktop, islandShotPath);
#endif

            // 主实例退出时把单实例 socket 清掉，下次启动不用先撞一次陈旧文件。
            desktop.Exit += (_, _) => Program.SingleInstance?.Dispose();

            // 自检 / 截图分支只在 Debug 里编进来；发布包里这段连同 Cli/ 整个目录都不存在，
            // 窗口起来就是普通启动（参数里那些开关也没人解析）。
#if DEBUG
            if (Program.ScrollCheckMode)
                AttachScrollCheck(window, vm, desktop);
            else if (Program.StepCheckMode)
                AttachStepCheck(window, vm, desktop);
            else if (Program.AutoNextMode)
                AttachAutoNext(window, vm, desktop);
            else if (Program.SeekCheckMode)
                AttachSeekCheck(window, vm, desktop);
            else if (Program.MoreCheckMode)
                AttachPagingCheck(window, vm, desktop);
            else if (Program.InfoBarCheckMode)
                AttachInfoBarCheck(window, vm, desktop);
            else if (Program.GradientCheckMode)
                AttachGradientCheck(window, vm, desktop);
            else if (Program.CloseCheckMode)
                AttachCloseCheck(window, vm, desktop);
            else if (Program.SettingsCheckMode)
                AttachSettingsCheck(window, vm);
            else if (Program.ExitCheckMode)
                AttachExitCheck(window, vm, desktop);
            else if (Program.HomeCheckMode)
                AttachHomeCheck(window, vm);
            else if (Program.LyricsPositionCheckMode)
                AttachLyricsPositionCheck(window, vm);
            else if (Program.LyricTranslationCheckMode)
                AttachLyricTranslationCheck(window, vm);
            else if (Program.QueueCheckMode)
                AttachQueueCheck(window, vm);
            else if (Program.SkipCheckMode)
                AttachSkipCheck(window, vm);
            else if (Program.MemoryCheckMode)
                AttachMemoryCheck(window, vm);
            else if (Program.EditCheckMode)
                AttachEditCheck(window, vm);
            else if (Program.CoverCheckMode)
                AttachCoverCheck(window, vm);
            else if (Program.DeleteCheckMode)
                AttachDeleteCheck(window, vm);
            else if (Program.RadioCheckMode)
                AttachRadioCheck(window, vm, desktop);
            else if (Program.CacheCheckMode)
                AttachCacheCheck(window, vm);
            else if (Program.NotifyCheckMode)
                AttachNotifyCheck(window, vm);
            else if (Program.SingleCheckMode)
                AttachSingleCheck(window, vm, desktop);
            else if (Program.VolumeCheckMode)
                AttachVolumeCheck(window, vm, desktop);
            else if (Program.LocalCheckMode)
                AttachLocalCheck(window, vm, desktop);
            else if (Program.PlaybackCheckMode)
                AttachPlaybackCheck(window, vm, desktop);
            else if (Program.LikeCheckMode)
                AttachLikeCheck(window, vm, desktop);
            else if (Program.StressMode)
                AttachStress(window, vm, desktop);
            else if (Program.RowMenuMode)
                AttachRowMenu(window, vm, desktop);
            else if (Program.ShotPath is { } shotPath && !Program.ShotIsland)
                AttachShot(window, vm, desktop, shotPath);
            else if (Program.ShotLoginPanel)
            {
                // 正常启动但直接摊开登录面板：一开窗就能扫码，不用再点一下。
                window.Opened += (_, _) =>
                {
                    vm.Provider = Program.ShotLoginProvider;
                    vm.OpenLoginCommand.Execute(null);
                };
            }
#endif
        }

        base.OnFrameworkInitializationCompleted();
    }

#if DEBUG
    /// <summary>--scrollcheck 模式：验证切页后能滚回正在播放的那一行，顺带量虚拟化。</summary>
    private static void AttachScrollCheck(MainWindow window, MainViewModel vm,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(120));
            Console.WriteLine("滚动检查超时，强制退出。");
            Environment.Exit(3);
        });

        window.Opened += async (_, _) =>
        {
            try
            {
                await Task.Delay(600);
                var code = await Cli.ScrollCheck.RunAsync(window, vm);
                vm.Dispose();
                desktop.Shutdown(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"滚动检查异常：{ex}");
                desktop.Shutdown(4);
            }
        };
    }

    /// <summary>--steps 模式：上一首 / 下一首之后，列表高亮有没有跟过来。</summary>
    private static void AttachStepCheck(MainWindow window, MainViewModel vm,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(120));
            Console.WriteLine("切歌检查超时，强制退出。");
            Environment.Exit(3);
        });

        window.Opened += async (_, _) =>
        {
            try
            {
                await Task.Delay(600);
                var code = await Cli.StepCheck.RunAsync(vm);
                vm.Dispose();
                desktop.Shutdown(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"切歌检查异常：{ex}");
                desktop.Shutdown(4);
            }
        };
    }

    /// <summary>--autonext 模式：等一首播完，看有没有自动接上下一首。</summary>
    private static void AttachAutoNext(MainWindow window, MainViewModel vm,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(240));
            Console.WriteLine("自动续播检查超时，强制退出。");
            Environment.Exit(3);
        });

        window.Opened += async (_, _) =>
        {
            try
            {
                await Task.Delay(600);
                var code = await Cli.AutoNextCheck.RunAsync(vm, Program.AutoNextQuery ?? "生日快乐");
                vm.Dispose();
                desktop.Shutdown(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"自动续播检查异常：{ex}");
                desktop.Shutdown(4);
            }
        };
    }

    /// <summary>--seekcheck 模式：验证进度条跳转真的换了播放位置。</summary>
    private static void AttachSeekCheck(MainWindow window, MainViewModel vm,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(180));
            Console.WriteLine("进度跳转检查超时，强制退出。");
            Environment.Exit(3);
        });

        window.Opened += async (_, _) =>
        {
            try
            {
                await Task.Delay(600);
                var code = await Cli.SeekCheck.RunAsync(window, vm, Program.SeekCheckQuery ?? "周杰伦");
                vm.Dispose();
                desktop.Shutdown(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"进度跳转检查异常：{ex}");
                desktop.Shutdown(4);
            }
        };
    }

    /// <summary>--localcheck 模式：验证本地多目录（侧栏子项、全部 / 单目录行数）。</summary>
    private static void AttachLocalCheck(MainWindow window, MainViewModel vm,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(120));
            Console.WriteLine("本地目录检查超时，强制退出。");
            Environment.Exit(3);
        });

        window.Opened += async (_, _) =>
        {
            try
            {
                await Task.Delay(600);
                var code = await Cli.LocalCheck.RunAsync(window, vm);
                vm.Dispose();
                // 和其它自检一样直接结束进程：Shutdown 之后常驻线程还在，
                // 进程不立刻退出会撞上 120s 兜底超时，输出一句误导人的「检查超时」。
                Console.Out.Flush();
                Environment.Exit(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"本地目录检查异常：{ex}");
                desktop.Shutdown(4);
            }
        };
    }

    /// <summary>--playbackcheck 模式：验证「退出存现场、下次接着听」的整条链。</summary>
    private static void AttachPlaybackCheck(MainWindow window, MainViewModel vm,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(120));
            Console.WriteLine("播放现场检查超时，强制退出。");
            Environment.Exit(3);
        });

        window.Opened += async (_, _) =>
        {
            try
            {
                await Task.Delay(600);
                var code = await Cli.PlaybackCheck.RunAsync(window, vm);
                vm.Dispose();
                Console.Out.Flush();
                Environment.Exit(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"播放现场检查异常：{ex}");
                Environment.Exit(4);
            }
        };
    }

    /// <summary>--likecheck 模式：播放条的心跟不跟共享索引、「添加到」判重索引好不好使。</summary>
    private static void AttachLikeCheck(MainWindow window, MainViewModel vm,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        window.Opened += (_, _) =>
        {
            try
            {
                // 只动 ViewModel 和共享状态，不等窗口画完；给一点时间让启动那几步（恢复现场）先跑完。
                var code = Cli.LikeCheck.Run(vm);
                vm.Dispose();
                Console.Out.Flush();
                Environment.Exit(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"喜欢 / 判重检查异常：{ex}");
                desktop.Shutdown(4);
            }
        };
    }

    /// <summary>--morecheck 模式：验证搜索 / 榜单滚到底能不能继续加页。</summary>
    private static void AttachPagingCheck(MainWindow window, MainViewModel vm,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(120));
            Console.WriteLine("分页检查超时，强制退出。");
            Environment.Exit(3);
        });

        window.Opened += async (_, _) =>
        {
            try
            {
                await Task.Delay(600);
                var code = await Cli.PagingCheck.RunAsync(window, vm, Program.MoreCheckQuery ?? "周杰伦");
                vm.Dispose();
                desktop.Shutdown(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"分页检查异常：{ex}");
                desktop.Shutdown(4);
            }
        };
    }

    /// <summary>--gradientcheck 模式：验证换主题色后 Hero / Daily 渐变跟着变。</summary>
    private static void AttachGradientCheck(MainWindow window, MainViewModel vm,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
            Console.WriteLine("渐变检查超时，强制退出。");
            Environment.Exit(3);
        });

        window.Opened += async (_, _) =>
        {
            try
            {
                var code = await Cli.GradientCheck.RunAsync(window);
                vm.Dispose();
                Console.Out.Flush();
                Environment.Exit(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"渐变检查异常：{ex}");
                desktop.Shutdown(4);
            }
        };
    }

    /// <summary>--exitcheck 模式：真实复现「选退出程序 → 点 ✕」后进程是否能结束。</summary>
    private static void AttachExitCheck(MainWindow window, MainViewModel vm,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        // 刻意不挂 30s 兜底：这个自检就是靠「进程有没有自己结束」来判断的。
        window.Opened += async (_, _) =>
        {
            try
            {
                var code = await Cli.ExitCheck.RunAsync(window, vm, desktop);
                vm.Dispose();
                Console.Out.Flush();
                Environment.Exit(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"退出检查异常：{ex}");
                Environment.Exit(4);
            }
        };
    }

    /// <summary>--homecheck 模式：验证首页登录引导显隐和电台横幅三层图标。</summary>
    /// <summary>--queuecheck 模式：播放列表增删 + 抽屉打开时定位到当前项。</summary>
    private static void AttachQueueCheck(MainWindow window, MainViewModel vm)
    {
        window.Opened += async (_, _) =>
        {
            try
            {
                var code = await Cli.QueueCheck.RunAsync(window, vm);
                vm.Dispose();
                Console.Out.Flush();
                Environment.Exit(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"队列检查异常：{ex}");
                Environment.Exit(4);
            }
        };
    }

    /// <summary>--skipcheck 模式：一首放不出来时自动接上下一首。</summary>
    private static void AttachSkipCheck(MainWindow window, MainViewModel vm)
    {
        window.Opened += async (_, _) =>
        {
            try
            {
                var code = await Cli.SkipCheck.RunAsync(vm);
                vm.Dispose();
                Console.Out.Flush();
                Environment.Exit(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"失败跳转检查异常：{ex}");
                Environment.Exit(4);
            }
        };
    }

    /// <summary>--memcheck 模式：反复切页，核对封面缓存预算与页面行数。</summary>
    private static void AttachMemoryCheck(MainWindow window, MainViewModel vm)
    {
        window.Opened += async (_, _) =>
        {
            try
            {
                var code = await Cli.MemoryCheck.RunAsync(vm);
                vm.Dispose();
                Console.Out.Flush();
                Environment.Exit(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"内存检查异常：{ex}");
                Environment.Exit(4);
            }
        };
    }

    /// <summary>--covercheck 模式：临时歌单上跑一遍封面同步，跑完删掉。</summary>
    private static void AttachCoverCheck(MainWindow window, MainViewModel vm)
    {
        window.Opened += async (_, _) =>
        {
            try
            {
                var code = await Cli.CoverCheck.RunAsync(vm);
                vm.Dispose();
                Console.Out.Flush();
                Environment.Exit(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"封面检查异常：{ex}");
                Environment.Exit(4);
            }
        };
    }

    /// <summary>--delcheck 模式：临时歌单上跑一遍删除，跑完顺手清掉。</summary>
    private static void AttachDeleteCheck(MainWindow window, MainViewModel vm)
    {
        window.Opened += async (_, _) =>
        {
            try
            {
                var code = await Cli.DeleteCheck.RunAsync(vm);
                vm.Dispose();
                Console.Out.Flush();
                Environment.Exit(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"删除检查异常：{ex}");
                Environment.Exit(4);
            }
        };
    }

    /// <summary>--editcheck 模式：本地歌移除，写盘与还原。</summary>
    private static void AttachEditCheck(MainWindow window, MainViewModel vm)
    {
        window.Opened += async (_, _) =>
        {
            try
            {
                var code = await Cli.EditCheck.RunAsync(vm);
                vm.Dispose();
                Console.Out.Flush();
                Environment.Exit(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"编辑检查异常：{ex}");
                Environment.Exit(4);
            }
        };
    }

    /// <summary>--cachecheck 模式：验证磁盘缓存的写入 / 淘汰 / 搬家 / 清空。</summary>
    private static void AttachCacheCheck(MainWindow window, MainViewModel vm)
    {
        window.Opened += async (_, _) =>
        {
            try
            {
                var code = await Cli.CacheCheck.RunAsync();
                vm.Dispose();
                Console.Out.Flush();
                Environment.Exit(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"缓存检查异常：{ex}");
                Environment.Exit(4);
            }
        };
    }

    private static void AttachNotifyCheck(MainWindow window, MainViewModel vm)
    {
        window.Opened += async (_, _) =>
        {
            try
            {
                var code = await Cli.NotifyCheck.RunAsync(vm);
                vm.Dispose();
                Console.Out.Flush();
                Environment.Exit(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"媒体卡检查异常：{ex}");
                Environment.Exit(4);
            }
        };
    }

    private static void AttachSingleCheck(MainWindow window, MainViewModel vm, IClassicDesktopStyleApplicationLifetime desktop)
    {
        window.Opened += async (_, _) =>
        {
            try
            {
                // 桌面条目要读 Avalonia 资源，必须在窗口起来之后跑。
                await Task.Delay(500);
                var code = Cli.SingleCheck.Run();
                vm.Dispose();
                Console.Out.Flush();
                desktop.Shutdown(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"单实例检查异常：{ex}");
                Environment.Exit(4);
            }
        };
    }

    private static void AttachHomeCheck(MainWindow window, MainViewModel vm)
    {
        window.Opened += async (_, _) =>
        {
            try
            {
                var code = await Cli.HomeCheck.RunAsync(window, vm);
                vm.Dispose();
                Console.Out.Flush();
                Environment.Exit(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"首页检查异常：{ex}");
                Environment.Exit(4);
            }
        };
    }

    /// <summary>--radiocheck 模式：验证电台队列能一直往后补，不会停在最后一首。</summary>
    private static void AttachRadioCheck(MainWindow window, MainViewModel vm,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(150));
            Console.WriteLine("电台检查超时，强制退出。");
            Environment.Exit(3);
        });

        window.Opened += async (_, _) =>
        {
            try
            {
                var code = await Cli.RadioCheck.RunAsync(vm);
                vm.Dispose();
                desktop.Shutdown(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"电台检查异常：{ex}");
                Environment.Exit(4);
            }
        };
    }

    /// <summary>--lyricsposcheck 模式：验证桌面歌词关窗后记住并显示回最后位置。</summary>
    private static void AttachLyricsPositionCheck(MainWindow window, MainViewModel vm)
    {
        window.Opened += async (_, _) =>
        {
            try
            {
                var code = await Cli.LyricsPositionCheck.RunAsync(window, vm);
                vm.Dispose();
                Console.Out.Flush();
                Environment.Exit(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"桌面歌词位置检查异常：{ex}");
                Environment.Exit(4);
            }
        };
    }

    /// <summary>--lyriccheck 模式: 离线验证译文歌词解析, 开关联动与桌面第二行规则.</summary>
    private static void AttachLyricTranslationCheck(MainWindow window, MainViewModel vm)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
            Console.WriteLine("译文歌词检查超时，强制退出。");
            Environment.Exit(3);
        });

        window.Opened += async (_, _) =>
        {
            try
            {
                await Task.Delay(600);
                var code = await Cli.LyricTranslationCheck.RunAsync(vm);
                vm.Dispose();
                Console.Out.Flush();
                Environment.Exit(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"译文歌词检查异常：{ex}");
                Environment.Exit(4);
            }
        };
    }

    /// <summary>--closecheck 模式：验证默认关闭行为是「收进托盘」且四处同步。</summary>
    private static void AttachCloseCheck(MainWindow window, MainViewModel vm,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        // 自检跑完会自己 Exit；用取消令牌收掉兜底任务，
        // 否则偶发会在「检查通过」之后又打一句误导人的「超时」。
        var cts = new System.Threading.CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cts.Token);
                Console.WriteLine("关闭行为检查超时，强制退出。");
                Environment.Exit(3);
            }
            catch (OperationCanceledException) { }
        });

        window.Opened += async (_, _) =>
        {
            try
            {
                var code = await Cli.CloseCheck.RunAsync(window, vm);
                vm.Dispose();
                cts.Cancel();
                Console.Out.Flush();
                Environment.Exit(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"关闭行为检查异常：{ex}");
                desktop.Shutdown(4);
            }
        };
    }

    /// <summary>--settingscheck 模式：验证设置页显示值 / 落盘值 / 生效值是同一条线。</summary>
    private static void AttachSettingsCheck(MainWindow window, MainViewModel vm)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
            Console.WriteLine("设置检查超时，强制退出。");
            Environment.Exit(3);
        });

        window.Opened += async (_, _) =>
        {
            try
            {
                await Task.Delay(600);
                var code = await Cli.SettingsCheck.RunAsync(vm);
                vm.Dispose();
                Console.Out.Flush();
                Environment.Exit(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"设置检查异常：{ex}");
                Environment.Exit(4);
            }
        };
    }

    /// <summary>--volumecheck 模式：验证音量 int 0–100、Slider 绑定与 0..1 换算。</summary>
    private static void AttachVolumeCheck(MainWindow window, MainViewModel vm,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
            Console.WriteLine("音量检查超时，强制退出。");
            Environment.Exit(3);
        });

        window.Opened += async (_, _) =>
        {
            try
            {
                var code = await Cli.VolumeCheck.RunAsync(window, vm);
                vm.Dispose();
                // 全局快捷键监听是常驻线程，Shutdown 之后进程不一定立刻退出；
                // 自检直接结束进程，免得每次都撞上兜底超时。
                Console.Out.Flush();
                Environment.Exit(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"音量检查异常：{ex}");
                desktop.Shutdown(4);
            }
        };
    }

    /// <summary>--infobarcheck 模式：验证播放流程不弹提示条、换内容弹新的一条。</summary>
    private static void AttachInfoBarCheck(MainWindow window, MainViewModel vm,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(120));
            Console.WriteLine("提示条检查超时，强制退出。");
            Environment.Exit(3);
        });

        window.Opened += async (_, _) =>
        {
            try
            {
                await Task.Delay(600);
                var code = await Cli.InfoBarCheck.RunAsync(window, vm, Program.InfoBarCheckQuery ?? "周杰伦");
                vm.Dispose();
                desktop.Shutdown(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"提示条检查异常：{ex}");
                desktop.Shutdown(4);
            }
        };
    }

    /// <summary>--rowmenu 模式：打印曲目右键菜单的结构，然后退出。</summary>
    private static void AttachRowMenu(MainWindow window, MainViewModel vm,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        window.Opened += async (_, _) =>
        {
            try
            {
                await Task.Delay(600);
                var code = await Cli.RowMenuCheck.RunAsync(window, vm);
                vm.Dispose();
                Console.Out.Flush();
                Environment.Exit(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"菜单检查异常：{ex}");
                desktop.Shutdown(4);
            }
        };
    }

    /// <summary>
    /// --stress 模式：跑播放稳定性回归（顺序切歌 + 快速连点），然后按结果退出。
    /// </summary>
    private static void AttachStress(MainWindow window, MainViewModel vm,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(180));
            Console.WriteLine("压力测试超时，强制退出。");
            Environment.Exit(3);
        });

        window.Opened += async (_, _) =>
        {
            try
            {
                await Task.Delay(600); // 等窗口和列表布局就绪
                var code = await Cli.PlaybackStress.RunAsync(vm, Program.StressQuery ?? "城南花已开");
                vm.Dispose();
                desktop.Shutdown(code);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"压力测试异常：{ex}");
                desktop.Shutdown(4);
            }
        };
    }

    /// <summary>
    /// --shot 模式：窗口一打开就渲染一帧存盘，然后退出。
    /// 加个看门狗，避免在没有合成器的环境里挂住不退。
    /// </summary>
    private static void AttachShot(MainWindow window, MainViewModel vm,
        IClassicDesktopStyleApplicationLifetime desktop, string shotPath)
    {
        // 拍完就撤闹钟: 否则渲染其实成功了, 日志还会多一句"超时", 看着像失败
        // (这条和 AttachIslandShot 一样, 别再各写一份无条件的).
        var watchdog = new System.Threading.CancellationTokenSource();

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(45), watchdog.Token);
                Console.WriteLine("渲染超时，强制退出。");
                Environment.Exit(3);
            }
            catch (TaskCanceledException)
            {
                // 正常走完了.
            }
        });

        window.Opened += async (_, _) =>
        {
            try
            {
                await Cli.UiShot.CaptureAsync(window, vm, shotPath, Program.ShotQuery,
                    Program.ShotPlay, Program.ShotLoginPanel, Program.ShotLoginProvider,
                    Program.ShotPage, Program.HoverRow);

                desktop.Shutdown();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"渲染失败：{ex}");
                desktop.Shutdown(1);
            }
            finally
            {
                watchdog.Cancel();
            }
        };
    }

    /// <summary>
    /// --shot --island 模式: 渲染播放岛.
    ///
    /// 播放岛是第二个窗口, 不走 MainWindow 的截图函数: 那边会顺手切页面 / 摊抽屉,
    /// 对一个 55 高的胶囊来说全是多余动作.
    /// </summary>
    private static void AttachIslandShot(PlayIslandWindow island, MainViewModel vm,
        IClassicDesktopStyleApplicationLifetime desktop, string shotPath)
    {
        // 抓图要联网(榜单 + 起播), 慢的时候一两分钟都有; 但拍完就得把闹钟撤掉,
        // 否则日志里会多一句"超时", 看着像失败.
        var watchdog = new System.Threading.CancellationTokenSource();

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(180), watchdog.Token);
                Console.WriteLine("播放岛渲染超时, 强制退出.");
                Environment.Exit(3);
            }
            catch (TaskCanceledException)
            {
                // 正常走完了.
            }
        });

        island.Opened += async (_, _) =>
        {
            try
            {
                await Cli.UiShot.CaptureIslandAsync(island, vm, shotPath);
                watchdog.Cancel();
                desktop.Shutdown();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"播放岛渲染失败：{ex}");
                watchdog.Cancel();
                desktop.Shutdown(1);
            }
        };
    }
#endif
}
