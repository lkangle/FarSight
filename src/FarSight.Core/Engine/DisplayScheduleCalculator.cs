using FarSight.Core.Models;

namespace FarSight.Core.Engine;

/// <summary>
/// Computes smooth target brightness (0-100) and color temperature (2700K-6500K) across 24 hours:
/// - Steady overnight plateau (late night -> sunrise)
/// - Gentle 60-minute cosine sunrise ramp up to pure daytime plateau (zero daytime yellowing)
/// - Continuous C1-smooth monotone cubic Hermite (PCHIP) spline flowing seamlessly from
///   pre-sunset through Sunset -> Night -> Late Night with ZERO artificial evening stair-steps or overshoot.
/// </summary>
public static class DisplayScheduleCalculator
{
    public const double DefaultTransitionMinutes = 60.0;

    public static List<SchedulePoint> GetEffectiveSchedule(DateTime now, AppSettings settings)
    {
        var ordered = settings.DisplaySchedule
            .OrderBy(p => p.TotalMinutes)
            .ToList();

        if (ordered.Count == 5)
        {
            ordered = AppSettings.MigrateLegacy5To4(ordered);
        }

        if (settings.AutoSeasonalSolarEnabled && ordered.Count == 4)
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
        var (bVal, kVal) = SampleSmoothCurve(currentMinutes, points);
        string label = ResolveSegmentLabel(currentMinutes, points);

        return new DisplayTarget(
            Math.Clamp((int)Math.Round(bVal), 0, 100),
            Math.Clamp((int)Math.Round(kVal), 2700, 6500),
            label);
    }

    /// <summary>
    /// High-precision floating-point curve sampler (zero integer rounding steps, zero evening stair shelves):
    /// - Overnight plateau [last -> sunrise]: holds late-night floor
    /// - Sunrise ramp [sunrise -> sunrise + 60m]: C1 cosine S-curve lift to daytime plateau
    /// - Daytime plateau [sunrise + 60m -> sunset - 60m]: flat neutral daylight (no daytime Night Light)
    /// - Evening-to-night flow [sunset - 60m -> sunset -> night -> late night]: single continuous
    ///   monotone cubic Hermite (Fritsch-Carlson PCHIP) spline passing smoothly through every stage.
    /// </summary>
    public static (double Brightness, double Kelvin) SampleSmoothCurve(double currentMinutes, IReadOnlyList<SchedulePoint> orderedPoints)
    {
        int n = orderedPoints.Count;
        if (n == 0) return (65.0, 6500.0);
        if (n == 1) return (Math.Clamp(orderedPoints[0].Brightness, 0, 100), Math.Clamp(orderedPoints[0].Kelvin, 2700, 6500));

        currentMinutes = ((currentMinutes % 1440.0) + 1440.0) % 1440.0;
        var day = orderedPoints[0];
        var last = orderedPoints[^1];

        double sunriseStart = day.TotalMinutes;
        double sunsetTime = orderedPoints[1].TotalMinutes;
        double daySpan = Math.Max(2.0, sunsetTime - sunriseStart);
        double morningRamp = Math.Min(DefaultTransitionMinutes, daySpan * 0.35);
        double preSunsetRamp = Math.Min(DefaultTransitionMinutes, daySpan * 0.35);
        double sunriseEnd = sunriseStart + morningRamp;
        double dayPlateauEnd = Math.Max(sunriseEnd, sunsetTime - preSunsetRamp);

        // 1. Overnight steady floor (before sunrise or at/after final late-night stage)
        if (currentMinutes <= sunriseStart || currentMinutes >= last.TotalMinutes)
        {
            return (Math.Clamp(last.Brightness, 0.0, 100.0), Math.Clamp(last.Kelvin, 2700.0, 6500.0));
        }

        // 2. Smooth sunrise lift from late-night floor up to daytime plateau
        if (currentMinutes < sunriseEnd)
        {
            double s = SmoothCosine((currentMinutes - sunriseStart) / Math.Max(1.0, sunriseEnd - sunriseStart));
            double b = last.Brightness + (day.Brightness - last.Brightness) * s;
            double k = last.Kelvin + (day.Kelvin - last.Kelvin) * s;
            return (Math.Clamp(b, 0.0, 100.0), Math.Clamp(k, 2700.0, 6500.0));
        }

        // 3. Flat daytime plateau (pure 6500K daylight, zero daytime yellowing)
        if (currentMinutes <= dayPlateauEnd)
        {
            return (Math.Clamp(day.Brightness, 0.0, 100.0), Math.Clamp(day.Kelvin, 2700.0, 6500.0));
        }

        // 4. Continuous monotone cubic Hermite spline (PCHIP) from dayPlateauEnd -> Sunset -> Night -> Late Night
        int knotCount = n; // knot 0 = (dayPlateauEnd, day), knots 1..n-1 = orderedPoints[1..n-1]
        double[] xs = new double[knotCount];
        double[] bs = new double[knotCount];
        double[] ks = new double[knotCount];

        xs[0] = dayPlateauEnd;
        bs[0] = day.Brightness;
        ks[0] = day.Kelvin;
        for (int i = 1; i < n; i++)
        {
            xs[i] = Math.Max(xs[i - 1] + 1.0, orderedPoints[i].TotalMinutes);
            bs[i] = orderedPoints[i].Brightness;
            ks[i] = orderedPoints[i].Kelvin;
        }

        double bSmooth = EvaluateMonotoneHermite(xs, bs, currentMinutes);
        double kSmooth = EvaluateMonotoneHermite(xs, ks, currentMinutes);
        return (Math.Clamp(bSmooth, 0.0, 100.0), Math.Clamp(kSmooth, 2700.0, 6500.0));
    }

