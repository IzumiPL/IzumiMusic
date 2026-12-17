using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lunote.Messaging;
using Lunote.Models;
using Lunote.Services;
using Lunote.Services.QQMusic;

namespace Lunote.ViewModels;

/// <summary>
/// 歌词：一份逐行时间轴 + 当前行号。
///
/// 歌词页和桌面歌词都是它的只读视图，所以解析、定位只在这里做一次；
/// 当前行由播放进度推出来（<see cref="UpdateLyricIndex"/>），
/// 不额外起计时器，暂停时进度不动，歌词也就停在原地。
/// </summary>
public partial class MainViewModel
{
    public ObservableCollection<LyricLine> Lyrics { get; } = [];

    /// <summary>当前唱到的行；-1 表示前奏 / 还没开始。</summary>
    [ObservableProperty]
    public partial int CurrentLyricIndex { get; set; } = -1;

    public bool HasLyrics => Lyrics.Count > 0;

    /// <summary>
    /// 「在播，但没歌词」。歌词页用它决定要不要显示那句说明——
    /// 没在播的时候另有「选一首歌开始」的提示，两者不能同时出现。
    /// </summary>
    public bool ShowNoLyricsHint => HasNowPlaying && !HasLyrics;

    public bool HasCurrentLyric => CurrentLyricIndex >= 0 && CurrentLyricIndex < Lyrics.Count;

    /// <summary>桌面歌词的主行 (播放岛也读这一条). 只显示原文, 译文不上播放岛.</summary>
    public string CurrentLyricText => HasCurrentLyric ? Lyrics[CurrentLyricIndex].Text : NowPlayingTitle;

    public string NextLyricText => HasCurrentLyric && CurrentLyricIndex + 1 < Lyrics.Count
        ? Lyrics[CurrentLyricIndex + 1].Text
        : "";

    /// <summary>
    /// 桌面歌词第二行. 两行模式下: 开了译文且当前句有译文就显示译文;
    /// 当前句没有译文 (前奏 / 占位行 / 中文歌) 则退回下一句原文.
    /// 单行模式下窗口直接隐藏第二行, 这里不用另判.
    /// </summary>
    public string DesktopLyricsSecondText =>
        ShowLyricTranslation && HasCurrentLyric && Lyrics[CurrentLyricIndex] is { HasTranslation: true } line
            ? line.Translation
            : NextLyricText;

    // ---------------------------------------------------------------- 译文开关

    /// <summary>
    /// 是否显示译文 (播放条上的 '译'). 读写配置, 歌词页与桌面歌词共用这一份;
    /// 切换后立刻重算每行的显示标记并通知歌词页重排 / 重新居中.
    /// </summary>
    public bool ShowLyricTranslation
    {
        get => AppSettings.Current.ShowLyricTranslation;
        set
        {
            if (ShowLyricTranslation == value)
                return;

            AppSettings.Current.ShowLyricTranslation = value;
            AppSettings.Current.Save();

            OnPropertyChanged();
            ApplyTranslationVisibility();
            OnPropertyChanged(nameof(DesktopLyricsSecondText));

            // 歌词行高度变了 (译文行出现 / 收起), 让歌词页按新布局重新滚到当前行.
            AppMessage.Send(new LyricsLineChangedMessage(CurrentLyricIndex, Lyrics.Count));
        }
    }

    [RelayCommand]
    private void ToggleLyricTranslation() => ShowLyricTranslation = !ShowLyricTranslation;

    /// <summary>按全局开关 + 每句有没有译文, 算好歌词页译文行是否可见.</summary>
    private void ApplyTranslationVisibility()
    {
        var show = ShowLyricTranslation;
        foreach (var line in Lyrics)
            line.IsTranslationVisible = show && line.HasTranslation;
    }

    // ---------------------------------------------------------------- 窗口开关

    /// <summary>
    /// 歌词页是否弹出（播放条左侧封面点开，从底部滑上来）。
    /// 它不参与页面导航，NavKey 也不会跟着变——歌词是覆盖在当前页面上的。
    /// </summary>
    [ObservableProperty]
    public partial bool IsLyricsOpen { get; set; }

    partial void OnIsLyricsOpenChanged(bool value)
        => AppMessage.Send(new LyricsOverlayRequestMessage(value));

    /// <summary>桌面歌词窗口是否显示。真正的窗口由主窗口代码后置开关。</summary>
    [ObservableProperty]
    public partial bool IsDesktopLyricsOpen { get; set; }

    partial void OnIsDesktopLyricsOpenChanged(bool value)
        => AppMessage.Send(new DesktopLyricsVisibilityMessage(value));

    partial void OnLyricsCoverChanged(Bitmap? value) => PublishPlayback();

    // ---------------------------------------------------------------- 桌面歌词外观

    /// <summary>
    /// 桌面歌词是否显示两行（当前句 + 下一句）。
    ///
    /// 这两个外观设置放在外壳上而不是设置页里：桌面歌词窗口绑的是外壳这一份，
    /// 设置页改的是同一份，改完窗口立刻重排，不需要事件通知来回传。
    /// </summary>
    public bool IsDesktopLyricsTwoLine
    {
        get => AppSettings.Current.DesktopLyricsLines > 1;
        set
        {
            if (IsDesktopLyricsTwoLine == value)
                return;

            AppSettings.Current.DesktopLyricsLines = value ? 2 : 1;
            AppSettings.Current.Save();

            OnPropertyChanged();
        }
    }

