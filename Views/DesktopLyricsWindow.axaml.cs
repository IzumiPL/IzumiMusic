using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using IzumiMusic.Services;
using IzumiMusic.ViewModels;

namespace IzumiMusic.Views;

public enum DesktopLyricsPosition
{
    Top,
    TopLeft,
    TopRight,
    Bottom,
    BottomLeft,
    BottomRight,
}

/// <summary>
/// 桌面歌词窗口。
///
/// 它是一个独立窗口（没有 owner）：最小化主窗口时不会被一起带走，
/// 只有主窗口真正关闭时由 MainWindow 主动关掉。
///
/// 尺寸跟着内容走（SizeToContent），所以「单行 / 双行」「字号」这些设置
/// 一改，窗口自己就会重排；第一次显示贴屏幕底部居中，之后记住用户拖到的位置。
/// </summary>
public partial class DesktopLyricsWindow : Window
{
    private bool _lockMoved;
    private bool _isClosed;

    private DesktopLyricsPosition _lyricsPosition = DesktopLyricsPosition.TopRight;

    public DesktopLyricsPosition LyricsPosition
    {
        get => _lyricsPosition;
        set
        {
            if (_lyricsPosition == value)
                return;

            _lyricsPosition = value;
            UpdateDesktopLyricsPosition();
        }
    }
    
    /// <summary>最后一次已知的窗口位置。关窗时落盘用，拖动过程中只在内存里更新。</summary>
    private PixelPoint? _lastPosition;

    public DesktopLyricsWindow()
    {
        InitializeComponent();

        // BeginMoveDrag 期间平台会连着挪窗口，PositionChanged 会来很多次；
        // 这里只记坐标，不写文件，等关窗时一次性存。
        PositionChanged += (_, _) => _lastPosition = Position;
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        RestorePosition();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _isClosed = true;

        // 关窗（点窗口上的关闭、主窗口退出、系统注销）都走这里，
        // 位置统一在「这一次显示结束」时保存，下次显示 RestorePosition 读回。
        // 没记录到有效位置就不写，免得把窗口还没摆好时的默认坐标存进配置。
        if (_lastPosition is not { } point)
            return;

        var settings = AppSettings.Current;
        if (settings.DesktopLyricsX == point.X && settings.DesktopLyricsY == point.Y)
            return;

        settings.DesktopLyricsX = point.X;
        settings.DesktopLyricsY = point.Y;
        settings.Save();
    }

    public void UpdateDesktopLyricsPosition()
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;

        if (screen is null)
            return;

        var width = Bounds.Width;
        var height = Bounds.Height;

        if (width <= 0 || height <= 0)
            return;

        var area = screen.WorkingArea;
        var scale = screen.Scaling > 0 ? screen.Scaling : 1;

        var widthPx = (int)Math.Ceiling(width * scale);
        var heightPx = (int)Math.Ceiling(height * scale);
        var marginPx = (int)Math.Ceiling(32 * scale);

        var centerX = area.X + (area.Width - widthPx) / 2;
        var leftX = area.X + marginPx;
        var rightX = area.X + area.Width - widthPx - marginPx;

        var topY = area.Y + marginPx;
        var bottomY = area.Y + area.Height - heightPx - marginPx;

        var pos = LyricsPosition switch
        {
            DesktopLyricsPosition.Top => new PixelPoint(centerX, topY),
            DesktopLyricsPosition.TopLeft => new PixelPoint(leftX, topY),
            DesktopLyricsPosition.TopRight => new PixelPoint(rightX, topY),
            DesktopLyricsPosition.Bottom => new PixelPoint(centerX, bottomY),
            DesktopLyricsPosition.BottomLeft => new PixelPoint(leftX, bottomY),
            DesktopLyricsPosition.BottomRight => new PixelPoint(rightX, bottomY),
            _ => new PixelPoint(centerX, bottomY)
        };

        Position = pos;

        Console.WriteLine(
            $"Position: {LyricsPosition}, " +
            $"X: {Position.X}, Y: {Position.Y}, " +
            $"Width: {widthPx}, Height: {heightPx}, " +
            $"Scale: {scale}");
    }

    /// <summary>落在当前屏幕工作区顶部居中</summary>
    public void PlaceTopCenter()
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null)
            return;

        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0)
            return;

        var area = screen.WorkingArea;
        var scale = screen.Scaling > 0 ? screen.Scaling : 1;
        var widthPx = (int)Math.Ceiling(width * scale);
        // var heightPx = (int)Math.Ceiling(height * scale);
        // var gap = (int)(28 * scale);
        
        
        Position = new PixelPoint(area.X + (area.Width - widthPx) / 2, (int)(height / 1.5));
        Console.WriteLine($"X: {Position.X}, Y: {Position.Y}, Width: {Bounds.Width}, Height: {Bounds.Height}");
    }

    /// <summary>
    /// 回到上次关窗时所在的位置。首次使用、或换显示器 / 改分辨率后旧坐标已经
    /// 不在任何屏幕里，才退回底部居中——否则窗口会跑到看不见的地方找不回来。
    /// </summary>
    public void RestorePosition()
    {
        UpdateDesktopLyricsPosition();
        return;
        var settings = AppSettings.Current;
        if (settings.DesktopLyricsX is int x && settings.DesktopLyricsY is int y
                                             && IsOnAnyScreen(new PixelPoint(x, y)))
        {
            Position = new PixelPoint(x, y);
            _lastPosition = Position;
            return;
        }

        PlaceTopCenter();
        if (Bounds.Width > 0 && Bounds.Height > 0)
            _lastPosition = Position;
    }

    private bool IsOnAnyScreen(PixelPoint point)
    {
        foreach (var screen in Screens.All)
        {
            var area = screen.Bounds;
            // 只认左上角在屏内、且右下还留得下窗口一部分的坐标。
            if (point.X >= area.X && point.Y >= area.Y
                                  && point.X < area.X + area.Width - 80
                                  && point.Y < area.Y + area.Height - 40)
                return true;
        }

        return false;
    }

    /// <summary>
    /// 按住面板任意位置拖窗口。
    /// 透明窗口没有系统标题栏，系统不会自己处理拖动，必须显式发起。
    /// </summary>
    private void OnFramePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        if (_lockMoved)
            return;
        // TODO: 暂时关闭拖动
        // BeginMoveDrag(e);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
            vm.IsDesktopLyricsOpen = false;
        else
            Close();
    }

    private async void OnLyricChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextBlock.TextProperty)
        {
            InvalidateMeasure();
            await Task.Delay(100);
            if (_isClosed || !IsVisible)
                return;
            UpdateDesktopLyricsPosition();
        }
    }

    private void OnLockClicked(object? sender, RoutedEventArgs e)
    {
        if (sender != null && sender is MenuItem item)
        {
            _lockMoved = item.IsChecked;
        }
    }
}
