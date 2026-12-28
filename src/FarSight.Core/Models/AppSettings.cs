namespace FarSight.Core.Models;

public sealed class AppSettings
{
    // 20-20-20 Eye Care Engine
    public int WorkIntervalMinutes { get; set; } = 20;
    public int BreakDurationSeconds { get; set; } = 20;
    public int SnoozeMinutes { get; set; } = 5;

    // Dual-tier OSHA / HSE / AOA Hourly Long Break (e.g., 5 min away from screen every 60 min)
    public bool EnableLongBreak { get; set; } = true;
    public int LongBreakIntervalMinutes { get; set; } = 60;
    public int LongBreakDurationMinutes { get; set; } = 5;
    /// <summary>
    /// Minutes spent away via PC sleep/hibernate or screen lock/power-off before resetting the long-break accumulator.
    /// Does NOT reset on normal keyboard/mouse idle so reading or watching silently never accidentally clears long-break progress.
    /// </summary>
    public int LongBreakAwayResetMinutes { get; set; } = 10;

    /// <summary>
    /// Continuous keyboard/mouse idle seconds (when no audio/fullscreen DND) before treating as genuine away & resetting micro-break.
    /// Default 120s (2 minutes) with zero mid-idle pausing so reading code/docs is never misclassified as rest.
    /// </summary>
    public int AutoIdleResetSeconds { get; set; } = 120;

    /// <summary>
    /// Seconds before the interval completes to show the non-activating top countdown pill (default 15s -> fullscreen at exact 20:00).
    /// </summary>
    public int ReminderLeadSeconds { get; set; } = 15;

    /// <summary>
    /// Max extra seconds to wait for a brief typing pause when 20-min threshold is reached.
    /// Default 0 because ReminderPillWindow is non-activating (WS_EX_NOACTIVATE) and never steals focus.
    /// </summary>
    public int SmartTypingDelayMaxSeconds { get; set; } = 0;

    public bool EnableMeetingAndFullscreenDnd { get; set; } = true;
    public bool DimMonitorDuringBreak { get; set; } = true;
    public int BreakDimDeltaPercent { get; set; } = 15;
    public bool PlayBreakEndChime { get; set; } = true;
    public bool AutoStartWithWindows { get; set; } = false;
    public bool AutoCheckUpdates { get; set; } = true;
    public DateTimeOffset? LastUpdateCheckUtc { get; set; }

    // Appearance Theme: Auto (day 07:00-19:30 / night 19:30-07:00) | Light | Dark
    public string ThemeMode { get; set; } = "Auto";

    // Display Brightness & Windows Native Night Light Color Temperature Schedule
    public bool AutoDisplayScheduleEnabled { get; set; } = true;
    /// <summary>
    /// Automatically adapts the 5 schedule node times across all four seasons using Shanghai solar times
    /// (31.23°N, 121.47°E, UTC+8) while preserving user Brightness and Kelvin preferences.
    /// </summary>
    public bool AutoSeasonalSolarEnabled { get; set; } = true;
    /// <summary>
    /// Controls Windows 10/11 native Night Light (DWM Hardware CTM) for zero MPO mouse lag and universal compatibility.
    /// </summary>
    public bool EnableColorTempGamma { get; set; } = true;
    public string ActiveDisplayPreset { get; set; } = "Auto"; // Auto | Office | Evening | Night | Custom
    public int ManualBrightness { get; set; } = 58;
    public int ManualKelvin { get; set; } = 5600;
    public List<SchedulePoint> DisplaySchedule { get; set; } = CreateDefaultSchedule();

    // Meeting / DND process names (case-insensitive, without .exe)
    public List<string> MeetingProcessNames { get; set; } = CreateDefaultMeetingProcesses();

    // Pure music player process names ignored when detecting video playback during idle rest
    public List<string> IgnoredMusicProcessNames { get; set; } = CreateDefaultMusicProcesses();

    public static List<string> CreateDefaultMeetingProcesses() => new()
    {
        "wemeetapp",
        "TencentMeeting",
        "Feishu",
        "Lark",
        "Zoom",
        "Teams",
        "ms-teams",
        "DingTalk",
        "obs64"
    };

