using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using Lunote.Models;
using Lunote.Services;
using Lunote.ViewModels;

namespace Lunote.Cli;

/// <summary>
/// 验证译文歌词(离线,用合成 LRC,不访问网络):
/// <list type="number">
/// <item>非中文歌(英文)按时间戳挂上译文,<c>//</c> 占位与版权说明行被丢掉;</item>
/// <item>中文歌即使带了译文也不挂 -- '除中文以外' 这条只在解析层判一次;</item>
/// <item>播放条 '译' 开关: 落盘,歌词行译文显隐,桌面歌词第二行(有译文显示译文,没译文退回下一句)同步变化;</item>
/// <item>主行 / 播放岛读的 CurrentLyricText 始终是原文,不会变成译文.</item>
/// </list>
/// 会改配置并写盘,开头备份 settings.json 原始字节,结束原样写回.
/// </summary>
public static class LyricTranslationCheck
{
    private const string EnglishLrc = """
        [ti:Test Song]
        [ar:Tester]
        [offset:0]
        [00:00.00]Test Song - Tester
        [00:04.00]Lyrics by：Someone
        [00:10.00]Hello world
        [00:14.00]Second line
        """;

    private const string EnglishTranslation = """
        [ti:Test Song]
        [offset:0]
        [kana:1あ1い]
        [00:00.00]TME享有本翻译作品的著作权
        [00:04.00]//
        [00:10.00]你好世界
        [00:14.00]第二行
        """;

    private const string ChineseLrc = """
        [ti:中文歌]
        [offset:0]
        [00:00.00]中文歌 - 歌手
        [00:10.00]你好世界
        [00:14.00]第二行
        """;

    private const string ChineseTranslation = """
        [ti:中文歌]
        [offset:0]
        [00:00.00]中文歌 - 歌手
        [00:10.00]Some English translation
        [00:14.00]Another line
        """;

    public static async Task<int> RunAsync(MainViewModel vm)
    {
        var path = AppSettings.Path;
        var backup = File.Exists(path) ? File.ReadAllBytes(path) : null;
        var originalShow = AppSettings.Current.ShowLyricTranslation;

        try
        {
            await Task.Delay(400);
            return await Dispatcher.UIThread.InvokeAsync(() => Check(vm));
        }
        finally
        {
            AppSettings.Current.ShowLyricTranslation = originalShow;

            // 清掉检查塞进去的合成歌词,别让后续截图 / 断言看到它们.
            vm.CurrentLyricIndex = -1;
            vm.Lyrics.Clear();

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
        // ---------------------------------------------------------- 1. 解析:英文歌挂译文
        if (Application.Current?.Resources["LyricsTranslationFontSize"] is not double translationFont ||
            translationFont <= 0)
            return Fail("LyricsTranslationFontSize 资源没有初始化，译文行字号会退回默认值");

        var english = LyricsParser.Parse(EnglishLrc, EnglishTranslation);
        if (english.Count != 4)
            return Fail($"合成英文歌词应解析出 4 行，实际 {english.Count} 行");

        var hello = english.FirstOrDefault(l => l.Text == "Hello world");
        var second = english.FirstOrDefault(l => l.Text == "Second line");
        if (hello is null || hello.Translation != "你好世界")
            return Fail($"Hello world 的译文应为「你好世界」，实际「{hello?.Translation ?? "(缺失行)"}」");
        if (second is null || second.Translation != "第二行")
            return Fail($"Second line 的译文应为「第二行」，实际「{second?.Translation ?? "(缺失行)"}」");

        var credit = english.FirstOrDefault(l => l.Text.StartsWith("Test Song", StringComparison.Ordinal));
        if (credit is null || credit.HasTranslation)
            return Fail("版权说明行 / 占位行不该挂上译文");
        Console.WriteLine($"英文歌解析：{english.Count} 行，已挂译文 {english.Count(l => l.HasTranslation)} 行");

        // ---------------------------------------------------------- 2. 解析:中文歌忽略译文
        var chinese = LyricsParser.Parse(ChineseLrc, ChineseTranslation);
        if (chinese.Any(l => l.HasTranslation))
            return Fail("中文歌词不该挂译文（「除中文以外」判断失效了？）");
        Console.WriteLine($"中文歌解析：{chinese.Count} 行，译文已忽略");

        // ---------------------------------------------------------- 3. 开关联动
        vm.Lyrics.Clear();
        foreach (var line in english)
            vm.Lyrics.Add(line);

        var helloIndex = -1;
        for (var i = 0; i < english.Count; i++)
        {
            if (ReferenceEquals(english[i], hello))
            {
                helloIndex = i;
                break;
            }
        }
        vm.CurrentLyricIndex = helloIndex;

        // 先关再开, 模拟用户点播放条 '译' 按钮: 歌词行显隐要整体重算.
        vm.ShowLyricTranslation = false;
        if (AppSettings.Current.ShowLyricTranslation)
            return Fail("关闭译文后配置仍是开");
        if (vm.Lyrics.Any(l => l.IsTranslationVisible))
            return Fail("关闭译文后歌词页仍有译文行可见");
        if (vm.DesktopLyricsSecondText != "Second line")
            return Fail($"关闭译文后桌面第二行应退回下一句「Second line」，实际「{vm.DesktopLyricsSecondText}」");
        if (vm.CurrentLyricText != "Hello world")
            return Fail($"播放岛读的 CurrentLyricText 被改成了「{vm.CurrentLyricText}」，应始终是原文");

        var savedOff = File.Exists(AppSettings.Path) ? File.ReadAllText(AppSettings.Path) : "";
        if (savedOff.Length == 0 || !savedOff.Contains("\"ShowLyricTranslation\": false"))
            return Fail("关闭译文后配置没有落盘 ShowLyricTranslation=false");

        vm.ShowLyricTranslation = true;
        if (!AppSettings.Current.ShowLyricTranslation)
            return Fail("打开译文后配置仍是关");
        if (!hello.IsTranslationVisible || credit.IsTranslationVisible)
            return Fail("打开译文后只有带译文的行应该显示译文行");
        if (vm.DesktopLyricsSecondText != "你好世界")
            return Fail($"打开译文后桌面第二行应显示当前句译文，实际「{vm.DesktopLyricsSecondText}」");
        if (vm.CurrentLyricText != "Hello world")
            return Fail("打开译文后播放岛的主行不该变成译文");

        var savedOn = File.Exists(AppSettings.Path) ? File.ReadAllText(AppSettings.Path) : "";
        if (!savedOn.Contains("\"ShowLyricTranslation\": true"))
            return Fail("打开译文后配置没有落盘 ShowLyricTranslation=true");

        // 当前句没有译文时(前奏 / 占位行),桌面第二行仍退回下一句原文.
        vm.CurrentLyricIndex = 0;
        if (vm.DesktopLyricsSecondText != "Lyrics by：Someone")
            return Fail($"当前句无译文时桌面第二行应退回下一句，实际「{vm.DesktopLyricsSecondText}」");

        Console.WriteLine("译文歌词检查通过（解析 / 中文歌忽略译文 / 开关落盘 / 歌词页显隐 / 桌面第二行 / 播放岛原文）。");
        return 0;
    }

    private static int Fail(string why)
    {
        Console.WriteLine($"译文歌词检查失败：{why}");
        return 1;
    }
}
