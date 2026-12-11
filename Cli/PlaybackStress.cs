using System;
using System.Linq;
using System.Threading.Tasks;
using IzumiMusic.ViewModels;
using IzumiMusic.Models;

namespace IzumiMusic.Cli;

/// <summary>
/// 播放稳定性回归测试：按顺序播若干首，再模拟快速连点。
///
/// 重点盯「瞬间就播完」这种症状——正常播放 1 秒后进度至少要到 0:01，
/// 如果还是 0:00 或者状态是中断/失败，就说明会话被后来的请求踩掉了。
/// </summary>
public static class PlaybackStress
{
    public static async Task<int> RunAsync(MainViewModel vm, string query, int rounds = 6)
    {
        vm.Query = query;
        Console.WriteLine($"搜索「{query}」…");
        await vm.SearchCommand.ExecuteAsync(null);
        await Task.Delay(400);
        Console.WriteLine($"拿到 {vm.Tracks.Count} 条，其中 {vm.Tracks.Count(r => !r.NeedsVip)} 首可试听\n");

        var rows = vm.Tracks.Where(r => !r.NeedsVip).Take(rounds).ToList();
        if (rows.Count < 2)
        {
            Console.WriteLine("可试听曲目不足，无法做切换测试。");
            return 1;
        }

        var failures = 0;

        Console.WriteLine("【顺序播放】每首播 1.2 秒后换下一首");
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            await vm.PlayCommand.ExecuteAsync(row);
            await Task.Delay(1200);

            var ok = Judge(vm, out var detail);
            Console.WriteLine($"  [{i + 1}/{rows.Count}] {Trim(row.Title),-22} {detail}");
            if (!ok)
                failures++;
        }

        Console.WriteLine("\n【快速连点】不等上一个完成就切下一首，触发会话竞争");
        for (var i = 0; i < Math.Min(rows.Count, 5); i++)
        {
            _ = vm.PlayCommand.ExecuteAsync(rows[rows.Count - 1 - i]); // 故意不 await
            await Task.Delay(120);
        }

        // 让最后那个请求真正落地并开始出声。
        await Task.Delay(3000);
        var finalOk = Judge(vm, out var finalDetail);
        Console.WriteLine($"  最终状态 {finalDetail}");
        if (!finalOk)
            failures++;

        Console.WriteLine(failures == 0
            ? "\n全部通过：没有出现瞬间播完 / 中断。"
            : $"\n{failures} 次异常，需要继续排查。");
        return failures == 0 ? 0 : 2;
    }

    private static bool Judge(MainViewModel vm, out string detail)
    {
        var position = vm.PositionText;
        var status = vm.Status;
        var advanced = position != "0:00";

        var bad = !advanced
                  || status.Contains("中断", StringComparison.Ordinal)
                  || status.Contains("失败", StringComparison.Ordinal)
                  || status.Contains("播完了", StringComparison.Ordinal);

        detail = $"{position,-6} {status}";
        return !bad;
    }

    private static string Trim(string text) =>
        text.Length <= 22 ? text : text[..21] + "…";
}