    public static List<string> CreateDefaultMusicProcesses() => new()
    {
        "cloudmusic",
        "QQMusic",
        "SodaMusic",
        "KuGou",
        "KwMusic",
        "Ximalaya",
        "咪咕音乐",
        "Spotify",
        "AppleMusic",
        "iTunes",
        "lx-music-desktop",
        "MusicFree",
        "YesPlayMusic",
        "Listen1",
        "foobar2000",
        "MusicBee",
        "AIMP",
        "Cider"
    };

    // Optional user context note for local usage summary exports
    public string LlmUserProfileNote { get; set; } =
        "长期高频盯屏的桌面电脑用户，目标是落实 20-20-20 远眺、减少连续长时间盯屏并优化夜间屏幕亮度与色温。";

    /// <summary>
    /// Evidence-based 4-stage circadian schedule (Sunrise / Sunset / Night / Late Night) with
    /// automatic 60-minute smooth transitions between plateaus (aligned with f.lux &amp; Brown et al. 2022).
    /// </summary>
    public static List<SchedulePoint> CreateDefaultSchedule() => new()
    {
        new SchedulePoint { Hour = 6, Minute = 30, Brightness = 68, Kelvin = 6500 },
        new SchedulePoint { Hour = 18, Minute = 0, Brightness = 58, Kelvin = 5800 },
        new SchedulePoint { Hour = 21, Minute = 0, Brightness = 52, Kelvin = 5300 },
        new SchedulePoint { Hour = 23, Minute = 0, Brightness = 45, Kelvin = 4800 }
    };

    /// <summary>
    /// Builds a first-run 4-stage schedule anchored to the user's current monitor brightness so launching
    /// FarSight for the first time NEVER unexpectedly brightens their screen.
    /// </summary>
    public static List<SchedulePoint> CreateAdaptiveSchedule(int currentMonitorBrightness)
    {
        int cur = Math.Clamp(currentMonitorBrightness, 15, 100);
        if (cur >= 68)
        {
            return CreateDefaultSchedule();
        }

        int day = cur;
        int sunset = Math.Max(15, (int)Math.Round(day * 0.85));
        int night = Math.Max(15, (int)Math.Round(day * 0.76));
        int lateNight = Math.Max(15, (int)Math.Round(day * 0.66));

        return new()
        {
            new SchedulePoint { Hour = 6, Minute = 30, Brightness = day, Kelvin = 6500 },
            new SchedulePoint { Hour = 18, Minute = 0, Brightness = sunset, Kelvin = 5800 },
            new SchedulePoint { Hour = 21, Minute = 0, Brightness = night, Kelvin = 5300 },
            new SchedulePoint { Hour = 23, Minute = 0, Brightness = lateNight, Kelvin = 4800 }
        };
    }

    /// <summary>
    /// Migrates legacy 5-node schedules (which had a redundant daytime-end inflection point)
    /// into the cleaner 4-stage plateau schedule while preserving custom brightness/kelvin preferences.
    /// </summary>
    public static List<SchedulePoint> MigrateLegacy5To4(IReadOnlyList<SchedulePoint> legacy)
    {
        var ordered = legacy.OrderBy(p => p.TotalMinutes).ToList();
        if (ordered.Count != 5) return ordered;
        return new()
        {
            new SchedulePoint { Hour = 6, Minute = 30, Brightness = ordered[0].Brightness, Kelvin = ordered[0].Kelvin },
            new SchedulePoint { Hour = 18, Minute = 0, Brightness = ordered[2].Brightness, Kelvin = ordered[2].Kelvin },
            new SchedulePoint { Hour = 21, Minute = 0, Brightness = ordered[3].Brightness, Kelvin = ordered[3].Kelvin },
            new SchedulePoint { Hour = 23, Minute = 0, Brightness = ordered[4].Brightness, Kelvin = ordered[4].Kelvin }
        };
    }
}

public sealed class SchedulePoint
{
    public int Hour { get; set; }
    public int Minute { get; set; }
    public int Brightness { get; set; } // 0..100
    public int Kelvin { get; set; }     // 2700..6500

    public int TotalMinutes => Math.Clamp(Hour, 0, 23) * 60 + Math.Clamp(Minute, 0, 59);
    public string TimeLabel => $"{Hour:D2}:{Minute:D2}";
}
