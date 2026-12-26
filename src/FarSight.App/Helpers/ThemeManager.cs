using System.Windows;
using System.Windows.Media;
using FarSight.Core.Engine;
using Microsoft.Win32;

namespace FarSight.App.Helpers;

/// <summary>
/// Manages instant live switching between Warm Day (Cream &amp; Terracotta) and Warm Night (Espresso &amp; Amber) palettes.
/// Auto mode prioritizes Windows dark mode and otherwise tracks today's real sunrise and sunset.
/// </summary>
public static class ThemeManager
{
    private static readonly Uri DayPaletteUri = new("Themes/PaletteDay.xaml", UriKind.Relative);
    private static readonly Uri NightPaletteUri = new("Themes/PaletteNight.xaml", UriKind.Relative);
    private static ResourceDictionary? _cachedDayDict;
    private static ResourceDictionary? _cachedNightDict;

    public static bool IsCurrentlyDark { get; private set; }
    public static event Action<bool>? ThemeChanged;

    public static bool ResolveIsDark(string themeMode, DateTime now) => themeMode switch
    {
        "Dark" => true,
        "Light" => false,
        _ => IsWindowsSystemDarkMode() || SolarTimeCalculator.IsNightTime(now)
    };

    private static bool IsWindowsSystemDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: false);
            if (key?.GetValue("AppsUseLightTheme") is int val)
            {
                return val == 0;
            }
        }
        catch { }
        return false;
    }

    public static void ApplyTheme(string themeMode, DateTime? now = null)
    {
        bool targetDark = ResolveIsDark(themeMode, now ?? DateTime.Now);
        ApplyResolved(targetDark);
    }

    public static void ApplyResolved(bool isDark)
    {
        var app = Application.Current;
        if (app == null) return;

        var dicts = app.Resources.MergedDictionaries;
        ResourceDictionary? existingPalette = dicts.FirstOrDefault(d =>
            d.Source != null &&
            (d.Source.OriginalString.Contains("PaletteDay.xaml", StringComparison.OrdinalIgnoreCase) ||
             d.Source.OriginalString.Contains("PaletteNight.xaml", StringComparison.OrdinalIgnoreCase)));

        var newUri = isDark ? NightPaletteUri : DayPaletteUri;
        if (existingPalette != null &&
            existingPalette.Source != null &&
            existingPalette.Source.OriginalString.Equals(newUri.OriginalString, StringComparison.OrdinalIgnoreCase))
        {
            IsCurrentlyDark = isDark;
            return;
        }

        var nextDict = GetFrozenPalette(isDark);
        if (existingPalette != null)
        {
            int idx = dicts.IndexOf(existingPalette);
            dicts[idx] = nextDict;
        }
        else
        {
            dicts.Insert(0, nextDict);
        }

        IsCurrentlyDark = isDark;

        // Refresh Win11 DWM border/dark hint on any open windows
        foreach (Window win in app.Windows)
        {
            if (win.IsLoaded && win.WindowStyle == WindowStyle.None && !win.AllowsTransparency)
            {
                WindowAppearance.ApplyWin11Style(win, isDark: isDark, roundedCorners: true);
            }
        }

        ThemeChanged?.Invoke(isDark);
    }

    public static Brush GetBrush(string key)
    {
        if (Application.Current?.TryFindResource(key) is Brush b) return b;
        return Brushes.Gray;
    }

    public static Color GetColor(string key)
    {
        if (Application.Current?.TryFindResource(key) is Color c) return c;
        return Colors.Gray;
    }

    private static ResourceDictionary GetFrozenPalette(bool isDark)
    {
        var cached = isDark ? _cachedNightDict : _cachedDayDict;
        if (cached != null) return cached;

        var dict = new ResourceDictionary { Source = isDark ? NightPaletteUri : DayPaletteUri };
        foreach (var value in dict.Values)
        {
            if (value is Freezable f && f.CanFreeze && !f.IsFrozen)
            {
                f.Freeze();
            }
        }

        if (isDark) _cachedNightDict = dict;
        else _cachedDayDict = dict;
        return dict;
    }
}
