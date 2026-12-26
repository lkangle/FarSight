using FarSight.Core.Models;

namespace FarSight.Core.Engine;

/// <summary>
/// Computes smooth piecewise-linear target brightness (0-100) and color temperature (2700K-6500K)
/// from the user's time-of-day schedule, keeping late-night hours dim and warm until morning ramp-up.
/// </summary>
public static class DisplayScheduleCalculator
{
    public static List<SchedulePoint> GetEffectiveSchedule(DateTime now, AppSettings settings)
    {
        var ordered = settings.DisplaySchedule
            .OrderBy(p => p.TotalMinutes)
            .ToList();

        if (settings.AutoSeasonalSolarEnabled && ordered.Count == 5)
        {
            return SolarTimeCalculator.ApplySeasonalSolarTimes(ordered, now);
        }

        return ordered;
    }

    public static DisplayTarget ComputeTarget(DateTime now, AppSettings settings)
    {
        switch (settings.ActiveDisplayPreset)
        {
            case "Office":
                return new DisplayTarget(68, 6500, "办公模式");
            case "Evening":
                return new DisplayTarget(58, 5600, "傍晚护眼");
            case "Night":
                return new DisplayTarget(48, 5000, "夜间护眼");
            case "Custom":
                return new DisplayTarget(
                    Math.Clamp(settings.ManualBrightness, 0, 100),
                    Math.Clamp(settings.ManualKelvin, 2700, 6500),
                    "自定义");
        }

        if (!settings.AutoDisplayScheduleEnabled || settings.DisplaySchedule.Count == 0)
        {
            return new DisplayTarget(
                Math.Clamp(settings.ManualBrightness, 0, 100),
                Math.Clamp(settings.ManualKelvin, 2700, 6500),
                "手动");
        }

        var points = GetEffectiveSchedule(now, settings);

        if (points.Count == 1)
        {
            return new DisplayTarget(
                Math.Clamp(points[0].Brightness, 0, 100),
                Math.Clamp(points[0].Kelvin, 2700, 6500),
                "自动");
        }

        double currentMinutes = now.Hour * 60.0 + now.Minute + now.Second / 60.0;
        var first = points[0];
        var last = points[^1];

        // Overnight plateau before morning ramp-up: stay at last night point until 60 min before first point
        if (currentMinutes < first.TotalMinutes)
        {
            double rampStart = Math.Max(0, first.TotalMinutes - 60.0);
            if (currentMinutes <= rampStart || first.TotalMinutes <= 60)
            {
                return new DisplayTarget(
                    Math.Clamp(last.Brightness, 0, 100),
                    Math.Clamp(last.Kelvin, 2700, 6500),
                    "自动 · 深夜");
            }

            double tMorning = (currentMinutes - rampStart) / (first.TotalMinutes - rampStart);
            return Interpolate(last, first, tMorning, "自动 · 晨间过渡");
        }

        // After last point of the day -> hold night setting
        if (currentMinutes >= last.TotalMinutes)
        {
            return new DisplayTarget(
                Math.Clamp(last.Brightness, 0, 100),
                Math.Clamp(last.Kelvin, 2700, 6500),
                "自动 · 深夜");
        }

        // Between two schedule points
        double duskStart = points.Count >= 5 ? points[1].TotalMinutes : 17.5 * 60;
        double nightStart = points.Count >= 5 ? points[3].TotalMinutes : 20.5 * 60;
        for (int i = 0; i < points.Count - 1; i++)
        {
            var a = points[i];
            var b = points[i + 1];
            if (currentMinutes >= a.TotalMinutes && currentMinutes <= b.TotalMinutes)
            {
                double span = Math.Max(1.0, b.TotalMinutes - a.TotalMinutes);
                double t = (currentMinutes - a.TotalMinutes) / span;
                string label = currentMinutes < duskStart
                    ? "自动 · 白天"
                    : currentMinutes < nightStart
                        ? "自动 · 傍晚"
                        : "自动 · 夜间";
                return Interpolate(a, b, t, label);
            }
        }

        return new DisplayTarget(
            Math.Clamp(last.Brightness, 0, 100),
            Math.Clamp(last.Kelvin, 2700, 6500),
            "自动");
    }

    /// <summary>
    /// Converts color temperature (2700K - 6500K) into normalized RGB channel multipliers (0.0 - 1.0)
    /// suitable for Windows SetDeviceGammaRamp. Uses Tanner Helland's approximation normalized at 6500K.
    /// </summary>
    public static (double R, double G, double B) KelvinToRgbMultipliers(int kelvin)
    {
        kelvin = Math.Clamp(kelvin, 2700, 6500);
        if (kelvin >= 6500)
        {
            return (1.0, 1.0, 1.0);
        }

        double temp = kelvin / 100.0;
        double red = 255.0;
        double green = 99.4708025861 * Math.Log(temp) - 161.1195681661;
        double blue = temp <= 19.0
            ? 0.0
            : 138.5177312231 * Math.Log(temp - 10.0) - 305.0447927307;

        double r = Math.Clamp(red, 0, 255) / 255.0;
        double g = Math.Clamp(green, 0, 255) / 255.0;
        double b = Math.Clamp(blue, 0, 255) / 255.0;

        // Normalize gently so 6500K is exact identity (1,1,1) and warm temps stay crisp & readable for code
        return (Math.Clamp(r, 0.5, 1.0), Math.Clamp(g, 0.5, 1.0), Math.Clamp(b, 0.35, 1.0));
    }

    private static DisplayTarget Interpolate(SchedulePoint a, SchedulePoint b, double t, string label)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        int brightness = (int)Math.Round(a.Brightness + (b.Brightness - a.Brightness) * t);
        int kelvin = (int)Math.Round(a.Kelvin + (b.Kelvin - a.Kelvin) * t);
        return new DisplayTarget(
            Math.Clamp(brightness, 0, 100),
            Math.Clamp(kelvin, 2700, 6500),
            label);
    }
}
