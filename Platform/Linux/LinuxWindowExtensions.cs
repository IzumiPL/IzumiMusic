using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace IzumiMusic.Platform.Linux;

public class LinuxWindowExtensions
{
    private const int SHAPE_INPUT = 2;
    private const int SHAPE_SET = 0;
    private const int UNSORTED = 0;

    [DllImport("libX11.so.6")]
    private static extern nint XOpenDisplay(nint name);

    [DllImport("libX11.so.6")]
    private static extern int XCloseDisplay(nint display);

    [DllImport("libX11.so.6")]
    private static extern int XFlush(nint display);

    [DllImport("libXext.so.6")]
    private static extern void XShapeCombineRectangles(nint display, nuint window, int destKind, int xOff, int yOff, nint rectangles, int count, int operation, int ordering);

    [DllImport("libXext.so.6")]
    private static extern void XShapeCombineMask(nint display, nuint window, int destKind, int xOff, int yOff, nuint source, int operation);

    public static bool SetClickThrough(Window window, bool enabled)
    {
        if (!OperatingSystem.IsLinux())
            return false;

        var handle = window.TryGetPlatformHandle();

        if (handle?.HandleDescriptor != "XID")
            return false;

        nint display = XOpenDisplay(0);

        if (display == 0)
            return false;

        try
        {
            nuint xid = unchecked((nuint)handle.Handle.ToInt64());

            if (enabled)
            {
                // 空输入区域：完全鼠标穿透
                XShapeCombineRectangles(display, xid, SHAPE_INPUT, 0, 0, 0, 0, SHAPE_SET, UNSORTED);
            }
            else
            {
                // 恢复默认输入区域
                XShapeCombineMask(display, xid, SHAPE_INPUT, 0, 0, 0, SHAPE_SET);
            }

            XFlush(display);
            return true;
        }
        finally
        {
            XCloseDisplay(display);
        }
    }
}