    /// <summary>桌面歌词主行字号。限制在一个不至于糊成一片、也不至于占满屏幕的范围里。</summary>
    public double DesktopLyricsFontSize
    {
        get => AppSettings.Current.DesktopLyricsFontSize;
        set
        {
            var size = Math.Clamp(value, 16, 64);
            if (Math.Abs(size - DesktopLyricsFontSize) < 0.01)
                return;

            AppSettings.Current.DesktopLyricsFontSize = size;
            AppSettings.Current.Save();

            OnPropertyChanged();
        }
    }

    /// <summary>桌面歌词字体，空串表示跟随系统。</summary>
    public string DesktopLyricsFont
    {
        get => AppSettings.Current.DesktopLyricsFont;
        set
        {
            if (DesktopLyricsFont == value)
                return;

            AppSettings.Current.DesktopLyricsFont = value ?? "";
            AppSettings.Current.Save();

            OnPropertyChanged();
            OnPropertyChanged(nameof(DesktopLyricsFontFamily));
        }
    }

    public FontFamily? DesktopLyricsFontFamily =>
        string.IsNullOrWhiteSpace(DesktopLyricsFont) ? null : new FontFamily(DesktopLyricsFont);

    [RelayCommand]
    private void ToggleLyrics() => IsLyricsOpen = !IsLyricsOpen;

    [RelayCommand]
    private void CloseLyrics() => IsLyricsOpen = false;

    [RelayCommand]
    private void ToggleDesktopLyrics()
    {
        IsDesktopLyricsOpen = !IsDesktopLyricsOpen;
        InfoBarService.Info(IsDesktopLyricsOpen ? "桌面歌词：开" : "桌面歌词：关");

        AppSettings.Current.DesktopLyricsIsVisible = IsDesktopLyricsOpen;
        AppSettings.Current.Save();
    }

    // ---------------------------------------------------------------- 载入

    /// <summary>
    /// 换歌后重新取歌词。<paramref name="generation"/> 是播放代号：
    /// 快速连点时迟到的回包不能盖到新歌上。
    /// </summary>
    private async Task LoadLyricsAsync(Track track, int generation)
    {
        ResetLyrics();

        try
        {
            var content = await QQMusicClient.GetLyricsAsync(track);
            if (generation != _playGeneration)
                return;

            var lines = LyricsParser.Parse(content?.Lyric, content?.Translation);
            foreach (var line in lines)
            {
                line.IsTranslationVisible = ShowLyricTranslation && line.HasTranslation;
                Lyrics.Add(line);
            }

            OnPropertyChanged(nameof(HasLyrics));
            OnPropertyChanged(nameof(ShowNoLyricsHint));
            OnPropertyChanged(nameof(DesktopLyricsSecondText));
            AppMessage.Send(new LyricsLineChangedMessage(-1, Lyrics.Count));
            UpdateLyricIndex(_session?.PositionMs ?? 0);
        }
        catch (Exception)
        {
            // 歌词是锦上添花：取不到就留空，播放本身不受影响。
        }
    }

    private void ResetLyrics()
    {
        foreach (var line in Lyrics)
            line.IsCurrent = false;

        Lyrics.Clear();
        CurrentLyricIndex = -1;
        OnPropertyChanged(nameof(HasLyrics));
        OnPropertyChanged(nameof(ShowNoLyricsHint));
        OnPropertyChanged(nameof(HasCurrentLyric));
        OnPropertyChanged(nameof(CurrentLyricText));
        OnPropertyChanged(nameof(NextLyricText));
        OnPropertyChanged(nameof(DesktopLyricsSecondText));
        AppMessage.Send(new LyricsLineChangedMessage(-1, 0));
    }

    /// <summary>按播放位置找到该唱的那一行。Tick 每 200ms 调一次。</summary>
    private void UpdateLyricIndex(double positionMs)
    {
        if (Lyrics.Count == 0)
            return;

        var index = -1;
        for (var i = 0; i < Lyrics.Count; i++)
        {
            // 提前 120ms 亮起来，跟人的听感对齐，不会觉得字幕慢半拍。
            if (Lyrics[i].TimeMs <= positionMs + 120)
                index = i;
            else
                break;
        }

        if (index == CurrentLyricIndex)
            return;

        if (HasCurrentLyric)
            Lyrics[CurrentLyricIndex].IsCurrent = false;

        CurrentLyricIndex = index;

        if (HasCurrentLyric)
            Lyrics[index].IsCurrent = true;

        OnPropertyChanged(nameof(HasCurrentLyric));
        OnPropertyChanged(nameof(CurrentLyricText));
        OnPropertyChanged(nameof(NextLyricText));
        OnPropertyChanged(nameof(DesktopLyricsSecondText));

        // 视图不再绑 CurrentLyricIndex（它拿不到外壳），当前行只能靠这条消息推过去。
        AppMessage.Send(new LyricsLineChangedMessage(index, Lyrics.Count));
    }
}
