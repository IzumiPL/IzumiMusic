using CommunityToolkit.Mvvm.ComponentModel;

namespace Lunote.Models;

/// <summary>
/// 一行歌词。时间点是绝对毫秒，界面只关心「现在唱到哪一行」。
///
/// 做成 ObservableObject 是因为界面靠 <see cref="IsCurrent"/> 切高亮样式：
/// 逐行改属性比整份列表重刷省事，滚动动画也不会被打断。
/// </summary>
public sealed partial class LyricLine(double timeMs, string text, string translation = "") : ObservableObject
{
    public double TimeMs { get; } = timeMs;

    public string Text { get; } = text;

    /// <summary>中文译文; 空串表示这句没有译文 (中文歌, 纯音乐或 `//` 占位).</summary>
    public string Translation { get; } = translation;

    public bool HasTranslation => Translation.Length > 0;

    [ObservableProperty]
    public partial bool IsCurrent { get; set; }

    /// <summary>
    /// 歌词页里这句下面要不要画出译文行.
    /// 由外壳按全局开关统一算好再塞进来, 视图只绑这一个布尔, 不自己判断开关.
    /// </summary>
    [ObservableProperty]
    public partial bool IsTranslationVisible { get; set; }
}
