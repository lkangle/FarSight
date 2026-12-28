using FarSight.Core.Abstractions;
using FarSight.Core.Models;

namespace FarSight.Core.Engine;

/// <summary>
/// Smart 20-20-20 eye-care state machine designed for programmers.
/// Completely decoupled from UI/Win32 so it can be unit-tested deterministically.
/// </summary>
public sealed class EyeCareEngine
{
    private readonly IClock _clock;
    private readonly IPresenceSensor _presenceSensor;
    private AppSettings _settings;

    private EyeCareState _state = EyeCareState.Working;
    private int _workSeconds;
    private int _longBreakWorkSeconds;
    private bool _isCurrentCycleLongBreak;
    private int _naturalAwayTotalSeconds;
    private int _continuousStreakSeconds;
    private DateTime? _streakStartTime;
    private int _restElapsedSeconds;
    private int _breakRemainingSeconds;
    private int _snoozeRemainingSeconds;
    private int _smartDelaySeconds;
    private bool _restCompletedDuringCurrentIdle;
    private bool _dndLoggedForCurrentCycle;
    private string? _lastDndReason;
    private double _idleOffsetSeconds;
    private DateTime? _lastTickTime;
    private int _awayOffScreenSeconds;

    public EyeCareEngine(AppSettings settings, IClock clock, IPresenceSensor? presenceSensor = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _presenceSensor = presenceSensor ?? new NullPresenceSensor();
    }

    public event Action<EngineStatus>? StatusChanged;
    public event Action<UsageEvent>? EventRecorded;
    public event Action? ReminderTriggered;
    public event Action? ReminderDismissed;
    public event Action? BreakStarted;
    public event Action<bool>? BreakEnded;
    public event Action<int, DateTime, DateTime>? StreakCompleted;
    public event Action<DateTime, ActivityCategory, string?>? ActiveSecondTicked;

    public EngineStatus CurrentStatus => BuildStatus(_clock.Now);

    public void UpdateSettings(AppSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        EmitStatus(_clock.Now);
    }

