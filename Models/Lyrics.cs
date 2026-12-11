using CommunityToolkit.Mvvm.ComponentModel;

namespace IzumiMusic.Models;

/// <summary>
/// 一行歌词。时间点是绝对毫秒，界面只关心「现在唱到哪一行」。
///
/// 做成 ObservableObject 是因为界面靠 <see cref="IsCurrent"/> 切高亮样式：
/// 逐行改属性比整份列表重刷省事，滚动动画也不会被打断。
/// </summary>
public sealed partial class LyricLine(double timeMs, string text) : ObservableObject
{
    public double TimeMs { get; } = timeMs;

    public string Text { get; } = text;

    [ObservableProperty]
    public partial bool IsCurrent { get; set; }
}
