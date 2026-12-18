
using System;
using System.Collections.Specialized;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using IzumiUI.Controls;
using IzumiUI.Styling;
using Lunote.Messaging;
using Lunote.Models;
using Lunote.Platform.Windows;
using Lunote.Services;
using Lunote.ViewModels;
using Lunote.Views.Controls;

namespace Lunote.Views;

/// <summary>
/// 播放岛: 无边框置顶的小窗, 收起时是一条 55 高的胶囊.
///
/// 展开只改窗口高度, 队列面板一直在树里(收起时 IsVisible=False):
/// 每次展开重建一遍列表的话, 滚动位置和高亮都得重新找回来.
///
/// 高度使用 Avalonia Animation 实现, 支持中途取消和重新设置目标高度.
/// </summary>
public partial class PlayIslandWindow : Window
{
    /// <summary>收起态的高度, 和 XAML 里的 Height / MinHeight 一致.</summary>
    private const double CollapsedHeight = 55;

    /// <summary>一行队列的高度(行本身 40 + 上下各 1 的外边距).</summary>
    private const double RowHeight = 42;

    /// <summary>
    /// 队列面板的固定开销:
    /// 底部留白 10 + 内边距上下各 8 + 标题行 25.
    /// </summary>
    private const double QueueChromeHeight = 51;

    /// <summary>展开时最多铺几行, 再多就交给滚动条.</summary>
    private const int MaxVisibleRows = 8;

    /// <summary>高度动画时长.</summary>
    private const double TweenMilliseconds = 220;

    /// <summary>当前高度动画的取消令牌.</summary>
    private CancellationTokenSource? _heightAnimationCts;

    private bool _isNone;

    private bool _isExpanded;

