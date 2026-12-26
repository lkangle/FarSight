using System.Drawing;
using System.Drawing.Drawing2D;
using FarSight.App.Services;
using FarSight.Core.Models;

namespace FarSight.App.Helpers;

/// <summary>
/// Generates crisp, anti-aliased dynamic system tray icons in a restrained Warm Editorial palette.
/// </summary>
internal static class TrayIconGenerator
{
    public static Icon CreateIcon(EyeCareState state, double progress)
    {
        const int size = 32;
        using var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        // Warm espresso disc so it reads cleanly on both light beige and dark Win11 taskbars
        using (var bgBrush = new SolidBrush(Color.FromArgb(245, 56, 43, 37)))
        {
            g.FillEllipse(bgBrush, 2, 2, size - 4, size - 4);
        }

        // Subtle warm-oat track ring
        using (var trackPen = new Pen(Color.FromArgb(115, 224, 210, 194), 3.0f))
        {
            g.DrawEllipse(trackPen, 4.5f, 4.5f, size - 9, size - 9);
        }

        Color accent = state switch
        {
            EyeCareState.Reminding => Color.FromArgb(255, 232, 166, 92),      // Honey amber
            EyeCareState.OnBreak => Color.FromArgb(255, 164, 180, 150),       // Soft sage
            EyeCareState.DndPaused => Color.FromArgb(255, 182, 144, 134),     // Soft clay rose
            EyeCareState.ManuallyPaused => Color.FromArgb(255, 168, 154, 144),// Warm stone
            EyeCareState.PossibleRest => Color.FromArgb(255, 164, 180, 150),  // Soft sage
            _ => Color.FromArgb(255, 220, 135, 102)                           // Warm peach terracotta
        };

        float sweep = (float)(Math.Clamp(progress, 0.0, 1.0) * 360.0);
        if (sweep >= 1.0f)
        {
            using var arcPen = new Pen(accent, 3.0f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawArc(arcPen, 4.5f, 4.5f, size - 9, size - 9, -90, sweep);
        }

        // Warm golden center dot
        using (var centerBrush = new SolidBrush(Color.FromArgb(255, 232, 174, 108)))
        {
            g.FillEllipse(centerBrush, 12f, 12f, 8f, 8f);
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            Win32Native.DestroyIcon(hIcon);
        }
    }
}
