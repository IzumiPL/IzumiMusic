using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using IzumiUI.Styling;

namespace IzumiMusic.Cli;

/// <summary>
/// 验证 Colors.axaml 里的横幅渐变真的绑到了库动态生成的 Primary* 色阶：
/// 改 <see cref="IzumiTheme.PrimaryColor"/> 之后，同一支笔刷的三个 GradientStop 要跟着变。
/// 用 StaticResource 时这里会失败——那只会在 XAML 加载时求值一次，而库换色是
/// Remove 旧色阶字典 + Add 新整本。
/// </summary>
public static class GradientCheck
{
    private static readonly Color Changed = Color.Parse("#FF12A594"); // 湖绿，和默认紫罗兰区分明显

    public static async Task<int> RunAsync(Window window)
    {
        // 等布局跑完、资源字典挂齐。
        await Task.Delay(500);
        var original = await Dispatcher.UIThread.InvokeAsync(() => IzumiTheme.Instance.PrimaryColor);

        try
        {
            var (hero, daily) = await Dispatcher.UIThread.InvokeAsync(() => Resolve(window));
            var before = await Dispatcher.UIThread.InvokeAsync(() => new[] { Stops(hero), Stops(daily) });
            Print("初始", before);

            // 初始中段就得等于当前主题色：拿到透明黑说明 DynamicResource 没解析到色阶。
            if (before[0][1] != original || before[1][1] != original)
                return Fail($"渐变中段不等于当前主题色 {original}（DynamicResource 没解析到 Primary*？）");

            await Dispatcher.UIThread.InvokeAsync(() => { IzumiTheme.Instance.PrimaryColor = Changed; });
            await Task.Delay(200);
            var after = await Dispatcher.UIThread.InvokeAsync(() => new[] { Stops(hero), Stops(daily) });
            Print("换色后", after);

            if (after[0][1] != Changed || after[1][1] != Changed)
                return Fail("换主题色后渐变中段没跟着变（笔刷里还是 StaticResource？）");

            for (var i = 0; i < 2; i++)
            {
                if (after[i][0] == before[i][0] || after[i][2] == before[i][2])
                    return Fail($"第 {i} 支笔刷的首尾 stop 没更新");
                // Colors.axaml 现在按「浅 → 主色 → 半透明」排：
                // 首 stop = PrimaryPressedColor（lighten / darken 后的不透明色），
                // 末 stop = PrimaryColor2 = WithAlpha(primary, 120)，同 RGB、alpha 压到 120。
                if (after[i][0].A != 255 || after[i][0] == Changed)
                    return Fail($"第 {i} 支笔刷首 stop 不是 PrimaryPressedColor：{Fmt(after[i])}");
                if (after[i][2].A != 120 || after[i][2].R != Changed.R ||
                    after[i][2].G != Changed.G || after[i][2].B != Changed.B)
                    return Fail($"第 {i} 支笔刷末 stop 不是 PrimaryColor2：{Fmt(after[i])}");
            }

            // 换回去也要生效——资源通知不是只单向一次。
            await Dispatcher.UIThread.InvokeAsync(() => { IzumiTheme.Instance.PrimaryColor = original; });
            await Task.Delay(200);
            var restored = await Dispatcher.UIThread.InvokeAsync(() => new[] { Stops(hero), Stops(daily) });
            if (restored[0][1] != original || restored[1][1] != original)
                return Fail("恢复原主题色后渐变没变回去");

            Console.WriteLine("渐变检查通过（换主题色后 Hero / Daily 三个 stop 同步更新，恢复也生效）。");
            return 0;
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() => { IzumiTheme.Instance.PrimaryColor = original; });
        }
    }

    private static (LinearGradientBrush Hero, LinearGradientBrush Daily) Resolve(Window window)
    {
        var theme = window.ActualThemeVariant;

        // ThemeDictionaries 里的资源必须带主题查：不带 theme 的 TryFindResource 重载
        // 只翻普通资源，找不到 Light / Dark 两份字典里的笔刷。
        object? Find(string key)
        {
            if (Avalonia.Application.Current!.Resources.TryGetResource(key, theme, out var v))
                return v;
            return window.TryFindResource(key, theme, out var w) ? w : null;
        }

        Console.WriteLine($"当前主题：{theme?.Key ?? "null"}");
        foreach (var key in new[] { "SidebarBackgroundBrush", "PrimaryColor", "HeroGradientBrush", "DailyGradientBrush" })
            Console.WriteLine($"  资源 {key} → {Find(key)?.GetType().Name ?? "(null)"}");

        if (Find("HeroGradientBrush") is not LinearGradientBrush hero)
            throw new InvalidOperationException("找不到 HeroGradientBrush");
        if (Find("DailyGradientBrush") is not LinearGradientBrush daily)
            throw new InvalidOperationException("找不到 DailyGradientBrush");
        return (hero, daily);
    }

    private static Color[] Stops(LinearGradientBrush brush) =>
        brush.GradientStops.Select(s => s.Color).ToArray();

    private static string Fmt(Color[] stops) =>
        string.Join(" / ", stops.Select(c => $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}"));

    private static void Print(string tag, Color[][] all)
    {
        Console.WriteLine($"{tag} Hero：{Fmt(all[0])}");
        Console.WriteLine($"{tag} Daily：{Fmt(all[1])}");
    }

    private static int Fail(string why)
    {
        Console.WriteLine($"渐变检查失败：{why}");
        return 1;
    }
}