    private Border? _border;
    private MainViewModel? _vm;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);

        _border = e.NameScope.Find<Border>("PART_TransparencyFallback");
        _border?.CornerRadius = new CornerRadius(28);

        var style = AppSettings.Current.PlayIslandWindowBackgroundStyle switch
        {
            "Acrylic" => WindowTransparencyLevel.AcrylicBlur,
            "Mica" => WindowTransparencyLevel.Mica,
            "Opacity" => WindowTransparencyLevel.Blur,
            _ => WindowTransparencyLevel.None
        };

        OnBackgroundStyleChanged(new PlayIslandBackgroundStyleChangedMessage(style));
    }

    public PlayIslandWindow()
    {
        InitializeComponent();

        CanResize = false;
        ExtendClientAreaToDecorationsHint = true;
        Height = CollapsedHeight;
        WindowDecorations = WindowDecorations.None;

        IzumiTheme.Instance.ThemeChanged += (_, t) =>
        {
            if (TransparencyLevelHint.Contains(WindowTransparencyLevel.AcrylicBlur) ||
                (TransparencyLevelHint.Count == 0 && !_isNone))
            {
                UpdateResources();
                return;
            }

            UpdateResourcesForMicaOrNone();

            if (TransparencyLevelHint.Count == 0 && _isNone)
            {
                // Background =
                _border?.Background = Brush.Parse(t == ThemeVariant.Dark ? "#141414" : "#FFFFFF");
            }
        };

        AppMessage.Handle<PlayIslandBackgroundStyleChangedMessage>(this, OnBackgroundStyleChanged);
    }

    private void OnBackgroundStyleChanged(PlayIslandBackgroundStyleChangedMessage message)
    {
        var style = message.Level;

        Console.WriteLine($"Style changed: {style}");

        if (style == WindowTransparencyLevel.None)
        {
            UpdateResourcesForMicaOrNone();

            _isNone = true;
            TransparencyLevelHint = [];

            // Background =
            _border?.Background = Brush.Parse(IzumiTheme.Instance.IsDarkTheme ? "#141414" : "#FFFFFF");
        }
        else if (style == WindowTransparencyLevel.AcrylicBlur)
        {
            UpdateResources();
            _isNone = false;
            TransparencyLevelHint = [WindowTransparencyLevel.AcrylicBlur];

            // Background =
            _border?.Background = Brush.Parse("#32161616");
        }
        else if (style == WindowTransparencyLevel.Mica)
        {
            UpdateResourcesForMicaOrNone();

            _isNone = false;
            TransparencyLevelHint = [WindowTransparencyLevel.Mica];

            // Background =
            _border?.Background = Brushes.Transparent;
        }
        else if (style == WindowTransparencyLevel.Blur)
        {
            UpdateResources();

            _isNone = false;
            TransparencyLevelHint = [];

            // Background =
            _border?.Background = Brush.Parse("#75000000");
        }
    }

    public override void Show()
    {
        base.Show();
        Topmost = false;
        Topmost = true;
        UpdatePosition();
        WindowExtensions.SetSkipTaskbar(this, true);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);

        // 队列会边播边长(电台尤其明显), 展开状态下得跟着重算高度.
        // 先退订再订, 防止重复订阅.
        _vm = DataContext as MainViewModel;

        if (_vm is not null)
        {
            _vm.QueueItems.CollectionChanged -= OnQueueChanged;
            _vm.QueueItems.CollectionChanged += OnQueueChanged;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        // 关闭窗口时取消正在运行的动画.
        _heightAnimationCts?.Cancel();

        if (_vm is not null)
            _vm.QueueItems.CollectionChanged -= OnQueueChanged;

        _vm = null;

        base.OnClosed(e);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        // 按钮和滚动区要自己用这次按下:
        // 点播放 / 点队列里的歌 / 滚列表不能变成挪窗.
        if (IsInteractive(e.Source as Visual))
            return;

        BeginMoveDrag(e);
    }

    private void OnOpenMainClicked(object? sender, RoutedEventArgs e)
    {
        this.Hide();

        AppSettings.Current.PlayIslandWindowIsShow = false;
        AppSettings.Current.Save();

        AppMessage.Send(new ActivateWindowMessage());
    }

    private void OnPlayListClicked(object? sender, RoutedEventArgs e)
    {
        _isExpanded = !_isExpanded;

        if (_isExpanded)
        {
            // 先显示面板再展开窗口.
            QueueHost.IsVisible = true;

            TweenHeightTo(ExpandedHeight(), ScrollToCurrent);
        }
        else
        {
            // 等窗口收起完成后再隐藏面板.
            TweenHeightTo(
                CollapsedHeight,
                () => QueueHost.IsVisible = false);
        }
    }

    private void OnQueueChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_isExpanded)
            TweenHeightTo(ExpandedHeight());
    }

    /// <summary>
    /// 按队列长度计算展开高度:
    /// 空队列也留一行, 否则提示内容会被挤没.
    /// </summary>
    private double ExpandedHeight()
    {
        var count = _vm?.QueueItems.Count ?? 0;
        var rows = Math.Clamp(count, 1, MaxVisibleRows);

        return CollapsedHeight + QueueChromeHeight + rows * RowHeight;
    }

    /// <summary>
    /// 展开后把正在播放的那一行滚进视野.
    /// </summary>
    private void ScrollToCurrent()
    {
        if (_vm is not { CurrentTrack: { } current } vm)
            return;

        var index = vm.QueueItems.IndexOf(current);

        if (index <= 0)
            return;

        // 面板刚长高, 等布局完成后再滚动.
        Dispatcher.UIThread.Post(() =>
        {
            var count = vm.QueueItems.Count;

            var pitch = count > 0 && QueueScroller.Extent.Height > 0
                ? QueueScroller.Extent.Height / count
                : RowHeight;

            QueueScroller.Offset = new Vector(
                0,
                Math.Max(0, (index - 1) * pitch));
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 使用 Avalonia 原生 Animation 修改窗口高度.
    ///
    /// 新动画开始前取消旧动画, 并从当前实际高度开始,
    /// 避免动画中途改变目标时出现高度跳变.
    /// </summary>
    private async void TweenHeightTo(double target, Action? done = null)
    {
        // 取消之前的动画.
        _heightAnimationCts?.Cancel();

        var cts = new CancellationTokenSource();
        _heightAnimationCts = cts;

        // 获取当前窗口高度, 作为动画起点.
        var from = Height;

        // 已经达到目标高度, 无需执行动画.
        if (Math.Abs(from - target) < 0.5)
        {
            Height = target;
            done?.Invoke();

            if (ReferenceEquals(_heightAnimationCts, cts))
                _heightAnimationCts = null;

            cts.Dispose();
            return;
        }

        var animation = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(TweenMilliseconds),
            Easing = new CubicEaseOut(),

            Children =
            {
                new KeyFrame
                {
                    Cue = new Cue(0d),
                    Setters =
                    {
                        new Setter(HeightProperty, from)
                    }
                },

                new KeyFrame
                {
                    Cue = new Cue(1d),
                    Setters =
                    {
                        new Setter(HeightProperty, target)
                    }
                }
            }
        };

        try
        {
            await animation.RunAsync(this, cts.Token);

            // 只有当前最新动画可以修改最终高度并执行回调.
            if (ReferenceEquals(_heightAnimationCts, cts))
            {
                Height = target;
                done?.Invoke();
            }
        }
        catch (OperationCanceledException)
        {
            // 被新的高度请求取消, 不执行旧动画的完成回调.
        }
        finally
        {
            if (ReferenceEquals(_heightAnimationCts, cts))
                _heightAnimationCts = null;

            cts.Dispose();
        }
    }

    // ----------------------------------------------------------------
    // 队列行右键菜单

    /// <summary>
    /// 队列行右键:
    /// 添加到我喜欢 / 添加到(歌单) / 从播放列表移除.
    ///
    /// 播放岛是独立窗口, 主窗口那套曲目表挂在自己的可视树里,
    /// 借用不了, 只好自己搭一份.
    /// 但「能做什么」仍旧问外壳:
    /// 发 TrackMenuRequestMessage 收歌单清单,
    /// 点下去再发 TrackMenuInvokedMessage 执行.
    /// </summary>
    private void OnQueueRowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (_vm is not { } vm ||
            FindRowButton(e.Source as Visual) is not
                { DataContext: TrackRow row } button)
            return;

        BuildQueueRowMenu(vm, row).Open(button);

        e.Handled = true;
    }

    /// <summary>
    /// 搭出一行的右键菜单.
    /// </summary>
    internal IzumiContextMenu BuildQueueRowMenu(MainViewModel vm, TrackRow row)
    {
        var menu = RowMenu.Create();

        // 获取歌单清单.
        var request = new TrackMenuRequestMessage(row);
        AppMessage.Send(request);

        // 收藏状态.
        var liked = vm.IsLiked(row.Track.Mid);

        menu.Items.Add(RowMenu.Item(
            liked ? "从「我喜欢」移除" : "添加到我喜欢",
            () => vm.ToggleLikeCommand.ExecuteAsync(row)));

        // 添加到歌单.
        var addTo = new MenuItem
        {
            Header = RowMenu.Header("添加到")
        };

        foreach (var target in request.PlaylistTargets)
        {
            var captured = target;

            addTo.Items.Add(RowMenu.Item(
                captured.Header,
                () => AppMessage.Send(
                    new TrackMenuInvokedMessage(
                        captured.Action,
                        row,
                        captured.Playlist))));
        }

        // 未登录 / 一张歌单都没有时保留入口.
        if (addTo.Items.Count == 0)
            addTo.Items.Add(RowMenu.Disabled("登录后可加到歌单"));

        menu.Items.Add(addTo);
        menu.Items.Add(new Separator());

        menu.Items.Add(RowMenu.DangerItem(
            "从播放列表移除",
            () => AppMessage.Send(new RemoveFromQueueMessage(row))));

        return menu;
    }

    /// <summary>
    /// 找到那一行的按钮.
    /// </summary>
    private static Button? FindRowButton(Visual? source)
    {
        for (var visual = source;
             visual is not null;
             visual = visual.GetVisualParent())
        {
            if (visual is Button { DataContext: TrackRow } button)
                return button;
        }

        return null;
    }

    /// <summary>
    /// 判断事件源是否属于交互控件.
    /// </summary>
    private bool IsInteractive(Visual? source)
    {
        for (var visual = source;
             visual is not null && !ReferenceEquals(visual, this);
             visual = visual.GetVisualParent())
        {
            if (visual is Button or ScrollViewer)
                return true;
        }

        return false;
    }

    /// <summary>
    /// 更新播放岛窗口位置.
    /// </summary>
    private void UpdatePosition()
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
        var marginPx = (int)Math.Ceiling(24 * scale);

        var centerX = area.X + (area.Width - widthPx) / 2;
        var topY = area.Y + marginPx;

        Position = new PixelPoint(centerX, topY);
    }

    // ----------------------------------------------------------------
    // 主题资源

    private void UpdateResources()
    {
        Resources["ForegroundBrush"] = new SolidColorBrush(Color.Parse("#F2F2F2"));
        Resources["ForegroundSecondaryBrush"] = new SolidColorBrush(Color.Parse("#B4B4B4"));
        Resources["ForegroundTertiaryBrush"] = new SolidColorBrush(Color.Parse("#60FFFFFF"));
        Resources["BorderBrush"] = new SolidColorBrush(Color.Parse("#2B2B2B"));
        Resources["SubtleBackgroundBrush"] = new SolidColorBrush(Color.Parse("#0AFFFFFF"));
        Resources["SurfaceMutedBrush"] = new SolidColorBrush(Color.Parse("#242424"));
        Resources["SurfaceRaisedBrush"] = new SolidColorBrush(Color.Parse("#1F1F1F"));
        Resources["SelectBrush"] = new SolidColorBrush(Color.Parse("#2E2E2E"));
        Resources["DangerBrush"] = new SolidColorBrush(Color.Parse("#FF736D"));
        Resources["ForegroundDisableBrush"] = new SolidColorBrush(Color.Parse("#4DFFFFFF"));
    }

    private void UpdateResourcesForMicaOrNone()
    {
        if (IzumiTheme.Instance.IsDarkTheme)
        {
            Resources["ForegroundBrush"] = new SolidColorBrush(Color.Parse("#F2F2F2"));
            Resources["ForegroundSecondaryBrush"] = new SolidColorBrush(Color.Parse("#B4B4B4"));
            Resources["ForegroundTertiaryBrush"] = new SolidColorBrush(Color.Parse("#60FFFFFF"));
            Resources["BorderBrush"] = new SolidColorBrush(Color.Parse("#2B2B2B"));
            Resources["SubtleBackgroundBrush"] = new SolidColorBrush(Color.Parse("#0AFFFFFF"));
            Resources["SurfaceMutedBrush"] = new SolidColorBrush(Color.Parse("#242424"));
            Resources["SurfaceRaisedBrush"] = new SolidColorBrush(Color.Parse("#1F1F1F"));
            Resources["SelectBrush"] = new SolidColorBrush(Color.Parse("#2E2E2E"));
            Resources["DangerBrush"] = new SolidColorBrush(Color.Parse("#FF736D"));
            Resources["ForegroundDisableBrush"] = new SolidColorBrush(Color.Parse("#4DFFFFFF"));
        }
        else
        {
            Resources["ForegroundBrush"] = new SolidColorBrush(Color.Parse("#0B0B0B"));
            Resources["ForegroundSecondaryBrush"] = new SolidColorBrush(Color.Parse("#585858"));
            Resources["ForegroundTertiaryBrush"] = new SolidColorBrush(Color.Parse("#7D7D7D"));
            Resources["BorderBrush"] = new SolidColorBrush(Color.Parse("#E9E9E9"));
            Resources["SubtleBackgroundBrush"] = new SolidColorBrush(Color.Parse("#06000000"));
            Resources["SurfaceMutedBrush"] = new SolidColorBrush(Color.Parse("#FFFFFF"));
            Resources["SurfaceRaisedBrush"] = new SolidColorBrush(Color.Parse("#FCFCFC"));
            Resources["SelectBrush"] = new SolidColorBrush(Color.Parse("#EFEFEF"));
            Resources["DangerBrush"] = new SolidColorBrush(Color.Parse("#CD1526"));
            Resources["ForegroundDisableBrush"] = new SolidColorBrush(Color.Parse("#4D000000"));
        }
    }

    private void OnVolumeSliderPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not Slider s)
            return;

        s.Value += e.Delta.Y > 0 ? 5 : -5;
    }
}
