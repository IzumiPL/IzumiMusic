using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IzumiMusic.Models;
using IzumiMusic.Messaging;
using IzumiMusic.Services;
using IzumiMusic.Services.QQMusic;

namespace IzumiMusic.ViewModels;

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

    /// <summary>桌面歌词的主行。没有歌词时退回歌名，窗口不至于空着。</summary>
    public string CurrentLyricText => HasCurrentLyric ? Lyrics[CurrentLyricIndex].Text : NowPlayingTitle;

    public string NextLyricText => HasCurrentLyric && CurrentLyricIndex + 1 < Lyrics.Count
        ? Lyrics[CurrentLyricIndex + 1].Text
        : "";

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
            var lrc = await QQMusicClient.GetLyricAsync(track);
            if (generation != _playGeneration)
                return;

            var lines = LyricsParser.Parse(lrc);
            foreach (var line in lines)
                Lyrics.Add(line);

            OnPropertyChanged(nameof(HasLyrics));
            OnPropertyChanged(nameof(ShowNoLyricsHint));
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

        // 视图不再绑 CurrentLyricIndex（它拿不到外壳），当前行只能靠这条消息推过去。
        AppMessage.Send(new LyricsLineChangedMessage(index, Lyrics.Count));
    }
}
