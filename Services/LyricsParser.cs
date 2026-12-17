using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Lunote.Models;

namespace Lunote.Services;

/// <summary>
/// LRC 解析。QQ 音乐回的歌词是标准 LRC，但结构上比规范松散：
/// 一行可能带多个时间标签（副歌重复用同一句），也可能先来一串 [ti:]/[ar:] 元数据，
/// 还有 [offset:±ms] 用来整体校准。这里按「能认的都认，认不出就跳过」处理。
///
/// 译文是另一份时间轴相同的 LRC, 按时间戳挂回对应行; 中文歌词即使带了译文也不显示.
/// </summary>
public static class LyricsParser
{
    /// <summary>译文与原文时间戳允许的对齐误差 (毫秒). 两边都是同一套时间, 留一点浮点余量.</summary>
    private const double TranslationToleranceMs = 50;

    /// <summary>把整份 LRC 拆成按时间排好的行; 解析不出任何一行时返回空列表.</summary>
    public static IReadOnlyList<LyricLine> Parse(string? lrc) => Parse(lrc, translation: null);

    /// <summary>
    /// 把原文 LRC 与译文 LRC 合成时间轴. 译文只在原文不是中文且该句确有译文时挂上,
    /// 占位符 (<c>//</c>) 和版权说明行会被丢掉.
    /// </summary>
    public static IReadOnlyList<LyricLine> Parse(string? lrc, string? translation)
    {
        var entries = ParseEntries(lrc, isTranslation: false);
        if (entries.Count == 0)
            return [];

        // 中文歌词不需要翻译: 即使接口给了译文 (例如混了少量英文的国语歌) 也不挂,
        // 判断放在解析层, 界面拿到的数据就只有 '该不该显示译文' 这一种答案.
        if (string.IsNullOrWhiteSpace(translation) || IsChineseLyrics(entries))
            return entries.Select(entry => new LyricLine(entry.Time, entry.Text)).ToList();

        var translated = ParseEntries(translation, isTranslation: true);
        if (translated.Count == 0)
            return entries.Select(entry => new LyricLine(entry.Time, entry.Text)).ToList();

        var result = new List<LyricLine>(entries.Count);
        var cursor = 0;
        foreach (var entry in entries)
        {
            while (cursor < translated.Count && translated[cursor].Time < entry.Time - TranslationToleranceMs)
                cursor++;

            var text = cursor < translated.Count &&
                       Math.Abs(translated[cursor].Time - entry.Time) <= TranslationToleranceMs
                ? translated[cursor].Text
                : "";

            result.Add(new LyricLine(entry.Time, entry.Text, text));
        }

        return result;
    }

    private static List<(double Time, string Text)> ParseEntries(string? lrc, bool isTranslation)
    {
        var parsed = new List<(double Time, string Text)>();
        if (string.IsNullOrWhiteSpace(lrc))
            return parsed;

        var offsetMs = 0.0;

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

                // ti / ar / al / by / kana 之类的元数据标签: 剥掉就行, 不需要值.
            }

            var text = rest.Trim();
            if (times.Count == 0 || text.Length == 0)
                continue;

            if (isTranslation && IsTranslationNoise(text))
                continue;

            foreach (var time in times)
                parsed.Add((time, text));
        }

        if (parsed.Count == 0)
            return parsed;

        var result = new List<(double Time, string Text)>(parsed.Count);
        foreach (var entry in parsed.OrderBy(p => p.Time))
        {
            var time = Math.Max(0, entry.Time + offsetMs);

            // 同一时刻的两行 (原词 + 翻译) 合成一行, 否则高亮会在两行之间来回跳.
            if (result.Count > 0 && Math.Abs(result[^1].Time - time) < 1)
                result[^1] = (result[^1].Time,
                    isTranslation ? result[^1].Text + " " + entry.Text : result[^1].Text + " / " + entry.Text);
            else
                result.Add((time, entry.Text));
        }

        return result;
    }

    /// <summary>
    /// 译文里这些行不是歌词: <c>//</c> 是 '这句没有翻译' 的占位符,
    /// 版权声明 (TME / 文曲大模型) 只出现在开头, 挂到歌词上会跟着高亮很怪.
    /// </summary>
    private static bool IsTranslationNoise(string text) =>
        text == "//" ||
        text.Contains("本翻译作品", StringComparison.Ordinal) ||
        text.Contains("以下歌词翻译", StringComparison.Ordinal) ||
        text.Contains("歌词翻译由", StringComparison.Ordinal) ||
        text.StartsWith("翻译：", StringComparison.Ordinal) ||
        text.StartsWith("翻译:", StringComparison.Ordinal);

    /// <summary>
    /// 原文是不是中文歌. 只用来决定 '要不要挂译文':
    /// 出现假名 / 谚文一定是日韩歌; 否则看汉字与拉丁字母谁多 --
    /// 中文歌里夹几句英文仍算中文, 英文歌开头的 '词:xxx' 中文署名不会把整首误判成中文.
    /// </summary>
    private static bool IsChineseLyrics(List<(double Time, string Text)> entries)
    {
        var han = 0;
        var kana = 0;
        var hangul = 0;
        var latin = 0;

        foreach (var entry in entries)
        {
            foreach (var rune in entry.Text.EnumerateRunes())
            {
                var value = rune.Value;
                if (value is >= 0x3040 and <= 0x30FF or >= 0xFF66 and <= 0xFF9F)
                    kana++;
                else if (value is >= 0xAC00 and <= 0xD7A3 or >= 0x1100 and <= 0x11FF or >= 0x3130 and <= 0x318F)
                    hangul++;
                else if (value is >= 0x4E00 and <= 0x9FFF)
                    han++;
                else if (value is >= 0x0041 and <= 0x005A or >= 0x0061 and <= 0x007A or >= 0x00C0 and <= 0x024F)
                    latin++;
            }
        }

        if (kana > 0 || hangul > 0)
            return false;

        return han >= latin;
    }

    /// <summary>认 [mm:ss], [mm:ss.xx], [mm:ss:xx] 三种写法.</summary>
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
