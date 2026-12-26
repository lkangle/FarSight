namespace FarSight.Core.Models;

public enum ActivityCategory
{
    Unknown,
    Coding,
    BrowserAndDocs,
    MeetingAndMedia,
    Communication,
    Other
}

public enum UsageEventType
{
    AppStarted,
    AppStopped,
    ReminderShown,
    BreakStarted,
    BreakCompleted,
    BreakCancelled,
    AutoRestCompleted,
    LockRestCompleted,
    ReminderSnoozed,
    ReminderSkipped,
    DndDeferred,
    ManualBrightnessChanged,
    ManualKelvinChanged,
    PresetChanged,
    LongStreakEnded,
    AppFocusSession,
    TimerPaused,
    TimerResumed,
    NightLightToggled,
    SettingsChanged,
    LongBreakCompleted
}

public sealed class UsageEvent
{
    public DateTimeOffset Timestamp { get; set; }
    public UsageEventType Type { get; set; }
    public int? WorkSeconds { get; set; }
    public int? RestSeconds { get; set; }
    public int? Brightness { get; set; }
    public int? Kelvin { get; set; }
    public ActivityCategory? Category { get; set; }
    public string? ProcessName { get; set; }
    public string? Note { get; set; }
}

public sealed class DailySummary
{
    public string Date { get; set; } = string.Empty; // yyyy-MM-dd
    public int ActiveSeconds { get; set; }
    public int LateNightActiveSeconds { get; set; } // >= 22:00 or < 05:00
    public string? FirstActiveTime { get; set; }    // HH:mm
    public string? LastActiveTime { get; set; }     // HH:mm

    public int[] HourlyActiveSeconds { get; set; } = new int[24];

    // Continuous screen-time streak metrics (high signal for myopia fatigue)
    public int LongestStreakSeconds { get; set; }
    public string? LongestStreakWindow { get; set; } // e.g. "14:05-15:18"
    public int StreaksOver30Min { get; set; }
    public int StreaksOver45Min { get; set; }

    // 20-20-20 adherence metrics
    public int RemindersShown { get; set; }
    public int BreaksCompleted { get; set; }
    public int LongBreaksCompleted { get; set; }
    public int BreaksCancelled { get; set; }
    public int AutoRestsCompleted { get; set; }
    public int LockRestsCompleted { get; set; }
    public int RemindersSnoozed { get; set; }
    public int RemindersSkipped { get; set; }
    public int DndDeferredCount { get; set; }
    public int ManualPauseCount { get; set; }
    public int NightLightToggleCount { get; set; }

    // Optical exposure metrics (sampled during active seconds)
    public long DayBrightnessSum { get; set; }
    public int DayOpticalSamples { get; set; }
    public long NightBrightnessSum { get; set; }
    public long NightKelvinSum { get; set; }
    public int NightOpticalSamples { get; set; }
    public int NightHighBrightnessSeconds { get; set; } // After 19:30 with brightness > 55%
    public int ManualBrightnessOverrides { get; set; }

    // Coarse app category seconds (privacy-safe: no window titles)
    public Dictionary<string, int> CategorySeconds { get; set; } = new();

    // Per-process active seconds & switch counts (process executable name only, zero window titles/URLs)
    public Dictionary<string, int> ProcessSeconds { get; set; } = new();
    public Dictionary<string, int> ProcessSwitches { get; set; } = new();
    public int ContextSwitchCount { get; set; }

    public double ActiveMinutes => Math.Round(ActiveSeconds / 60.0, 1);
    public double LateNightMinutes => Math.Round(LateNightActiveSeconds / 60.0, 1);
    public double LongestStreakMinutes => Math.Round(LongestStreakSeconds / 60.0, 1);
    public double? AvgDayBrightness => DayOpticalSamples > 0 ? Math.Round((double)DayBrightnessSum / DayOpticalSamples, 1) : null;
    public double? AvgNightBrightness => NightOpticalSamples > 0 ? Math.Round((double)NightBrightnessSum / NightOpticalSamples, 1) : null;
    public int? AvgNightKelvin => NightOpticalSamples > 0 ? (int)Math.Round((double)NightKelvinSum / NightOpticalSamples) : null;
    public double NightHighBrightnessMinutes => Math.Round(NightHighBrightnessSeconds / 60.0, 1);
}
