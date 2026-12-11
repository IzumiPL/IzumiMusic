using System;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace IzumiMusic.Views.Controls;

/// <summary>
/// 可点击 / 可拖动的播放进度条。
///
/// 为什么不用 <c>ProgressBar</c> + 一个透明按钮：ProgressBar 本身不接受点击，
/// 自己算 X 坐标又得依赖模板里的轨道宽度，改主题就错位。这里直接画：
/// 轨道、已播部分、悬停时浮出的滑块都是自己绘制的，命中区域就是这个控件的矩形，
/// 点哪儿都能算出比例，不依赖模板。
///
/// 值只读（由播放进度推），拖动期间用本地预览值盖住它，
/// 松手时把比例交给 <see cref="SeekCommand"/>，真正的定位在 ViewModel 里做。
/// </summary>
public sealed class SeekBar : Control
{
    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<SeekBar, double>(nameof(Value));

    public static readonly StyledProperty<IBrush?> FillBrushProperty =
        AvaloniaProperty.Register<SeekBar, IBrush?>(nameof(FillBrush));

    public static readonly StyledProperty<IBrush?> TrackBrushProperty =
        AvaloniaProperty.Register<SeekBar, IBrush?>(nameof(TrackBrush));

    public static readonly StyledProperty<ICommand?> SeekCommandProperty =
        AvaloniaProperty.Register<SeekBar, ICommand?>(nameof(SeekCommand));

    /// <summary>0..1，播放进度。</summary>
    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    /// <summary>已播部分的颜色，一般给强调色。</summary>
    public IBrush? FillBrush
    {
        get => GetValue(FillBrushProperty);
        set => SetValue(FillBrushProperty, value);
    }

    /// <summary>未播部分的颜色。</summary>
    public IBrush? TrackBrush
    {
        get => GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    /// <summary>松手时以「比例 0..1」为参数执行。</summary>
    public ICommand? SeekCommand
    {
        get => GetValue(SeekCommandProperty);
        set => SetValue(SeekCommandProperty, value);
    }

    private bool _dragging;
    private double? _preview;

    static SeekBar()
    {
        AffectsRender<SeekBar>(ValueProperty, FillBrushProperty, TrackBrushProperty);
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0)
            return;

        var active = IsPointerOver || _dragging;
        var trackHeight = active ? 5.0 : 3.0;
        var radius = trackHeight / 2;
        var top = (height - trackHeight) / 2;

        context.DrawRectangle(
            TrackBrush, null, new Rect(0, top, width, trackHeight), radius, radius);

        var fraction = Math.Clamp(_preview ?? Value, 0, 1);
        var filled = width * fraction;

        if (filled > 0)
        {
            context.DrawRectangle(
                FillBrush, null, new Rect(0, top, filled, trackHeight), radius, radius);
        }

        // 滑块只在悬停 / 拖动时浮出来：平时是一条细线，不抢视线。
        if (active && FillBrush is { } thumbBrush)
        {
            var x = Math.Clamp(filled, 5.0, width - 5.0);
            context.DrawEllipse(thumbBrush, null, new Point(x, height / 2), 5.5, 5.5);
            context.DrawEllipse(Brushes.White, null, new Point(x, height / 2), 2.0, 2.0);
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        _dragging = true;
        _preview = FractionAt(e.GetPosition(this).X);
        e.Pointer.Capture(this);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        if (!_dragging)
            return;

        _preview = FractionAt(e.GetPosition(this).X);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);

        if (!_dragging)
            return;

        var fraction = FractionAt(e.GetPosition(this).X);
        _dragging = false;
        _preview = null;
        e.Pointer.Capture(null);
        InvalidateVisual();

        if (SeekCommand is { } command && command.CanExecute(fraction))
            command.Execute(fraction);

        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);

        // 拖到窗口外再松手也会走这里：把预览撤掉，回到真实进度。
        _dragging = false;
        _preview = null;
        InvalidateVisual();
    }

    private double FractionAt(double x) =>
        Bounds.Width <= 0 ? 0 : Math.Clamp(x / Bounds.Width, 0, 1);
}
