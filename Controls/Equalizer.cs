using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace IzumiMusic.Controls;

/// <summary>
/// 律动条: 几根竖条按各自的节奏上下跳, 用来表示 "正在响".
///
/// 和 Views/Controls/NowPlayingBars 的区别在实现方式: 那个是 XAML 里摆几个 Rectangle,
/// 高度动画挂在 Styles 的 eq1~eq3 上(一根一个类), 条数 / 高度 / 节奏都写死在样式里,
/// 想换一套就得再加几个类. 这里是自绘控件: 条数 / 高度 / 节奏都是属性,
/// 一个控件就能同时用在 14px 的行首和 40px 的大卡片上.
///
/// 动画不用 Avalonia 的 Animation: 那条路只能对属性逐帧插值, 每根条都要一条时间线,
/// 而且高度变化会触发父容器重新布局. 这里按帧算出一组高度直接画,
/// 不碰布局, 也不依赖样式表.
///
/// 暂停时不给动画, 而是画一组固定的高低(像被冻住), 不然按了暂停条还在跳,
/// 看着像没停下来.
/// </summary>
public class Equalizer : Control
{
    /// <summary>每根条的宽度. 和行首那套律动条保持一致(2.5), 两者并排时看不出差别.</summary>
    private const double BarWidth = 2.5;

    /// <summary>条与条之间的空隙.</summary>
    private const double BarSpacing = 1.5;

    /// <summary>自绘一帧的间隔. 30fps 足够, 再密就是白烧 CPU.</summary>
    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(33);

    /// <summary>冻结态的高低(按 0~1 的比例), 和原来那三根静止条的 5 / 9 / 4 对得上.</summary>
    private static readonly double[] FrozenLevels = [0.36, 0.66, 0.30, 0.54, 0.44, 0.72, 0.34, 0.60];

    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = new();

    /// <summary>已经跳了多少秒. 用墙钟而不是每帧累加, 掉帧也不会把节奏拖慢.</summary>
    private double _seconds;

    public static readonly StyledProperty<int> BarCountProperty =
        AvaloniaProperty.Register<Equalizer, int>(nameof(BarCount), 3);

    public static readonly StyledProperty<double> BarHeightProperty =
        AvaloniaProperty.Register<Equalizer, double>(nameof(BarHeight), 14);

    public static readonly StyledProperty<double> TempoProperty =
        AvaloniaProperty.Register<Equalizer, double>(nameof(Tempo), 1);

    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<Equalizer, bool>(nameof(IsActive), true);

    public static readonly StyledProperty<IBrush?> BrushProperty =
        AvaloniaProperty.Register<Equalizer, IBrush?>(nameof(Brush));

    static Equalizer()
    {
        AffectsRender<Equalizer>(BarCountProperty, BarHeightProperty, BrushProperty, IsActiveProperty);
        AffectsMeasure<Equalizer>(BarCountProperty, BarHeightProperty);
    }

    public Equalizer()
    {
        _timer = new DispatcherTimer(FrameInterval, DispatcherPriority.Render, (_, _) => OnFrame());
    }

    /// <summary>画几根. 1~64 之外的值按边界夹住, 写 0 或 999 都不会把布局撑爆.</summary>
    public int BarCount
    {
        get => GetValue(BarCountProperty);
        set => SetValue(BarCountProperty, value);
    }

    /// <summary>最高那根的高度, 也是控件的期望高度.</summary>
    public double BarHeight
    {
        get => GetValue(BarHeightProperty);
        set => SetValue(BarHeightProperty, value);
    }

    /// <summary>
    /// 节奏倍率: 1 是原始速度, 2 快一倍, 0.5 慢一倍.
    /// 不同地方的律动条情绪不一样, 但只要改这一个数, 相位差和频率关系都还在.
    /// </summary>
    public double Tempo
    {
        get => GetValue(TempoProperty);
        set => SetValue(TempoProperty, value);
    }

    /// <summary>是否在跳. 绑播放状态: 暂停时停表并画冻结态.</summary>
    public bool IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    /// <summary>条的颜色. 不设就退回主题的 PrimaryBrush.</summary>
    public IBrush? Brush
    {
        get => GetValue(BrushProperty);
        set => SetValue(BrushProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var count = Math.Clamp(BarCount, 1, 64);
        var width = count * BarWidth + (count - 1) * BarSpacing;
        return new Size(width, Math.Max(2, BarHeight));
    }

    public override void Render(DrawingContext context)
    {
        var count = Math.Clamp(BarCount, 1, 64);
        var brush = ResolveBrush();
        if (brush is null || Bounds.Width <= 0 || Bounds.Height <= 0)
            return;

        // 控件被压得比 BarHeight 还矮时按实际高度画: 溢出去的条会被裁掉半截.
        var max = Math.Min(Math.Max(2, BarHeight), Bounds.Height);
        var total = count * BarWidth + (count - 1) * BarSpacing;
        var left = (Bounds.Width - total) / 2;
        var middle = Bounds.Height / 2;

        for (var i = 0; i < count; i++)
        {
            var level = IsActive ? LiveLevel(i, _seconds) : FrozenLevels[i % FrozenLevels.Length];
            var height = Math.Max(2, max * level);
            var x = left + i * (BarWidth + BarSpacing);

            context.DrawRectangle(
                brush,
                null,
                new RoundedRect(new Rect(x, middle - height / 2, BarWidth, height), BarWidth / 2));
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == IsActiveProperty)
            UpdateTimer();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        _clock.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>在跳就开表开定时器, 否则停掉并重画一次冻结态.</summary>
    private void UpdateTimer()
    {
        if (IsActive && VisualRoot is not null)
        {
            if (!_timer.IsEnabled)
            {
                _clock.Start();
                _timer.Start();
            }

            return;
        }

        _timer.Stop();
        _clock.Stop();
        _seconds = 0;
        InvalidateVisual();
    }

    private void OnFrame()
    {
        if (!IsActive)
        {
            UpdateTimer();
            return;
        }

        _seconds = _clock.Elapsed.TotalSeconds;
        InvalidateVisual();
    }

    /// <summary>
    /// 第 <paramref name="index"/> 根条此刻的高度比例.
    ///
    /// 每根条给不同的频率和相位, 再加一个倍频分量做细碎抖动:
    /// 全用同一个频率的话, 几根条会一起呼吸, 像一根粗条在缩放, 不像均衡器.
    /// </summary>
    private double LiveLevel(int index, double seconds)
    {
        var tempo = Math.Clamp(Tempo, 0.05, 8);
        var frequency = 1.10 + index * 0.37 % 1.70;
        var phase = index * 1.70;

        var slow = 0.5 + 0.5 * Math.Sin(seconds * tempo * frequency * Math.PI * 2 + phase);
        var fast = 0.5 + 0.5 * Math.Sin(seconds * tempo * frequency * 2.3 * Math.PI * 2 + phase * 1.9);

        // 留一点底高度(0.18): 全压到 2px 的那一帧看着像闪烁, 不像在跳.
        return 0.18 + 0.82 * (slow * 0.55 + fast * 0.45);
    }

    private IBrush? ResolveBrush()
    {
        if (Brush is { } brush)
            return brush;

        if (Application.Current?.TryGetResource("PrimaryBrush", null, out var value) == true &&
            value is IBrush fallback)
            return fallback;

        return Brushes.Gray;
    }
}
