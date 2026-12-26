using FarSight.Core.Models;

namespace FarSight.Core.Engine;

/// <summary>
/// Pure offline NOAA solar position calculator anchored to Shanghai standard coordinates
/// (31.2304°N, 121.4737°E, UTC+8) so FarSight's 5-node display schedule automatically adapts
/// across all four seasons with zero network calls or location permissions.
/// </summary>
public static class SolarTimeCalculator
{
    public const double ShanghaiLatitude = 31.2304;
    public const double ShanghaiLongitude = 121.4737;
    public const double ShanghaiUtcOffsetHours = 8.0;

    /// <summary>
    /// Computes local Shanghai sunrise and sunset times for the given calendar date
    /// using NOAA's simplified solar equations (typical accuracy ±1–2 min).
    /// </summary>
    public static (TimeSpan Sunrise, TimeSpan Sunset) ComputeShanghaiSolarTimes(DateTime date)
    {
        return ComputeSolarTimes(date, ShanghaiLatitude, ShanghaiLongitude, ShanghaiUtcOffsetHours);
    }

    public static (TimeSpan Sunrise, TimeSpan Sunset) ComputeSolarTimes(
        DateTime date,
        double latitudeDeg,
        double longitudeDeg,
        double utcOffsetHours)
    {
        double daysInYear = DateTime.IsLeapYear(date.Year) ? 366.0 : 365.0;
        double gamma = (2.0 * Math.PI / daysInYear) * (date.DayOfYear - 1);

        // Equation of time (minutes)
        double eqTime = 229.18 * (
            0.000075
            + 0.001868 * Math.Cos(gamma)
            - 0.032077 * Math.Sin(gamma)
            - 0.014615 * Math.Cos(2.0 * gamma)
            - 0.040849 * Math.Sin(2.0 * gamma));

        // Solar declination angle (radians)
        double decl =
            0.006918
            - 0.399912 * Math.Cos(gamma)
            + 0.070257 * Math.Sin(gamma)
            - 0.006758 * Math.Cos(2.0 * gamma)
            + 0.000907 * Math.Sin(2.0 * gamma)
            - 0.002697 * Math.Cos(3.0 * gamma)
            + 0.001480 * Math.Sin(3.0 * gamma);

        double latRad = latitudeDeg * Math.PI / 180.0;
        double zenithRad = 90.833 * Math.PI / 180.0; // Official sunrise/sunset including atmospheric refraction

        double cosHa = (Math.Cos(zenithRad) / (Math.Cos(latRad) * Math.Cos(decl)))
                       - Math.Tan(latRad) * Math.Tan(decl);
        cosHa = Math.Clamp(cosHa, -1.0, 1.0);
        double haDeg = Math.Acos(cosHa) * 180.0 / Math.PI;

        double solarNoonMin = 720.0 - 4.0 * longitudeDeg - eqTime + utcOffsetHours * 60.0;
        double sunriseMin = Math.Clamp(solarNoonMin - 4.0 * haDeg, 0.0, 1439.0);
        double sunsetMin = Math.Clamp(solarNoonMin + 4.0 * haDeg, 0.0, 1439.0);

        return (
            TimeSpan.FromMinutes(Math.Round(sunriseMin)),
            TimeSpan.FromMinutes(Math.Round(sunsetMin)));
    }

    /// <summary>
    /// Computes the 5 Shanghai seasonal node timestamps (in minutes from midnight) for the given date:
    /// Node 0 (晨间唤醒): sunrise + 60m, clamped to [07:00, 08:15]
    /// Node 1 (日落前):   sunset - 30m (end of neutral 6500K daytime plateau)
    /// Node 2 (傍晚日落): sunset + 45m (civil dusk warm transition)
    /// Node 3 (夜间护眼): 21:00 (DLMO bedtime anchor, >= Node 2 + 45m)
    /// Node 4 (深夜稳态): 23:00 (late-night steady state, >= Node 3 + 60m)
    /// </summary>
    public static int[] ComputeSeasonalNodeMinutes(DateTime date)
    {
        var (sunrise, sunset) = ComputeShanghaiSolarTimes(date);
        int sunriseMin = (int)Math.Round(sunrise.TotalMinutes);
        int sunsetMin = (int)Math.Round(sunset.TotalMinutes);

        int n0 = RoundTo5(Math.Clamp(sunriseMin + 60, 7 * 60, 8 * 60 + 15));
        int n1 = RoundTo5(Math.Clamp(sunsetMin - 30, n0 + 180, 19 * 60));
        int n2 = RoundTo5(Math.Clamp(sunsetMin + 45, n1 + 60, 20 * 60 + 15));
        int n3 = RoundTo5(Math.Max(21 * 60, n2 + 45));
        int n4 = RoundTo5(Math.Clamp(Math.Max(23 * 60, n3 + 60), n3 + 30, 23 * 60 + 55));

        return new[] { n0, n1, n2, n3, n4 };
    }

    /// <summary>
    /// Returns a 5-point schedule with Shanghai seasonal timestamps applied for the given date
    /// while preserving each node's Brightness and Kelvin values.
    /// </summary>
    public static List<SchedulePoint> ApplySeasonalSolarTimes(IReadOnlyList<SchedulePoint> source, DateTime date)
    {
        var ordered = source.OrderBy(p => p.TotalMinutes).ToList();
        if (ordered.Count != 5)
        {
            return ordered.Select(p => new SchedulePoint
            {
                Hour = p.Hour,
                Minute = p.Minute,
                Brightness = p.Brightness,
                Kelvin = p.Kelvin
            }).ToList();
        }

        int[] mins = ComputeSeasonalNodeMinutes(date);
        var result = new List<SchedulePoint>(5);
        for (int i = 0; i < 5; i++)
        {
            result.Add(new SchedulePoint
            {
                Hour = mins[i] / 60,
                Minute = mins[i] % 60,
                Brightness = ordered[i].Brightness,
                Kelvin = ordered[i].Kelvin
            });
        }

        return result;
    }

    /// <summary>
    /// Returns true if the 5 schedule points match Shanghai's seasonal node timestamps for the given date.
    /// </summary>
    public static bool MatchesSeasonalTimes(IReadOnlyList<SchedulePoint> points, DateTime date)
    {
        if (points.Count != 5) return false;
        int[] expected = ComputeSeasonalNodeMinutes(date);
        var ordered = points.OrderBy(p => p.TotalMinutes).ToList();
        for (int i = 0; i < 5; i++)
        {
            if (ordered[i].TotalMinutes != expected[i])
            {
                return false;
            }
        }

        return true;
    }

    private static int RoundTo5(int minutes) => (int)Math.Round(minutes / 5.0) * 5;
}
