using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Layout;
using Avalonia.Styling;
using Avalonia.Threading;
using Lunote.Services;
using Lunote.Services.QQMusic;
using Lunote.ViewModels;
using Lunote.ViewModels.Pages;

namespace Lunote.Cli;

/// <summary>
/// 验证「设置页显示的值」和「程序真正用的值」是同一个。
///
/// 这类 bug 的形态很固定：下拉里明明白白选着「深色 / 320k」，程序却按浅色 / 无损跑，
/// 因为配置里存的是下拉取值，而消费方拿另一种写法的字面量去比——一条都匹配不上，
/// 全部掉进 default 分支。界面照样能正确回显，所以光看界面永远发现不了。
///
/// 这里逐项把「显示 → 落盘字符串 → 生效值」三段钉住：
/// <list type="number">
/// <item>启动时的主题变体要和配置对得上（跟随系统时不校验，那本来就随机器）；</item>
/// <item>运行时切主题，<c>ActualThemeVariant</c> 立刻跟着变（不是只改了配置）；</item>
/// <item>音质下拉每一档，<c>PreferredQuality</c> 都要落到对应档位，不能永远是无损；</item>
/// <item>歌词对齐 / 字号要落到视图读的那份资源上，不能只改了配置；</item>
/// <item>标题栏全屏按钮的显隐从配置读回来，别让开关显示「开」而按钮不见了。</item>
/// </list>
///
/// 会改主题、音质、歌词外观并落盘，所以开头备份 settings.json 原始字节，结束原样写回。
/// </summary>
public static class SettingsCheck
{
    public static async Task<int> RunAsync(MainViewModel vm)
    {
        var path = AppSettings.Path;
        var backup = File.Exists(path) ? File.ReadAllBytes(path) : null;

        var originalTheme = AppSettings.Current.Theme;
        var originalQuality = AppSettings.Current.Quality;
        var originalFullScreen = AppSettings.Current.FullScreenButtonIsVisible;
        var originalAlign = AppSettings.Current.LyricsHorizontalAlignment;
        var originalFontSize = AppSettings.Current.LyricsFontSize;
        var originalLyricLines = AppSettings.Current.DesktopLyricsLines;

        try
        {
            await Task.Delay(400);
            return await Dispatcher.UIThread.InvokeAsync(() => Check(vm));
        }
        finally
        {
            AppSettings.Current.Theme = originalTheme;
            AppSettings.Current.Quality = originalQuality;
            AppSettings.Current.FullScreenButtonIsVisible = originalFullScreen;
            AppSettings.Current.LyricsHorizontalAlignment = originalAlign;
            AppSettings.Current.LyricsFontSize = originalFontSize;
            AppSettings.Current.DesktopLyricsLines = originalLyricLines;

            // 主题变体与歌词那几份资源也要退回原样：进程马上就退了，但同一进程里
            // 后续的截图 / 断言不该被自检留下的状态影响。
            Dispatcher.UIThread.Post(() =>
            {
                if (Application.Current is not { } app)
                    return;

                app.RequestedThemeVariant = originalTheme.ToLowerInvariant() switch
                {
                    "light" => ThemeVariant.Light,
                    "dark" => ThemeVariant.Dark,
                    _ => ThemeVariant.Default,
                };

                app.Resources["LyricsHorizontalAlignment"] = originalAlign;
                app.Resources["LyricsFontSize"] = originalFontSize;
                app.Resources["CurrentLyricsFontSize"] = originalFontSize + 4.5;
                app.Resources["LyricsTranslationFontSize"] = Math.Max(10, originalFontSize * 0.75);
            });

            try
            {
                if (backup is not null)
                    File.WriteAllBytes(path, backup);
                else if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex) { Console.WriteLine($"还原配置文件失败：{ex.Message}"); }
        }
    }

