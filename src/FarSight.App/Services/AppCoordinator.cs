using FarSight.Core.Abstractions;
using FarSight.Core.Engine;
using FarSight.Core.Models;
using FarSight.Core.Telemetry;
using Microsoft.Win32;

namespace FarSight.App.Services;

/// <summary>
/// Central application coordinator wiring the Core EyeCareEngine, Display Scheduler,
/// Windows Sensors, TelemetryStore, and WPF Views together on a lightweight background 1Hz timer.
/// </summary>
public sealed class AppCoordinator : IDisposable
{
    private readonly SettingsRepository _settingsRepo;
    private readonly SystemClock _clock = new();
    private readonly WindowsActivitySensor _activitySensor;
    private readonly DdcCiDisplayController _displayController;
    private readonly TelemetryStore _telemetryStore;
    private readonly EyeCareEngine _engine;
    private readonly Timer _tickTimer;
    private readonly object _tickLock = new();

    private AppSettings _settings;
    private int _tickCount;
    private string _currentScheduleLabel = "自动";
    private bool _disposed;

    public AppCoordinator(string? overrideDataDirectory = null, bool applyDisplayOnStart = true)
    {
        _settingsRepo = new SettingsRepository(overrideDataDirectory);
        bool isFirstRun = !_settingsRepo.HasExistingSettings;
        _displayController = new DdcCiDisplayController();

        _settings = _settingsRepo.Load();
        if (isFirstRun && _displayController.SupportsHardwareBrightness)
        {
            // Never brighten a new user's monitor above their current comfortable brightness on first launch
            _settings.DisplaySchedule = AppSettings.CreateAdaptiveSchedule(_displayController.CurrentBrightness);
            _settings.ManualBrightness = _displayController.CurrentBrightness;
            _settingsRepo.Save(_settings);
        }
        _settings.AutoStartWithWindows = AutoStartService.IsEnabled();

        _activitySensor = new WindowsActivitySensor(_settings.MeetingProcessNames, _settings.IgnoredMusicProcessNames);
        _telemetryStore = new TelemetryStore(_settingsRepo.LogsDirectory);
        _engine = new EyeCareEngine(_settings, _clock);

        _engine.StatusChanged += status => StatusUpdated?.Invoke(status);
        _engine.EventRecorded += ev => _telemetryStore.RecordEvent(ev);
        _engine.StreakCompleted += (sec, start, end) =>
        {
            _telemetryStore.EndActiveProcessSession();
            _telemetryStore.RecordStreak(sec, start, end);
        };
        _engine.ActiveSecondTicked += (now, cat, procName) =>
            _telemetryStore.RecordActiveSecond(now, cat, _displayController.CurrentBrightness, _displayController.CurrentKelvin, procName);

        _engine.ReminderTriggered += () => ReminderShown?.Invoke();
        _engine.ReminderDismissed += () => ReminderHidden?.Invoke();
        _engine.BreakStarted += OnBreakStarted;
        _engine.BreakEnded += OnBreakEnded;

        _telemetryStore.RecordEvent(new UsageEvent
        {
            Timestamp = _clock.NowOffset,
            Type = UsageEventType.AppStarted,
            Brightness = _displayController.CurrentBrightness,
            Kelvin = _displayController.CurrentKelvin,
            Note = GetPrimaryMonitorName()
        });

        if (applyDisplayOnStart)
        {
            ApplyDisplayPolicy(force: true, isStartup: true);
        }

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _tickTimer = new Timer(OnBackgroundTick, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    public event Action<EngineStatus>? StatusUpdated;
    public event Action? ReminderShown;
    public event Action? ReminderHidden;
    public event Action? BreakOverlayRequested;
    public event Action? BreakOverlayClosed;
    public event Action? DisplayStateChanged;
    public event Action<string>? ThemeModeChanged;

    public AppSettings Settings => _settings;
    public AppUpdateService Updater { get; } = new();
    public EngineStatus CurrentStatus => _engine.CurrentStatus;
    public int CurrentBrightness => _displayController.CurrentBrightness;
    public int CurrentKelvin => _displayController.CurrentKelvin;
    public bool SupportsHardwareBrightness => _displayController.SupportsHardwareBrightness;
    public bool SupportsNightLight => _displayController.SupportsNightLight;
    public bool IsNightLightEnabled => _displayController.IsNightLightEnabled;
    public int CurrentNightLightStrengthPercent => _displayController.CurrentNightLightStrengthPercent;
    public string CurrentScheduleLabel => _currentScheduleLabel;

    public void SetDisplayOff(bool isOff) => _activitySensor.SetDisplayOff(isOff);

    public void RefreshNightLightState() => _displayController.RefreshNightLightState();

    public void ToggleNightLight()
    {
        _displayController.RefreshNightLightState();
        bool next = !_displayController.IsNightLightEnabled;
        _displayController.SetNightLightEnabled(next);
        _telemetryStore.RecordEvent(new UsageEvent
        {
            Timestamp = _clock.NowOffset,
            Type = UsageEventType.NightLightToggled,
            Brightness = _displayController.CurrentBrightness,
            Kelvin = _displayController.CurrentKelvin,
            Note = next ? "On" : "Off"
        });
        DisplayStateChanged?.Invoke();
    }
    public string DataDirectory => _settingsRepo.DataDirectory;
    public string LogsDirectory => _settingsRepo.LogsDirectory;

    public string GetPrimaryMonitorName()
    {
        var first = _displayController.GetMonitors().FirstOrDefault();
        return first?.Name ?? "默认显示器";
    }

    public IReadOnlyList<MonitorInfo> GetMonitors() => _displayController.GetMonitors();

    public IReadOnlyList<string> GetRunningDesktopProcesses() => _activitySensor.GetRunningDesktopProcesses();

    public DailySummary GetTodaySummary() => _telemetryStore.GetTodaySummary(_clock.Now);

    public IReadOnlyList<DailySummary> LoadRecentSummaries(int days) =>
        _telemetryStore.LoadRecentDays(_clock.Now, days);

    public string BuildLlmPromptReport(int days)
    {
        var summaries = LoadRecentSummaries(days);
        return LlmReportGenerator.GeneratePromptMarkdown(summaries, _settings, days, _clock.Now);
    }

    public void StartBreakNow() => _engine.StartBreakNow();
    public void CancelBreak() => _engine.CancelBreak();
    public void SnoozeReminder(int? minutes = null) => _engine.SnoozeReminder(minutes);
    public void SkipCycle() => _engine.SkipCycle();
    public void TogglePause() => _engine.TogglePause();

    /// <summary>
    /// Live-drag preview for DDC/CI hardware brightness: coalesces on the background worker with ZERO UI block,
    /// ZERO disk write, and ZERO telemetry spam.
    /// </summary>
    public void PreviewManualBrightness(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        _settings.ActiveDisplayPreset = "Custom";
        _settings.AutoDisplayScheduleEnabled = false;
        _settings.ManualBrightness = percent;
        _currentScheduleLabel = "自定义";
        _displayController.SetBrightness(percent, immediate: true);
    }

    /// <summary>
    /// Live-drag preview for Win11 Night Light strength: writes PREVIEWING=true (~0.5ms on background worker)
    /// for butter-smooth real-time warmth shifting with ZERO disk write and ZERO telemetry spam.
    /// </summary>
    public void PreviewManualNightLightStrength(int strengthPercent)
    {
        strengthPercent = Math.Clamp(strengthPercent, 0, 100);
        int kelvin = NightLightBlobCodec.StrengthPercentToKelvin(strengthPercent);
        _settings.ActiveDisplayPreset = "Custom";
        _settings.AutoDisplayScheduleEnabled = false;
        _settings.ManualKelvin = kelvin;
        _currentScheduleLabel = "自定义";
        _displayController.SetNightLightStrengthAsync(strengthPercent, isPreviewing: true);
    }

    public void SetManualBrightness(int percent, bool saveToDisk = true, bool recordEvent = true)
    {
        percent = Math.Clamp(percent, 0, 100);
        _settings.ActiveDisplayPreset = "Custom";
        _settings.AutoDisplayScheduleEnabled = false;
        _settings.ManualBrightness = percent;
        _currentScheduleLabel = "自定义";

        _displayController.SetBrightness(percent, immediate: true);
        if (saveToDisk)
        {
            SaveSettingsAsync();
        }

        if (recordEvent)
        {
            _telemetryStore.RecordEvent(new UsageEvent
            {
                Timestamp = _clock.NowOffset,
                Type = UsageEventType.ManualBrightnessChanged,
                Brightness = percent,
                Kelvin = _displayController.CurrentKelvin
            });
        }
    }

    public void SetManualNightLightStrength(int strengthPercent, bool saveToDisk = true, bool recordEvent = true)
    {
        strengthPercent = Math.Clamp(strengthPercent, 0, 100);
        int kelvin = NightLightBlobCodec.StrengthPercentToKelvin(strengthPercent);
        _settings.ActiveDisplayPreset = "Custom";
        _settings.AutoDisplayScheduleEnabled = false;
        _settings.ManualKelvin = kelvin;
        _currentScheduleLabel = "自定义";

        // Commit final Night Light strength (PREVIEWING=false) + async disk persistence
        _displayController.SetNightLightStrengthAsync(strengthPercent, isPreviewing: false);
        if (saveToDisk)
        {
            SaveSettingsAsync();
        }

        if (recordEvent)
        {
            _telemetryStore.RecordEvent(new UsageEvent
            {
                Timestamp = _clock.NowOffset,
                Type = UsageEventType.ManualKelvinChanged,
                Brightness = _displayController.CurrentBrightness,
                Kelvin = kelvin
            });
        }
    }

    public void SetManualKelvin(int kelvin, bool saveToDisk = true, bool recordEvent = true)
    {
        kelvin = Math.Clamp(kelvin, NightLightBlobCodec.MinKelvin, NightLightBlobCodec.MaxKelvin);
        _settings.ActiveDisplayPreset = "Custom";
        _settings.AutoDisplayScheduleEnabled = false;
        _settings.ManualKelvin = kelvin;
        _currentScheduleLabel = "自定义";

        _displayController.SetColorTemperature(kelvin, immediate: true);
        if (saveToDisk)
        {
            SaveSettingsAsync();
        }

        if (recordEvent)
        {
            _telemetryStore.RecordEvent(new UsageEvent
            {
                Timestamp = _clock.NowOffset,
                Type = UsageEventType.ManualKelvinChanged,
                Brightness = _displayController.CurrentBrightness,
                Kelvin = kelvin
            });
        }
    }

    public void SelectDisplayPreset(string preset)
    {
        _settings.ActiveDisplayPreset = preset;
        _settings.AutoDisplayScheduleEnabled = preset == "Auto";
        SaveSettingsAsync();

        ApplyDisplayPolicy(force: true, notifyListeners: false);
        _telemetryStore.RecordEvent(new UsageEvent
        {
            Timestamp = _clock.NowOffset,
            Type = UsageEventType.PresetChanged,
            Brightness = _displayController.CurrentBrightness,
            Kelvin = _displayController.CurrentKelvin,
            Note = preset
        });
    }

    public void SetThemeMode(string themeMode)
    {
        if (themeMode != "Auto" && themeMode != "Light" && themeMode != "Dark")
        {
            themeMode = "Auto";
        }
        _settings.ThemeMode = themeMode;
        SaveSettingsAsync();
        ThemeModeChanged?.Invoke(themeMode);
    }

    public void MarkUpdateCheckedNow()
    {
        _settings.LastUpdateCheckUtc = DateTimeOffset.UtcNow;
        SaveSettingsAsync();
    }

    public void FlushBeforeExit()
    {
        lock (_tickLock)
        {
            _engine.FlushOpenStreak();
            _telemetryStore.EndActiveProcessSession();
        }
        try { _settingsRepo.Save(_settings); } catch { }
    }

    private void SaveSettingsAsync()
    {
        var snapshot = _settings;
        Task.Run(() =>
        {
            try { _settingsRepo.Save(snapshot); } catch { }
        });
    }

    public void SaveSettings(AppSettings updated, bool applyDisplay = true)
    {
        bool autoStartChanged = _settings.AutoStartWithWindows != updated.AutoStartWithWindows;
        _settings = updated;
        if (autoStartChanged)
        {
            bool enableAutoStart = _settings.AutoStartWithWindows;
            Task.Run(() =>
            {
                try { AutoStartService.SetEnabled(enableAutoStart); } catch { }
            });
        }
        _activitySensor.UpdateProcessRules(_settings.MeetingProcessNames, _settings.IgnoredMusicProcessNames);
        _engine.UpdateSettings(_settings);
        SaveSettingsAsync();
        if (applyDisplay)
        {
            ApplyDisplayPolicy(force: true);
        }
        _telemetryStore.RecordEvent(new UsageEvent
        {
            Timestamp = _clock.NowOffset,
            Type = UsageEventType.SettingsChanged,
            Brightness = _displayController.CurrentBrightness,
            Kelvin = _displayController.CurrentKelvin,
            Note = $"Auto={_settings.AutoDisplayScheduleEnabled},SyncNL={_settings.EnableColorTempGamma},BreakDim={_settings.DimMonitorDuringBreak},LongBreak={_settings.EnableLongBreak}({_settings.LongBreakIntervalMinutes}m/{_settings.LongBreakDurationMinutes}m),Dnd={_settings.EnableMeetingAndFullscreenDnd},Work={_settings.WorkIntervalMinutes}m"
        });
        if (applyDisplay)
        {
            DisplayStateChanged?.Invoke();
        }
    }

    private void OnBackgroundTick(object? state)
    {
        if (_disposed || !Monitor.TryEnter(_tickLock)) return;
        try
        {
            _tickCount++;
            var snapshot = _activitySensor.Capture();
            _engine.Tick(snapshot);

            // Re-evaluate time-of-day brightness schedule every 5 minutes (minimizes HDMI I2C traffic to near zero)
            if (_tickCount % 300 == 0 && _engine.CurrentStatus.State != EyeCareState.OnBreak)
            {
                ApplyDisplayPolicy(force: false);
                if (_settings.ThemeMode == "Auto")
                {
                    ThemeModeChanged?.Invoke("Auto");
                }
            }
        }
        catch
        {
            // Keep background timer resilient
        }
        finally
        {
            Monitor.Exit(_tickLock);
        }
    }

    private void ApplyDisplayPolicy(bool force, bool notifyListeners = true, bool isStartup = false)
    {
        var target = DisplayScheduleCalculator.ComputeTarget(_clock.Now, _settings);
        _currentScheduleLabel = target.SegmentLabel;

        bool changed = false;
        int bThreshold = force ? 0 : 3;
        int kThreshold = force ? 0 : 100;

        int targetBrightness = target.Brightness;
        if (isStartup && _displayController.SupportsHardwareBrightness && targetBrightness > _displayController.CurrentBrightness)
        {
            // Startup safety: never jolt the user's eyes by jumping brighter immediately on launch
            targetBrightness = _displayController.CurrentBrightness;
        }

        if (force || Math.Abs(_displayController.CurrentBrightness - targetBrightness) >= bThreshold)
        {
            _displayController.SetBrightness(targetBrightness, immediate: force);
            changed = true;
        }
        if (!_settings.EnableColorTempGamma)
        {
            // When user disables auto Night Light sync, leave Windows Night Light untouched
            _displayController.RefreshNightLightState();
        }
        else if (isStartup && target.Kelvin >= 6450 && _displayController.IsNightLightEnabled)
        {
            // Respect user's already-enabled daytime Night Light on startup instead of flashing cool white
            _displayController.RefreshNightLightState();
        }
        else if (force ||
                 (target.Kelvin >= 6450 && _displayController.IsNightLightEnabled) ||
                 Math.Abs(_displayController.CurrentKelvin - target.Kelvin) >= kThreshold)
        {
            _displayController.SetColorTemperature(target.Kelvin, immediate: force);
            changed = true;
        }

        if (changed && notifyListeners)
        {
            DisplayStateChanged?.Invoke();
        }
    }

    private void OnBreakStarted()
    {
        if (_settings.DimMonitorDuringBreak)
        {
            _displayController.BeginBreakDim(_settings.BreakDimDeltaPercent);
        }
        BreakOverlayRequested?.Invoke();
    }

    private void OnBreakEnded(bool completed)
    {
        _displayController.EndBreakDim();
        if (completed && _settings.PlayBreakEndChime)
        {
            Helpers.GentleChimePlayer.PlaySoftChimeAsync();
        }
        BreakOverlayClosed?.Invoke();
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (_disposed || e.Mode != PowerModes.Resume) return;

        // After sleep/hibernate wake, wait ~2.5s for DWM & external HDMI monitor to finish waking,
        // then re-sync hardware brightness, Windows Night Light, and Auto Day/Night theme.
        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2500).ConfigureAwait(false);
                if (_disposed) return;

                _displayController.RefreshMonitors();
                _displayController.RefreshNightLightState();
                ApplyDisplayPolicy(force: true, notifyListeners: true);

                if (string.Equals(_settings.ThemeMode, "Auto", StringComparison.OrdinalIgnoreCase))
                {
                    ThemeModeChanged?.Invoke("Auto");
                }
            }
            catch { }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _tickTimer.Dispose();
        _engine.FlushOpenStreak();
        _telemetryStore.RecordEvent(new UsageEvent
        {
            Timestamp = _clock.NowOffset,
            Type = UsageEventType.AppStopped
        });
        _telemetryStore.Dispose();
        _activitySensor.Dispose();
        _displayController.Dispose();
    }
}
