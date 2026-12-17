using System;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using IzumiUI.Styling;
using Lunote.Messaging;

namespace Lunote.Views.Controls;

/// <summary>
/// 播放页歌词视图。
///
/// 滚动交给 ScrollViewer：鼠标滚轮、触摸都能正常用。
/// 「当前行居中」不靠平移整列，而是直接滚到目标偏移——
/// 上下各垫半个视口的空白，首尾两行才都能落到中间。
///
/// 用户自己滚过之后，视图暂停跟随；几秒没有操作再回到当前行。
/// 否则要么一直被自动滚动抢回去，要么翻到前面就再也回不来。
/// </summary>
public partial class LyricsView : UserControl
{
    /// <summary>一行占的高度。XAML 里 TextBlock 的 Height 必须和它一致。</summary>
    private const double LineHeight = 52;

    /// <summary>程序性滚动之后多久内不把 Offset 变化当作用户操作（过渡本身也会改 Offset）。</summary>
    private const int ProgrammaticWindowMs = 520;

    /// <summary>用户滚过之后隔多久回到当前行。</summary>
    private static readonly TimeSpan ResumeDelay = TimeSpan.FromSeconds(3);

    private readonly DispatcherTimer _resumeTimer;

    /// <summary>当前唱到第几行、一共几行。由歌词消息推送，控件不读 ViewModel 的集合。</summary>
    private int _lyricCount;

    private int _currentIndex = -1;

    /// <summary>用户最近动过滚动条，暂时不要抢。</summary>
    private bool _follow = true;

    private DateTime _programmaticUntil;