    public void Tick(ActivitySnapshot snapshot)
    {
        var now = _clock.Now;
        int workTarget = Math.Max(60, _settings.WorkIntervalMinutes * 60);
        int breakTarget = Math.Max(5, _settings.BreakDurationSeconds);
        int idleResetTarget = Math.Max(breakTarget, _settings.AutoIdleResetSeconds);
        int longWorkTarget = Math.Max(workTarget, _settings.LongBreakIntervalMinutes * 60);
        int longBreakTarget = Math.Max(60, _settings.LongBreakDurationMinutes * 60);
        int longAwayResetTarget = Math.Max(60, _settings.LongBreakAwayResetMinutes * 60);
        int leadSeconds = _settings.SmartTypingDelayMaxSeconds > 0
            ? 0
            : Math.Clamp(_settings.ReminderLeadSeconds, 0, Math.Max(0, workTarget - 10));

        // 0. Detect system sleep / hibernate / suspend-resume via wall-clock gap between ticks
        DateTime? prevTickTime = _lastTickTime;
        double wallGapSeconds = prevTickTime.HasValue ? (now - prevTickTime.Value).TotalSeconds : 0.0;
        _lastTickTime = now;

        if (wallGapSeconds >= 30.0)
        {
            _idleOffsetSeconds = 0;
            _awayOffScreenSeconds += (int)Math.Round(wallGapSeconds);

            if (wallGapSeconds >= breakTarget)
            {
                if (_state == EyeCareState.Reminding)
                {
                    ReminderDismissed?.Invoke();
                }
                else if (_state == EyeCareState.OnBreak)
                {
                    _breakRemainingSeconds = 0;
                    _isCurrentCycleLongBreak = false;
                    BreakEnded?.Invoke(false);
                }

                FinalizeStreak(prevTickTime ?? now);
                _workSeconds = 0;
                _smartDelaySeconds = 0;
                _dndLoggedForCurrentCycle = false;
                if (_state != EyeCareState.ManuallyPaused)
                {
                    _state = EyeCareState.Working;
                }
            }

            if (_awayOffScreenSeconds >= longAwayResetTarget)
            {
                _longBreakWorkSeconds = 0;
                _isCurrentCycleLongBreak = false;
            }
        }

        // 1. Manually paused: do nothing except keep status fresh
        if (_state == EyeCareState.ManuallyPaused)
        {
            EmitStatus(now);
            return;
        }

        // 2. Active guided break countdown
        if (_state == EyeCareState.OnBreak)
        {
            _breakRemainingSeconds--;
            if (_breakRemainingSeconds <= 0)
            {
                CompleteGuidedBreak(now);
            }
            EmitStatus(now);
            return;
        }

        // 3. Session locked (Win+L / monitor power-off) -> guaranteed micro-break rest, and resets long break once away >= LongBreakAwayResetMinutes
        if (snapshot.IsSessionLocked)
        {
            _idleOffsetSeconds = 0;
            if (_state == EyeCareState.Reminding)
            {
                ReminderDismissed?.Invoke();
            }

            _naturalAwayTotalSeconds++;
            _awayOffScreenSeconds++;

            if (_awayOffScreenSeconds >= longAwayResetTarget && _longBreakWorkSeconds > 0)
            {
                _longBreakWorkSeconds = 0;
                _isCurrentCycleLongBreak = false;
            }

            if (!_restCompletedDuringCurrentIdle)
            {
                _state = EyeCareState.PossibleRest;
                _restElapsedSeconds++;
                if (_restElapsedSeconds >= breakTarget)
                {
                    CompleteNaturalRest(now, UsageEventType.LockRestCompleted, "锁屏自动休息");
                }
            }
            EmitStatus(now);
            return;
        }

        // Session is unlocked and display is on -> clear off-screen lock/sleep accumulator
        _awayOffScreenSeconds = 0;

        // 4. Optional presence sensor override (future camera hook)
        PresenceReading presence = _presenceSensor.IsEnabled
            ? _presenceSensor.ReadPresence()
            : new PresenceReading(PresenceState.Unknown, null, null);

        bool sensorConfirmsAway = presence.State is PresenceState.Away or PresenceState.LookingAway;
        bool sensorConfirmsLookingAtScreen = presence.State == PresenceState.Present;

        // 5. Determine whether the user has genuinely walked away (NO noisy 5s mid-pause while reading code/docs!)
        // When passiveWatching (video audio / fullscreen / meeting) is active, anchor _idleOffsetSeconds to
        // snapshot.IdleSeconds so that if a video pauses or switches episodes after 15 min without mouse input,
        // the full AutoIdleResetSeconds (120s) grace period still counts from when playback stopped—not 1s!
        bool passiveWatching = snapshot.IsAudioPlaying || snapshot.IsFullscreenApp || snapshot.IsMeetingActive;
        if (snapshot.IdleSeconds < _idleOffsetSeconds)
        {
            _idleOffsetSeconds = 0;
        }
        if (passiveWatching || sensorConfirmsLookingAtScreen)
        {
            _idleOffsetSeconds = snapshot.IdleSeconds;
        }
        double effectiveIdleSeconds = Math.Max(0.0, snapshot.IdleSeconds - _idleOffsetSeconds);
        bool reachedIdleReset = effectiveIdleSeconds >= idleResetTarget && !passiveWatching && !sensorConfirmsLookingAtScreen;

        if (sensorConfirmsAway)
        {
            _naturalAwayTotalSeconds++;

            if (!_restCompletedDuringCurrentIdle)
            {
                if (_state != EyeCareState.Reminding && _state != EyeCareState.Snoozed)
                {
                    _state = EyeCareState.PossibleRest;
                }
                _restElapsedSeconds++;
                if (_restElapsedSeconds >= breakTarget)
                {
                    if (_state == EyeCareState.Reminding) ReminderDismissed?.Invoke();
                    CompleteNaturalRest(now, UsageEventType.AutoRestCompleted, "离座/移开视线自动休息");
                }
            }
            else
            {
                _state = EyeCareState.PossibleRest;
            }

            EmitStatus(now);
            return;
        }

        if (reachedIdleReset)
        {
            if (!_restCompletedDuringCurrentIdle)
            {
                if (_state == EyeCareState.Reminding)
                {
                    ReminderDismissed?.Invoke();
                }

                // Credit the full idleResetTarget span already spent away and roll back the (idleResetTarget - 1)
                // preceding ticks that had been counted before IdleSeconds hit idleResetTarget.
                int rollbackSec = Math.Max(0, idleResetTarget - 1);
                _naturalAwayTotalSeconds = idleResetTarget;
                _restElapsedSeconds = idleResetTarget;
                _continuousStreakSeconds = Math.Max(0, _continuousStreakSeconds - rollbackSec);
                _longBreakWorkSeconds = Math.Max(0, _longBreakWorkSeconds - rollbackSec);

                DateTime trueDeparture = now.AddSeconds(-idleResetTarget);
                CompleteNaturalRest(
                    trueDeparture,
                    UsageEventType.AutoRestCompleted,
                    $"键鼠闲置 {idleResetTarget}s 自动休息");
            }
            else
            {
                _naturalAwayTotalSeconds++;
                _restElapsedSeconds++;
                _state = EyeCareState.PossibleRest;
            }

            EmitStatus(now);
            return;
        }

        // User is actively using or watching the screen
        _restElapsedSeconds = 0;
        _naturalAwayTotalSeconds = 0;
        _restCompletedDuringCurrentIdle = false;

        // Track active eye usage, continuous streak, and hourly long-break budget
        if (_streakStartTime == null)
        {
            _streakStartTime = now;
        }
        _continuousStreakSeconds++;
        if (_settings.EnableLongBreak)
        {
            _longBreakWorkSeconds = Math.Min(_longBreakWorkSeconds + 1, longWorkTarget);
        }
        ActiveSecondTicked?.Invoke(now, snapshot.ForegroundCategory, snapshot.ForegroundProcessName);

        // 6. Meeting / Fullscreen Do-Not-Disturb
        bool dndActive = _settings.EnableMeetingAndFullscreenDnd &&
                         (snapshot.IsMeetingActive || snapshot.IsFullscreenApp);

        if (dndActive)
        {
            _lastDndReason = snapshot.DndReason ?? (snapshot.IsMeetingActive ? "会议中" : "全屏模式");
            if (_state == EyeCareState.Reminding)
            {
                ReminderDismissed?.Invoke();
            }

            _workSeconds = Math.Min(_workSeconds + 1, workTarget);
            if (_workSeconds >= workTarget && !_dndLoggedForCurrentCycle)
            {
                _dndLoggedForCurrentCycle = true;
                RecordEvent(UsageEventType.DndDeferred, workSec: _workSeconds, category: snapshot.ForegroundCategory, processName: snapshot.ForegroundProcessName, note: _lastDndReason);
            }

            _state = EyeCareState.DndPaused;
            EmitStatus(now);
            return;
        }

        _lastDndReason = null;

        // 7. Snooze countdown
        if (_state == EyeCareState.Snoozed)
        {
            _snoozeRemainingSeconds--;
            if (_snoozeRemainingSeconds <= 0)
            {
                bool isLong = _isCurrentCycleLongBreak || (_settings.EnableLongBreak && _longBreakWorkSeconds >= longWorkTarget);
                TriggerReminder(now, snapshot.ForegroundCategory, snapshot.ForegroundProcessName, isLong);
            }
            EmitStatus(now);
            return;
        }

        // 8. Already reminding -> keep advancing work countdown smoothly to workTarget during 15s lead window
        if (_state == EyeCareState.Reminding)
        {
            _workSeconds = Math.Min(_workSeconds + 1, workTarget);
            EmitStatus(now);
            return;
        }

        // 9. Normal working progression
        _state = EyeCareState.Working;
        _workSeconds++;

        int workTriggerThreshold = Math.Max(1, workTarget - leadSeconds);
        int longTriggerThreshold = Math.Max(1, longWorkTarget - leadSeconds);
        bool longBreakDue = _settings.EnableLongBreak && _longBreakWorkSeconds >= longTriggerThreshold;
        if (_workSeconds >= workTriggerThreshold || longBreakDue)
        {
            // Optional legacy smart typing delay (default 0)
            bool activelyTyping = snapshot.IdleSeconds < 3.0;
            if (activelyTyping && _smartDelaySeconds < _settings.SmartTypingDelayMaxSeconds)
            {
                _smartDelaySeconds++;
            }
            else
            {
                TriggerReminder(now, snapshot.ForegroundCategory, snapshot.ForegroundProcessName, longBreakDue);
            }
        }

        EmitStatus(now);
    }

