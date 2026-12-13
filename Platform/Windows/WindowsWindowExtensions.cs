using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace IzumiMusic.Platform.Windows;

public static class WindowExtensions
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_LAYERED = 0x00080000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    /// <summary>
    /// 设置窗口鼠标穿透
    /// </summary>
    public static void SetClickThrough(this Window window, bool enabled)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var handle = window.TryGetPlatformHandle();

        if (handle?.HandleDescriptor != "HWND")
            return;

        var hwnd = handle.Handle;
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);

        if (enabled)
        {
            exStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT;
        }
        else
        {
            exStyle &= ~WS_EX_TRANSPARENT;
        }

        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle);
    }
}