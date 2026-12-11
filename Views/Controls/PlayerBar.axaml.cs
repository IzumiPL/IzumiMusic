using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using IzumiMusic.ViewModels;

namespace IzumiMusic.Views.Controls;

/// <summary>
/// 底部播放条。主窗口和歌词页共用这一个控件，DataContext 都是外壳 ViewModel，
/// 所以两处的进度、播放状态、收藏状态天然是同一份，不需要中间再同步一层。
/// </summary>
public partial class PlayerBar : UserControl
{
    private Border? _mask;
    private PathIcon? _maskIcon;
    
    public PlayerBar()
    {
        InitializeComponent();
        
        _mask = this.FindControl<Border>("Mask");
        _maskIcon = this.FindControl<PathIcon>("MaskIcon");
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private void OnMuteClicked(object? sender, PointerReleasedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.Volume = 0;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TagProperty)
        {
            var tag = Tag?.ToString();
            if (tag != null && tag == "mask_icon_down")
            {
                _maskIcon?.RenderTransform = new RotateTransform(180);
            }
        }
    }

    private void OnRootBorderPointerEntered(object? sender, PointerEventArgs e)
    {
        Console.WriteLine("Entered");
        if (_mask is null || _maskIcon is null)
            return;

        Console.WriteLine("is not null");
        
        _mask.IsVisible = true;
        _maskIcon.IsVisible = true;
        _mask.Opacity = 1;
        _maskIcon.Opacity = 1;
    }

    private void OnRootBorderPointerExited(object? sender, PointerEventArgs e)
    {
        Console.WriteLine("Exited");
        if (_mask is null || _maskIcon is null)
            return;
        
        Console.WriteLine("is not null");
        
        _mask.Opacity = 0;
        _maskIcon.Opacity = 0;
        _mask.IsVisible = false;
        _maskIcon.IsVisible = false;
    }
}