    public void StartBreakNow()
    {
        var now = _clock.Now;
        if (_state == EyeCareState.OnBreak)
        {
            return;
        }

        if (_state == EyeCareState.Reminding)
        {
            ReminderDismissed?.Invoke();
        }

        _state = EyeCareState.OnBreak;
        _breakRemainingSeconds = _isCurrentCycleLongBreak
            ? Math.Max(60, _settings.LongBreakDurationMinutes * 60)
            : Math.Max(5, _settings.BreakDurationSeconds);
        _smartDelaySeconds = 0;
        RecordEvent(UsageEventType.BreakStarted, workSec: _workSeconds, note: _isCurrentCycleLongBreak ? "LongBreak" : "MicroBreak");
        BreakStarted?.Invoke();
        EmitStatus(now);
    }

    public void CancelBreak()
    {
        var now = _clock.Now;
        if (_state != EyeCareState.OnBreak)
        {
            return;
        }

        int totalBreakSec = _isCurrentCycleLongBreak
            ? Math.Max(60, _settings.LongBreakDurationMinutes * 60)
            : Math.Max(5, _settings.BreakDurationSeconds);
        int elapsed = Math.Max(0, totalBreakSec - _breakRemainingSeconds);
        bool wasLong = _isCurrentCycleLongBreak;
        _state = EyeCareState.Working;
        _breakRemainingSeconds = 0;
        _isCurrentCycleLongBreak = false;
        if (wasLong)
        {
            _longBreakWorkSeconds = 0;
            _workSeconds = 0;
        }
        else
        {
            // Give user a short 2-minute buffer rather than immediately re-popping on cancel
            int workTarget = Math.Max(60, _settings.WorkIntervalMinutes * 60);
            _workSeconds = Math.Max(0, workTarget - 120);
        }
        RecordEvent(UsageEventType.BreakCancelled, workSec: _workSeconds, restSec: elapsed, note: wasLong ? "LongBreak" : "MicroBreak");
        BreakEnded?.Invoke(false);
        EmitStatus(now);
    }

