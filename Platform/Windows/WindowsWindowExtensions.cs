
using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace Lunote.Platform.Windows;

public static class WindowExtensions
{
    private const int GWL_EXSTYLE = -20;

    // Extended Window Styles
    private const long WS_EX_TRANSPARENT = 0x00000020L;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const long WS_EX_LAYERED = 0x00080000L;
    private const long WS_EX_APPWINDOW = 0x00040000L;

    // SetWindowPos flags
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    /// <summary>
    /// 设置窗口鼠标穿透。
    /// </summary>
    public static void SetClickThrough(Window window, bool enabled)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var hwnd = GetHwnd(window);

        if (hwnd == 0)
            return;

        long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();

        if (enabled)
        {
            exStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT;
        }
        else
        {
            exStyle &= ~WS_EX_TRANSPARENT;
        }

        SetWindowLongPtr(hwnd, GWL_EXSTYLE, (nint)exStyle);
    }

    /// <summary>
    /// 设置窗口不显示在任务栏、Alt+Tab 和通常的 Win+Tab 窗口列表中。
    /// </summary>
    public static void SetSkipTaskbar(Window window, bool enabled)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var hwnd = GetHwnd(window);

        if (hwnd == 0)
            return;

        long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();

        if (enabled)
        {
            exStyle |= WS_EX_TOOLWINDOW;
            exStyle &= ~WS_EX_APPWINDOW;
        }
        else
        {
            exStyle &= ~WS_EX_TOOLWINDOW;
            exStyle |= WS_EX_APPWINDOW;
        }

        SetWindowLongPtr(hwnd, GWL_EXSTYLE, (nint)exStyle);

        SetWindowPos(
            hwnd,
            0,
            0, 0, 0, 0,
            SWP_NOMOVE |
            SWP_NOSIZE |
            SWP_NOZORDER |
            SWP_NOACTIVATE |
            SWP_FRAMECHANGED);
    }

    /// <summary>
    /// 获取 Windows HWND
    /// </summary>
    private static nint GetHwnd(Window window)
    {
        var handle = window.TryGetPlatformHandle();

        if (handle?.HandleDescriptor != "HWND")
            return 0;

        return handle.Handle;
    }
}