    private static int Check(MainViewModel vm)
    {
        var settings = vm.PageOf<SettingsPageViewModel>();
        var app = Application.Current!;

        // ---------------------------------------------------------- 1. 启动时的主题
        var configured = AppSettings.Current.Theme.ToLowerInvariant();
        var actual = app.ActualThemeVariant?.Key?.ToString() ?? "null";
        Console.WriteLine($"配置主题「{AppSettings.Current.Theme}」，实际主题「{actual}」");

        if (configured is "light" or "dark")
        {
            var expect = configured == "dark" ? "Dark" : "Light";
            if (!string.Equals(actual, expect, StringComparison.OrdinalIgnoreCase))
                return Fail($"配置是 {configured}，启动后却是 {actual}（主题字符串没匹配上？）");
        }

        // 下拉里选中的那一格，必须就是配置里的值——防止一边按忽略大小写比较、
        // 另一边按区分大小写比较，两边说法不一致。
        var expectIndex = Array.IndexOf(AppSettings.ThemeValues, AppSettings.Current.Theme);
        if (expectIndex < 0)
            return Fail($"主题存的是「{AppSettings.Current.Theme}」，不是取值表里的写法");
        if (settings.CurrentThemeIndex != expectIndex)
            return Fail($"下拉选中第 {settings.CurrentThemeIndex} 格，配置却是「{AppSettings.Current.Theme}」");

        // ---------------------------------------------------------- 2. 运行时切主题
        var probe = configured == "dark" ? 0 : 2;   // 切到和当前相反的一档
        settings.CurrentThemeIndex = probe;
        var afterKey = app.ActualThemeVariant?.Key?.ToString() ?? "null";
        Console.WriteLine($"切到第 {probe} 格 → 实际主题「{afterKey}」，配置「{AppSettings.Current.Theme}」");

        if (!string.Equals(afterKey, probe == 2 ? "Dark" : "Light", StringComparison.OrdinalIgnoreCase))
            return Fail("设置页改了主题，运行时变体没跟着变（只改了配置？）");

        settings.CurrentThemeIndex = expectIndex;

        // ---------------------------------------------------------- 3. 音质档位
        // 显示值 → 落盘字符串 → 取流档位，三处必须是同一条线。
        (string Display, string Stored, QQMusicClient.Quality Want)[] qualityCases =
        [
            ("无损 flac", AppSettings.QualityValues[0], QQMusicClient.Quality.Lossless),
            ("320k mp3", AppSettings.QualityValues[1], QQMusicClient.Quality.High),
            ("128k mp3", AppSettings.QualityValues[2], QQMusicClient.Quality.Standard),
        ];

        for (var i = 0; i < qualityCases.Length; i++)
        {
            var (display, stored, want) = qualityCases[i];

            // 先挪到别的格再挪回来：索引没变化时源生成器不会调 partial 方法，
            // 断言就会落在「上一次的值」上，白跑一趟。
            settings.QualityIndex = (i + 1) % qualityCases.Length;
            settings.QualityIndex = i;

            if (!string.Equals(AppSettings.Current.Quality, stored, StringComparison.Ordinal))
                return Fail($"选「{display}」应存「{stored}」，实际存「{AppSettings.Current.Quality}」");

            var got = AppSettings.Current.PreferredQuality;
            Console.WriteLine($"音质「{display}」→ 存「{AppSettings.Current.Quality}」→ 取流档位 {got}");
            if (got != want)
                return Fail($"选「{display}」却按 {got} 取流（大小写没匹配上？）");
        }

        // ---------------------------------------------------------- 4. 歌词对齐 / 字号
        // 这两项生效的落点是视图读的资源，不是配置本身；写进配置却没落到资源上，
        // 界面照样回显「居中 / 20px」，歌词却还是默认的拉伸 / 16px。
        settings.CurrentLyricsHorizontalAlignment = "居中";
        var align = app.Resources["LyricsHorizontalAlignment"];
        if (align is not HorizontalAlignment.Center)
            return Fail($"歌词对齐选「居中」，资源却是 {align ?? "(空)"}");

        settings.CurrentLyricsFontSize = 20;
        var size = app.Resources["LyricsFontSize"];
        if (size is not double fontSize || Math.Abs(fontSize - 20) > 0.01)
            return Fail($"歌词字号选 20px，资源却是 {size ?? "(空)"}");
        Console.WriteLine($"歌词：对齐「{AppSettings.Current.LyricsHorizontalAlignment}」→ 资源 {align}，字号 {size}");

        // ---------------------------------------------------------- 5. 桌面歌词行数
        settings.CurrentLyricsLineIndex = 1;
        if (AppSettings.Current.DesktopLyricsLines != 2)
            return Fail($"桌面歌词选两行，配置却是 {AppSettings.Current.DesktopLyricsLines} 行");
        Console.WriteLine($"桌面歌词：第 1 格 → 配置 {AppSettings.Current.DesktopLyricsLines} 行");

        // ---------------------------------------------------------- 6. 全屏按钮显隐
        Console.WriteLine($"全屏按钮：配置 {AppSettings.Current.FullScreenButtonIsVisible}，VM {vm.FullScreenButtonIsVisible}");
        if (vm.FullScreenButtonIsVisible != AppSettings.Current.FullScreenButtonIsVisible)
            return Fail("标题栏全屏按钮的显隐没从配置读回来（开关显示开、按钮却不见了）");

        // ---------------------------------------------------------- 7. 落盘的字符串就是下拉的取值
        var saved = File.Exists(AppSettings.Path) ? File.ReadAllText(AppSettings.Path) : "";
        if (saved.Length > 0 && !saved.Contains($"\"Quality\": \"{AppSettings.Current.Quality}\""))
            return Fail($"配置文件里的音质不是下拉取值：{saved}");
        Console.WriteLine($"落盘配置：\"Quality\": \"{AppSettings.Current.Quality}\"");

        // 闲置释放不进设置页(写死 5 分钟), 但它仍然是 "配置里没有, 扫描照着跑" 的一项:
        // 顺手钉一下, 防止有人把它悄悄加回配置而扫描却还按常量算.
        Console.WriteLine($"闲置释放：固定 {IdleRelease.IdleFor.TotalMinutes} 分钟（不进设置页）");
        if (IdleRelease.IdleFor != TimeSpan.FromMinutes(IdleRelease.IdleMinutes))
            return Fail($"闲置释放的固定时长算错了：{IdleRelease.IdleFor}");

        Console.WriteLine("设置检查通过（主题 / 音质 / 歌词外观 / 全屏按钮：显示值 = 落盘值 = 生效值）。");
        return 0;
    }

    private static int Fail(string why)
    {
        Console.WriteLine($"设置检查失败：{why}");
        return 1;
    }
}