    public void SnoozeReminder(int? minutes = null)
    {
        var now = _clock.Now;
        int snoozeMin = Math.Max(1, minutes ?? _settings.SnoozeMinutes);
        if (_state == EyeCareState.Reminding)
        {
            ReminderDismissed?.Invoke();
        }

        _state = EyeCareState.Snoozed;
        _snoozeRemainingSeconds = snoozeMin * 60;
        _smartDelaySeconds = 0;
        RecordEvent(UsageEventType.ReminderSnoozed, workSec: _workSeconds, note: $"+{snoozeMin}m");
        EmitStatus(now);
    }

    public void SkipCycle()
    {
        var now = _clock.Now;
        if (_state == EyeCareState.Reminding)
        {
            ReminderDismissed?.Invoke();
        }

        bool wasLong = _isCurrentCycleLongBreak;
        RecordEvent(UsageEventType.ReminderSkipped, workSec: _workSeconds, note: wasLong ? "LongBreak" : "MicroBreak");
        _workSeconds = 0;
        if (wasLong)
        {
            _longBreakWorkSeconds = 0;
            _isCurrentCycleLongBreak = false;
        }
        _smartDelaySeconds = 0;
        _dndLoggedForCurrentCycle = false;
        _state = EyeCareState.Working;
        // Note: intentionally do NOT reset _continuousStreakSeconds when skipped,
        // so monthly reports accurately see true uninterrupted screen time!
        EmitStatus(now);
    }

    public void TogglePause()
    {
        var now = _clock.Now;
        if (_state == EyeCareState.ManuallyPaused)
        {
            _state = EyeCareState.Working;
            RecordEvent(UsageEventType.TimerResumed, workSec: _workSeconds);
        }
        else
        {
            if (_state == EyeCareState.Reminding)
            {
                ReminderDismissed?.Invoke();
            }
            if (_state == EyeCareState.OnBreak)
            {
                BreakEnded?.Invoke(false);
            }
            _state = EyeCareState.ManuallyPaused;
            RecordEvent(UsageEventType.TimerPaused, workSec: _workSeconds);
        }
        EmitStatus(now);
    }

    public void FlushOpenStreak()
    {
        FinalizeStreak(_clock.Now);
    }

