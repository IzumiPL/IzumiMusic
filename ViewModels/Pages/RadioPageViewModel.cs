using System.ComponentModel;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.Input;
using IzumiMusic.Models;
using IzumiUI.Icons;

namespace IzumiMusic.ViewModels.Pages;

/// <summary>
/// 电台：一屏一张「正在放」的大卡，队列只活在播放列表抽屉里。
///
/// 原来这一页铺的是种子歌列表——用户其实不看那张表，只是想知道「现在放什么、下一首」。
/// 现在照 QQ 音乐 / Lilt 的做法收成一张卡：封面 + 曲名 + 歌手 + 播放 / 下一首，
/// 想翻队列就点「播放列表」，右侧抽屉里那份才是完整队列。
///
/// 页面自己不发请求：开台之后由外壳按批（一次 10 首）往队列里补，
/// 卡片只是外壳播放状态的投影，所以这里没有 LoadAsync 的网络分支。
/// </summary>
public sealed partial class RadioPageViewModel : PageViewModel
{
    public RadioPageViewModel(MainViewModel shell) : base(shell)
    {
    }

    public override MusicPage Kind => MusicPage.Radio;

    public override string Title => "电台";

    public override string Subtitle => "按你的口味连着放";

    /// <summary>这一页没有曲目表，空状态交给卡片自己说，别让「这里还没有内容」压在卡片上。</summary>
    public override bool IsEmptyVisible => false;

    // ---------------------------------------------------------------- 卡片

    /// <summary>
    /// 卡片要不要显示「正在放的这一首」。
    ///
    /// 光看 <see cref="MainViewModel.CurrentTrack"/> 不够：用户可能在听别的歌单，
    /// 这时电台并没有开，卡片该是「开始收听」的样子，而不是把别人正在放的歌挂上电台的名。
    /// </summary>
    public bool OnAir => Shell.IsRadioMode && Shell.CurrentTrack is not null;

    public string TrackTitle => OnAir ? Shell.CurrentTrack!.Title : "听见更多好音乐";

    public string TrackArtist => OnAir
        ? Shell.CurrentTrack!.Artist
        : "根据你的口味，一首接一首，不停推荐";

    /// <summary>
    /// 大封面直接用歌词页那份（按 720 解码）。
    /// 播放条那份只有 108px，铺到 240 的卡片上会糊；再单独解一张纯属浪费内存。
    /// </summary>
    public Bitmap? Cover => OnAir ? Shell.LyricsCover : null;

    public bool HasCover => Cover is not null;

    /// <summary>
    /// 这张卡自己是不是在放。
    ///
    /// 不能直接返回 <see cref="MainViewModel.IsPlaying"/>：那是外壳的全局状态，
    /// 用户在听别的歌单时它也是 true，于是电台还没开台、卡片上却挂着暂停图标
    /// （点下去其实是「开始收听」，图标和行为对不上）。电台没开台一律当停着。
    /// </summary>
    public bool IsPlaying => OnAir && Shell.IsPlaying;

    /// <summary>主按钮上的图标：在放就是暂停，停着就是播放。</summary>
    public Geometry PlayGlyph => IsPlaying ? IzumiIcon.Pause : IzumiIcon.Play;

    public string PlayTip => !Shell.IsRadioMode ? "开始收听" : IsPlaying ? "暂停" : "继续播放";

    /// <summary>主按钮文案：没开台是「开始收听」，开着就是播放 / 暂停。</summary>
    public string PrimaryText => PlayTip;

    /// <summary>卡片下面那行小字：报队列长度，顺便说明歌是边听边取的。</summary>
    public string StatusLine => Shell.IsRadioMode
        ? $"队列 {Shell.QueueItems.Count} 首 · 听完自动接着补"
        : "先取一小批开播，听到快没了自动续";

    /// <summary>没在放电台的时候，「下一首」和收藏都没有意义，藏掉。</summary>
    public bool HasTrack => OnAir;

    // ---------------------------------------------------------------- 动作

    /// <summary>
    /// 主按钮：没开台就取第一批开播；已经开着就是播放 / 暂停。
    /// 分成两件事是因为「开始收听」不能当成暂停——队列还是空的，暂停什么都没得放。
    /// </summary>
    [RelayCommand]
    private Task PrimaryAsync()
    {
        if (!Shell.IsRadioMode || Shell.CurrentTrack is null)
            return Shell.StartRadioAsync();

        Shell.TogglePlayCommand.Execute(null);
        return Task.CompletedTask;
    }

    /// <summary>「换一批」：重新调频。队列整个换掉，从新的第一批开始放。</summary>
    [RelayCommand]
    private Task ShuffleAsync() => Shell.StartRadioAsync();

    public IAsyncRelayCommand NextCommand => Shell.NextTrackCommand;

    // ---------------------------------------------------------------- 加载

    public override Task LoadAsync(bool force = false)
    {
        // 不发请求：真正取歌是点了「开始收听」之后按批取的。
        // 这里只标记一次，切回来不重复做无意义的事。
        MarkLoaded();
        return Task.CompletedTask;
    }

    /// <summary>卡片是外壳播放状态的投影，外壳一动就把整组派生属性重新算一遍。</summary>
    protected override void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        base.OnShellPropertyChanged(sender, e);

        switch (e.PropertyName)
        {
            case nameof(MainViewModel.IsRadioMode):
            case nameof(MainViewModel.CurrentTrack):
            case nameof(MainViewModel.IsPlaying):
            case nameof(MainViewModel.LyricsCover):
            case nameof(MainViewModel.HasQueue):
                RaiseCard();
                break;
        }
    }

    private void RaiseCard()
    {
        OnPropertyChanged(nameof(OnAir));
        OnPropertyChanged(nameof(TrackTitle));
        OnPropertyChanged(nameof(TrackArtist));
        OnPropertyChanged(nameof(Cover));
        OnPropertyChanged(nameof(HasCover));
        OnPropertyChanged(nameof(IsPlaying));
        OnPropertyChanged(nameof(PlayGlyph));
        OnPropertyChanged(nameof(PlayTip));
        OnPropertyChanged(nameof(PrimaryText));
        OnPropertyChanged(nameof(StatusLine));
        OnPropertyChanged(nameof(HasTrack));
    }
}
