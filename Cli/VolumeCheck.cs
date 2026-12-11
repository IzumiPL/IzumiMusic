using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using IzumiMusic.Services;
using IzumiMusic.ViewModels;

namespace IzumiMusic.Cli;

/// <summary>
/// 验证音量改成 <c>int 0–100</c> 之后整条链路还对得上：
/// VM / AppSettings / 配置文件 / Slider 都是 0–100 整数，只有设备 API 换算成 0..1，
/// <c>AdjustVolume</c> 的加减步进与上下界夹取都正确。
///
/// 自检会反复改 <see cref="AppSettings.Current"/> 的音量并落盘，所以开头备份
/// settings.json 的原始字节，结束原样写回；原本没有配置文件时把自检期间生成的那份删掉。
/// </summary>
public static class VolumeCheck
{
    public static async Task<int> RunAsync(Window window, MainViewModel vm)
    {
        var path = AppSettings.Path;
        var backup = File.Exists(path) ? File.ReadAllBytes(path) : null;
        var original = AppSettings.Current.Volume;

        try
        {
            // 等窗口布局跑完，播放条里的 Slider 才挂进可视树。
            await Task.Delay(500);
            return await Dispatcher.UIThread.InvokeAsync(() => Check(window, vm));
        }
        finally
        {
            AppSettings.Current.Volume = original;
            try
            {
                if (backup is not null)
                    File.WriteAllBytes(path, backup);   // 有原文件：按字节原样还原
                else if (File.Exists(path))
                    File.Delete(path);                  // 原本没有：清掉自检自己生成的那份
            }
            catch (Exception ex) { Console.WriteLine($"还原配置文件失败：{ex.Message}"); }
        }
    }

    private static int Check(Window window, MainViewModel vm)
    {
        // 1. VM 属性确实是 int，且当前值在 0–100。
        var prop = typeof(MainViewModel).GetProperty(nameof(MainViewModel.Volume))!;
        if (prop.PropertyType != typeof(int))
            return Fail("Volume 不是 int（改类型没生效）");
        if (vm.Volume is < 0 or > 100)
            return Fail($"初始音量 {vm.Volume} 越界");
        if (vm.VolumeText != vm.Volume.ToString())
            return Fail($"VolumeText=\"{vm.VolumeText}\" 与 Volume={vm.Volume} 不一致");

        // 2. 配置里也是同一套整数单位，没有 0..1 的换算。
        var settingsProp = typeof(AppSettings).GetProperty(nameof(AppSettings.Volume))!;
        if (settingsProp.PropertyType != typeof(int))
            return Fail("AppSettings.Volume 不是 int");
        if (AppSettings.Current.Volume != vm.Volume)
            return Fail($"配置与 VM 不同步：配置 {AppSettings.Current.Volume}，VM {vm.Volume}");
        Console.WriteLine($"VM / 配置：Volume={vm.Volume} (int)，VolumeText=\"{vm.VolumeText}\"");

        // 3. Slider 范围 0–100，否则 int 的 80 会直接被顶到最大。
        var slider = window.GetVisualDescendants().OfType<Slider>()
            .FirstOrDefault(s => s.Classes.Contains("volume"));
        if (slider is null)
            return Fail("可视树里找不到 Slider.volume");
        if (slider.Minimum != 0 || slider.Maximum != 100 || slider.SmallChange != 1)
            return Fail($"Slider 范围不对：{slider.Minimum}–{slider.Maximum}，步进 {slider.SmallChange}");
        Console.WriteLine($"Slider：{slider.Minimum}–{slider.Maximum}，步进 {slider.SmallChange}");

        // 4. 双向绑定：Slider 的 double 值能推回 int 属性（只有运行时才看得出来）。
        slider.Value = 63;
        if (vm.Volume != 63)
            return Fail($"Slider.Value=63 没能推回 VM（现在 {vm.Volume}）");

        // 5. VM 写回配置仍是整数 0–100，显示文本跟着走。
        vm.Volume = 25;
        if (AppSettings.Current.Volume != 25)
            return Fail($"VM=25 时配置应写 25，实际 {AppSettings.Current.Volume}");
        if (vm.VolumeText != "25")
            return Fail($"VM=25 时 VolumeText 应为 \"25\"，实际 \"{vm.VolumeText}\"");
        Console.WriteLine("配置：VM 25 → AppSettings 25（整数），VolumeText=\"25\"");

        // 6. 落盘的配置里音量是整数，不是旧版的 0..1 小数。
        var saved = File.Exists(AppSettings.Path) ? File.ReadAllText(AppSettings.Path) : "";
        if (!saved.Contains("\"Volume\": 25"))
            return Fail($"配置文件里音量不是整数 25：{saved}");
        Console.WriteLine("落盘配置：\"Volume\": 25（整数）");

        // 7. AdjustVolume：加 / 减 / 上下界夹取（private，反射调）。
        var adjust = typeof(MainViewModel).GetMethod(
            "AdjustVolume", BindingFlags.Instance | BindingFlags.NonPublic);
        if (adjust is null)
            return Fail("找不到 AdjustVolume");

        adjust.Invoke(vm, new object[] { 1 });
        if (vm.Volume != 26) return Fail($"AdjustVolume(+1) 应为 26，实际 {vm.Volume}");
        adjust.Invoke(vm, new object[] { -1 });
        if (vm.Volume != 25) return Fail($"AdjustVolume(-1) 应为 25，实际 {vm.Volume}");

        vm.Volume = 100;
        adjust.Invoke(vm, new object[] { 1 });
        if (vm.Volume != 100) return Fail($"100 处再加应夹住，实际 {vm.Volume}");
        vm.Volume = 0;
        adjust.Invoke(vm, new object[] { -1 });
        if (vm.Volume != 0) return Fail($"0 处再减应夹住，实际 {vm.Volume}");
        Console.WriteLine("AdjustVolume：+1 / -1 正确，0 与 100 处夹取正确");

        Console.WriteLine("音量检查通过（int 0–100、Slider 绑定、配置同源、加减与边界）。");
        return 0;
    }

    private static int Fail(string why)
    {
        Console.WriteLine($"音量检查失败：{why}");
        return 1;
    }
}