    private static string ResolveSegmentLabel(double currentMinutes, IReadOnlyList<SchedulePoint> points)
    {
        double sunriseStart = points[0].TotalMinutes;
        double sunsetTime = points[1].TotalMinutes;
        double daySpan = Math.Max(2.0, sunsetTime - sunriseStart);
        double morningRamp = Math.Min(DefaultTransitionMinutes, daySpan * 0.35);
        double preSunsetRamp = Math.Min(DefaultTransitionMinutes, daySpan * 0.35);
        double sunriseEnd = sunriseStart + morningRamp;
        double dayPlateauEnd = Math.Max(sunriseEnd, sunsetTime - preSunsetRamp);
        double nightStart = points.Count >= 3 ? points[2].TotalMinutes : 21.0 * 60.0;
        double lateStart = points[^1].TotalMinutes;

        if (currentMinutes <= sunriseStart || currentMinutes >= lateStart) return "自动 · 深夜";
        if (currentMinutes < sunriseEnd) return "自动 · 晨间过渡";
        if (currentMinutes <= dayPlateauEnd) return "自动 · 白天";
        if (currentMinutes < sunsetTime) return "自动 · 日落过渡";
        if (currentMinutes < nightStart) return "自动 · 傍晚";
        return "自动 · 夜间";
    }

    /// <summary>
    /// Fritsch-Carlson monotone cubic Hermite (PCHIP) spline with zero endpoint derivatives
    /// so it joins flat daytime and late-night plateaus tangentially with zero overshoot or flat shelves.
    /// </summary>
    private static double EvaluateMonotoneHermite(double[] x, double[] y, double t)
    {
        int n = x.Length;
        if (t <= x[0]) return y[0];
        if (t >= x[n - 1]) return y[n - 1];

        double[] h = new double[n - 1];
        double[] d = new double[n - 1];
        for (int i = 0; i < n - 1; i++)
        {
            h[i] = Math.Max(1e-6, x[i + 1] - x[i]);
            d[i] = (y[i + 1] - y[i]) / h[i];
        }

        double[] m = new double[n];
        m[0] = 0.0;       // tangent to daytime plateau
        m[n - 1] = 0.0;   // tangent to overnight plateau
        for (int i = 1; i < n - 1; i++)
        {
            if (d[i - 1] * d[i] <= 0.0)
            {
                m[i] = 0.0;
            }
            else
            {
                double w1 = 2.0 * h[i] + h[i - 1];
                double w2 = h[i] + 2.0 * h[i - 1];
                m[i] = (w1 + w2) / (w1 / d[i - 1] + w2 / d[i]);
            }
        }

        // Locate segment k where x[k] <= t <= x[k + 1]
        int k = 0;
        for (int i = 0; i < n - 1; i++)
        {
            if (t >= x[i] && t <= x[i + 1])
            {
                k = i;
                break;
            }
        }

        double hk = h[k];
        double u = (t - x[k]) / hk;
        double u2 = u * u;
        double u3 = u2 * u;

        double h00 = 2.0 * u3 - 3.0 * u2 + 1.0;
        double h10 = u3 - 2.0 * u2 + u;
        double h01 = -2.0 * u3 + 3.0 * u2;
        double h11 = u3 - u2;

        return h00 * y[k] + h10 * hk * m[k] + h01 * y[k + 1] + h11 * hk * m[k + 1];
    }

    private static double SmoothCosine(double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return 0.5 - 0.5 * Math.Cos(Math.PI * t);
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
