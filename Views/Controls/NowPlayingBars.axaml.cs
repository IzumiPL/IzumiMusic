using Avalonia.Controls;

namespace IzumiMusic.Views.Controls;

/// <summary>
/// 曲目行首的「正在放」指示：三根小条，在放时跳动、暂停时冻住。
/// 曲目表和播放列表抽屉共用，绑定的 DataContext 是 <see cref="Models.TrackRow"/>。
/// </summary>
public partial class NowPlayingBars : UserControl
{
    public NowPlayingBars() => InitializeComponent();
}
