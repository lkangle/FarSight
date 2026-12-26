using System.Windows;
using System.Windows.Interop;
using FarSight.App.Services;

namespace FarSight.App.Helpers;

internal static class WindowAppearance
{
    public static void ApplyWin11DarkStyle(Window window, bool roundedCorners = true, bool useMicaBackdrop = false)
    {
        ApplyWin11Style(window, isDark: false, roundedCorners: roundedCorners, useMicaBackdrop: useMicaBackdrop);
    }

    public static void ApplyWin11Style(Window window, bool isDark = false, bool roundedCorners = true, bool useMicaBackdrop = false)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        int dark = isDark ? 1 : 0;
        Win32Native.DwmSetWindowAttribute(hwnd, Win32Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

        if (roundedCorners)
        {
            int round = Win32Native.DWMWCP_ROUND;
            Win32Native.DwmSetWindowAttribute(hwnd, Win32Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        }

        if (useMicaBackdrop)
        {
            int mica = Win32Native.DWMSBT_MAINWINDOW;
            Win32Native.DwmSetWindowAttribute(hwnd, Win32Native.DWMWA_SYSTEMBACKDROP_TYPE, ref mica, sizeof(int));
        }
    }

    public static void MakeNonActivatingToolWindow(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        int exStyle = Win32Native.GetWindowLong(hwnd, Win32Native.GWL_EXSTYLE);
        exStyle |= Win32Native.WS_EX_NOACTIVATE | Win32Native.WS_EX_TOOLWINDOW;
        Win32Native.SetWindowLong(hwnd, Win32Native.GWL_EXSTYLE, exStyle);
    }

    public static void SetCloaked(Window window, bool cloaked)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        int val = cloaked ? 1 : 0;
        Win32Native.DwmSetWindowAttribute(hwnd, Win32Native.DWMWA_CLOAK, ref val, sizeof(int));
    }

    public static void HideFromAltTab(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        int exStyle = Win32Native.GetWindowLong(hwnd, Win32Native.GWL_EXSTYLE);
        exStyle |= Win32Native.WS_EX_TOOLWINDOW;
        Win32Native.SetWindowLong(hwnd, Win32Native.GWL_EXSTYLE, exStyle);
    }
}