    private void TriggerReminder(DateTime now, ActivityCategory category, string? processName, bool isLongBreak)
    {
        _state = EyeCareState.Reminding;
        _isCurrentCycleLongBreak = isLongBreak;
        _smartDelaySeconds = 0;
        _dndLoggedForCurrentCycle = false;
        RecordEvent(
            UsageEventType.ReminderShown,
            workSec: isLongBreak ? _longBreakWorkSeconds : _workSeconds,
            category: category,
            processName: processName,
            note: isLongBreak ? "LongBreak" : "MicroBreak");
        ReminderTriggered?.Invoke();
    }

    private void CompleteGuidedBreak(DateTime now)
    {
        bool wasLong = _isCurrentCycleLongBreak;
        int breakSec = wasLong
            ? Math.Max(60, _settings.LongBreakDurationMinutes * 60)
            : Math.Max(5, _settings.BreakDurationSeconds);
        FinalizeStreak(now);
        RecordEvent(
            wasLong ? UsageEventType.LongBreakCompleted : UsageEventType.BreakCompleted,
            workSec: wasLong ? _longBreakWorkSeconds : _workSeconds,
            restSec: breakSec,
            note: wasLong ? "LongBreak" : "MicroBreak");
        _workSeconds = 0;
        if (wasLong)
        {
            _longBreakWorkSeconds = 0;
            _isCurrentCycleLongBreak = false;
        }
        _breakRemainingSeconds = 0;
        _smartDelaySeconds = 0;
        _dndLoggedForCurrentCycle = false;
        _state = EyeCareState.Working;
        BreakEnded?.Invoke(true);
    }

    private void CompleteNaturalRest(DateTime now, UsageEventType eventType, string note)
    {
        bool hadMeaningfulWork = _workSeconds >= 60 || _continuousStreakSeconds >= 60;
        int prevWork = _workSeconds;
        int restSec = _restElapsedSeconds;

        FinalizeStreak(now);
        _workSeconds = 0;
        _smartDelaySeconds = 0;
        _dndLoggedForCurrentCycle = false;
        _restCompletedDuringCurrentIdle = true;
        _state = EyeCareState.PossibleRest;

        if (hadMeaningfulWork)
        {
            RecordEvent(eventType, workSec: prevWork, restSec: restSec, note: note);
        }
    }

    private void FinalizeStreak(DateTime now)
    {
        if (_continuousStreakSeconds >= 60 && _streakStartTime.HasValue)
        {
            var start = _streakStartTime.Value;
            StreakCompleted?.Invoke(_continuousStreakSeconds, start, now);
            if (_continuousStreakSeconds >= 30 * 60)
            {
                RecordEvent(
                    UsageEventType.LongStreakEnded,
                    workSec: _continuousStreakSeconds,
                    note: $"{start:HH:mm}-{now:HH:mm}");
            }
        }
        _continuousStreakSeconds = 0;
        _streakStartTime = null;
    }

    private void RecordEvent(
        UsageEventType type,
        int? workSec = null,
        int? restSec = null,
        ActivityCategory? category = null,
        string? processName = null,
        string? note = null)
    {
        EventRecorded?.Invoke(new UsageEvent
        {
            Timestamp = _clock.NowOffset,
            Type = type,
            WorkSeconds = workSec,
            RestSeconds = restSec,
            Category = category,
            ProcessName = processName,
            Note = note
        });
    }

    private void EmitStatus(DateTime now) => StatusChanged?.Invoke(BuildStatus(now));

    private EngineStatus BuildStatus(DateTime now) => new(
        State: _state,
        WorkSeconds: _workSeconds,
        WorkTargetSeconds: Math.Max(60, _settings.WorkIntervalMinutes * 60),
        BreakRemainingSeconds: _breakRemainingSeconds,
        BreakTotalSeconds: _isCurrentCycleLongBreak
            ? Math.Max(60, _settings.LongBreakDurationMinutes * 60)
            : Math.Max(5, _settings.BreakDurationSeconds),
        RestElapsedSeconds: _restElapsedSeconds,
        SnoozeRemainingSeconds: _snoozeRemainingSeconds,
        CurrentContinuousStreakSeconds: _continuousStreakSeconds,
        DndReason: _lastDndReason,
        Timestamp: now,
        IsLongBreakActive: _isCurrentCycleLongBreak,
        LongBreakWorkSeconds: _longBreakWorkSeconds,
        LongBreakTargetSeconds: Math.Max(60, _settings.LongBreakIntervalMinutes * 60));
}
