using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using IzumiMusic.Models;

namespace IzumiMusic.Services;

/// <summary>
/// LRC 解析。QQ 音乐回的歌词是标准 LRC，但结构上比规范松散：
/// 一行可能带多个时间标签（副歌重复用同一句），也可能先来一串 [ti:]/[ar:] 元数据，
/// 还有 [offset:±ms] 用来整体校准。这里按「能认的都认，认不出就跳过」处理。
/// </summary>
public static class LyricsParser
{
    /// <summary>把整份 LRC 拆成按时间排好的行；解析不出任何一行时返回空列表。</summary>
    public static IReadOnlyList<LyricLine> Parse(string? lrc)
    {
        if (string.IsNullOrWhiteSpace(lrc))
            return [];

        var offsetMs = 0.0;
        var parsed = new List<(double Time, string Text)>();

        foreach (var rawLine in lrc.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
                continue;

            var times = new List<double>();
            var rest = line;

            // 时间标签可能连续出现多个，也可能和 [offset:] 混在一起，所以循环剥。
            while (rest.Length > 2 && rest[0] == '[')
            {
                var close = rest.IndexOf(']');
                if (close <= 0)
                    break;

                var tag = rest[1..close];
                rest = rest[(close + 1)..];

                if (TryParseTimestamp(tag, out var ms))
                {
                    times.Add(ms);
                    continue;
                }

                if (tag.StartsWith("offset:", StringComparison.OrdinalIgnoreCase) &&
                    double.TryParse(tag[7..], NumberStyles.Float, CultureInfo.InvariantCulture, out var shift))
                {
                    offsetMs = shift;
                }

                // ti / ar / al / by 之类的元数据标签：剥掉就行，不需要值。
            }

            var text = rest.Trim();
            if (times.Count == 0 || text.Length == 0)
                continue;

            foreach (var time in times)
                parsed.Add((time, text));
        }

        if (parsed.Count == 0)
            return [];

        var result = new List<LyricLine>(parsed.Count);
        foreach (var entry in parsed.OrderBy(p => p.Time))
        {
            var time = Math.Max(0, entry.Time + offsetMs);

            // 同一时刻的两行（原词 + 翻译）合成一行，否则高亮会在两行之间来回跳。
            if (result.Count > 0 && Math.Abs(result[^1].TimeMs - time) < 1)
                result[^1] = new LyricLine(time, result[^1].Text + " / " + entry.Text);
            else
                result.Add(new LyricLine(time, entry.Text));
        }

        return result;
    }

    /// <summary>认 [mm:ss]、[mm:ss.xx]、[mm:ss:xx] 三种写法。</summary>
    private static bool TryParseTimestamp(string tag, out double ms)
    {
        ms = 0;

        var colon = tag.IndexOf(':');
        if (colon <= 0)
            return false;

        if (!int.TryParse(tag[..colon], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes))
            return false;

        var tail = tag[(colon + 1)..].Replace(':', '.');
        if (!double.TryParse(tail, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
            return false;

        ms = minutes * 60_000.0 + seconds * 1000.0;
        return true;
    }
}