    public LyricsView()
    {
        InitializeComponent();

        AppMessage.Handle<LyricsLineChangedMessage>(this, message =>
        {
            var firstBatch = _lyricCount != message.Count;
            _lyricCount = message.Count;
            _currentIndex = message.Index;

            // 歌词是一次性灌进来的，布局要下一帧才算出完整高度；
            // 逐行推进则直接滑过去，带一点过渡。
            Dispatcher.UIThread.Post(
                () =>
                {
                    UpdatePaddings();
                    ScrollToCurrent(animate: !firstBatch && message.Index >= 0);
                },
                DispatcherPriority.Loaded);
        });

        // 滚到当前行时带一点过渡，切行是滑过去而不是跳过去。
        LyricScroll.Transitions = new Transitions
        {
            new VectorTransition
            {
                Property = ScrollViewer.OffsetProperty,
                Duration = TimeSpan.FromMilliseconds(420),
                Easing = new CubicEaseOut(),
            },
        };

        _resumeTimer = new DispatcherTimer { Interval = ResumeDelay };
        _resumeTimer.Tick += (_, _) =>
        {
            _resumeTimer.Stop();
            _follow = true;
            ScrollToCurrent(animate: true);
        };

        LyricScroll.ScrollChanged += OnScrollChanged;
        LyricViewport.SizeChanged += (_, e) =>
        {
            UpdatePaddings(e.NewSize.Height);

            if (e.NewSize.Height < LineHeight * 2)
                return; // 控件还没真正量开（隐藏状态），等下一次

            // SizeChanged 来时 Bounds 还是旧值，目标偏移会算到上一档去；
            // 等布局跑完再定位一次。
            var viewport = e.NewSize.Height;
            Dispatcher.UIThread.Post(
                () => ScrollToCurrent(animate: false, viewport),
                DispatcherPriority.Loaded);
        };

        UpdateIdleBackground();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        IzumiTheme.Instance.PrimaryColorChanged += OnPrimaryColorChanged;
        UpdateIdleBackground();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        IzumiTheme.Instance.PrimaryColorChanged -= OnPrimaryColorChanged;
        _resumeTimer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>截图 / 自检用：把滚动状态打出来。</summary>
    public void DumpLayout()
    {
        var lines = LyricTrack.GetVisualDescendants().OfType<TextBlock>()
            .Count(t => t.Classes.Contains("lyricLine"));

        Console.WriteLine($"[lyric-layout] viewport={LyricViewport.Bounds.Height:F0} " +
                          $"extent={LyricScroll.Extent.Height:F0} offset={LyricScroll.Offset.Y:F0} " +
                          $"pad={LyricTopPad.Height:F0} lines={lines} idx={_currentIndex}");
    }

    /// <summary>
    /// 自检用：模拟用户把歌词滚到别处。
    /// 直接改 Offset 而不是合成滚轮事件——滚动位置是同一套状态，
    /// 关键是会不会被识别成「用户操作」并按时回到当前行。
    /// </summary>
    public void ScrollForCheck(double offset) => LyricScroll.Offset = new Vector(0, offset);

    // ---------------------------------------------------------------- 底色

    private void OnPrimaryColorChanged(object? sender, Color color) => UpdateIdleBackground();

    /// <summary>
    /// 没在播时的底色：当前主题色压暗，往下落到播放页统一的深底。
    /// 不直接用主题色原色——浅色主题里那会是一块亮底，白色歌词会糊在上面。
    /// </summary>
    private void UpdateIdleBackground()
    {
        var ink = Color.Parse("#FF101219");
        var primary = IzumiTheme.Instance.ActualPrimaryColor;

        IdleGradient.Background = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Mix(primary, ink, 0.52), 0),
                new GradientStop(Mix(primary, ink, 0.76), 0.52),
                new GradientStop(ink, 1),
            },
        };
    }

    private static Color Mix(Color a, Color b, double t)
        => Color.FromArgb(
            (byte)(a.A + (b.A - a.A) * t),
            (byte)(a.R + (b.R - a.R) * t),
            (byte)(a.G + (b.G - a.G) * t),
            (byte)(a.B + (b.B - a.B) * t));

    // ---------------------------------------------------------------- 定位

    /// <summary>
    /// 上下各垫半个视口再减半行：这样第 0 行居中时偏移正好是 0，
    /// 最后一行居中时也正好顶到 ScrollViewer 的最大偏移，首尾都不会卡住。
    /// </summary>
    private void UpdatePaddings(double viewportHeight = 0)
    {
        if (viewportHeight <= 0)
            viewportHeight = LyricViewport.Bounds.Height;

        var pad = Math.Max(0, viewportHeight / 2 - LineHeight / 2);
        LyricTopPad.Height = pad;
        LyricBottomPad.Height = pad;
    }

    private void ScrollToCurrent(bool animate, double viewportHeight = 0)
    {
        if (_lyricCount == 0)
        {
            SetOffset(0, animate: false);
            return;
        }

        var viewport = viewportHeight > 0 ? viewportHeight : LyricViewport.Bounds.Height;
        if (viewport < LineHeight * 2)
            return; // 还没量开，按小尺寸算出来的偏移会把歌词推到奇怪的位置

        var index = Math.Clamp(_currentIndex, 0, _lyricCount - 1);

        // 显示译文时每个歌词项多出一行译文, 行高不再一致;
        // 直接从容器量当前项的位置与高度, 居中才对得上.
        // 容器还没量出来 (刚填数据 / 隐藏状态) 时退回按固定行高估算.
        var top = index * LineHeight;
        var height = LineHeight;
        if (LyricTrack.ContainerFromIndex(index) is { } container && container.Bounds.Height > 0)
        {
            top = container.TranslatePoint(new Point(0, 0), LyricTrack)?.Y ?? container.Bounds.Top;
            height = container.Bounds.Height;
        }

        // 内容坐标里, 第 i 项的顶部在 '顶部垫高 + top' 处;
        // 减去半个视口就是要滚到的偏移 (顶部垫高恰好是 视口/2 - 半行高,
        // 没有译文时最终等于 i*行高, 首行居中时偏移正好是 0).
        var topPad = LyricTopPad.Height;
        var target = Math.Max(0, topPad + top + height / 2 - viewport / 2);

        SetOffset(target, animate);
    }

    private void SetOffset(double y, bool animate)
    {
        if (Math.Abs(LyricScroll.Offset.Y - y) < 0.5)
            return;

        _programmaticUntil = DateTime.UtcNow.AddMilliseconds(animate ? ProgrammaticWindowMs : 80);

        if (animate)
        {
            LyricScroll.Offset = new Vector(0, y);
            return;
        }

        // 首次定位 / 窗口尺寸变化：直接跳过去。带过渡会让歌词从顶上滑下来，很怪。
        var transitions = LyricScroll.Transitions;
        LyricScroll.Transitions = null;
        LyricScroll.Offset = new Vector(0, y);
        LyricScroll.Transitions = transitions;
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        // 自己滚的（含过渡动画）不算用户操作。
        if (DateTime.UtcNow < _programmaticUntil)
            return;

        // 只有视口 / 内容变化时 OffsetDelta 是 0，那种不该打断跟随。
        if (e.OffsetDelta == default)
            return;

        if (!_follow)
        {
            // 已经在暂停状态：重新计时，别让用户滚到一半就被拽回去。
            _resumeTimer.Stop();
            _resumeTimer.Start();
            return;
        }

        _follow = false;
        _resumeTimer.Start();
    }

    private void OnLyricLineFontSizeChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextBlock.FontSizeProperty)
        {
            if (sender is TextBlock tb)
            {
                Console.WriteLine($"fs: {tb.FontSize}, height: {tb.Height}");
                // tb.Height = tb.FontSize + (tb.FontSize >= 16 ? 36 : 18);
                Console.WriteLine($"new-height: {tb.Height}");
            }
        }
    }

    /// <summary>译文行跟着译文资源字号走: 字号变了行高也得跟着改, 不然大字号会被裁掉.</summary>
    private void OnLyricTranslationFontSizeChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextBlock.FontSizeProperty && sender is TextBlock tb)
            tb.Height = Math.Max(20, tb.FontSize + 12);
    }
}
