namespace FarSight.Core.Models;

public enum EyeCareState
{
    Working,
    PossibleRest,
    Reminding,
    OnBreak,
    Snoozed,
    DndPaused,
    ManuallyPaused
}

public enum PresenceState
{
    Unknown,
    Present,
    Away,
    LookingAway
}

public sealed record PresenceReading(
    PresenceState State,
    double? EstimatedDistanceCm,
    double? Confidence);

public sealed record ActivitySnapshot(
    double IdleSeconds,
    bool IsSessionLocked,
    bool IsAudioPlaying,
    bool IsFullscreenApp,
    bool IsMeetingActive,
    ActivityCategory ForegroundCategory,
    string? DndReason = null,
    string? ForegroundProcessName = null);

public sealed record MonitorInfo(
    string Name,
    int MinBrightness,
    int CurrentBrightness,
    int MaxBrightness,
    bool SupportsDdcCi);

public sealed record EngineStatus(
    EyeCareState State,
    int WorkSeconds,
    int WorkTargetSeconds,
    int BreakRemainingSeconds,
    int BreakTotalSeconds,
    int RestElapsedSeconds,
    int SnoozeRemainingSeconds,
    int CurrentContinuousStreakSeconds,
    string? DndReason,
    DateTime Timestamp,
    bool IsLongBreakActive = false,
    int LongBreakWorkSeconds = 0,
    int LongBreakTargetSeconds = 3600)
{
    public double WorkProgress => WorkTargetSeconds <= 0
        ? 0
        : Math.Clamp((double)WorkSeconds / WorkTargetSeconds, 0.0, 1.0);

    public int WorkRemainingSeconds => Math.Max(0, WorkTargetSeconds - WorkSeconds);
    public int LongBreakRemainingSeconds => Math.Max(0, LongBreakTargetSeconds - LongBreakWorkSeconds);
}

public sealed record DisplayTarget(int Brightness, int Kelvin, string SegmentLabel);
