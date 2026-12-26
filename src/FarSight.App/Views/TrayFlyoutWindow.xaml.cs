using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FarSight.App.Helpers;
using FarSight.App.Services;
using FarSight.Core.Engine;
using FarSight.Core.Models;

namespace FarSight.App.Views;

public partial class TrayFlyoutWindow : Window
{
    private const int BrightnessThrottleMs = 80;
    private const int NightLightThrottleMs = 45;
    private const int IdleCommitDebounceMs = 360;

    private readonly AppCoordinator _coordinator;
    private readonly Action<int> _openDashboardTab;
    private readonly DispatcherTimer _brightnessThrottleTimer;
    private readonly DispatcherTimer _nightLightThrottleTimer;
    private readonly DispatcherTimer _brightnessCommitTimer;
    private readonly DispatcherTimer _nightLightCommitTimer;
    private bool _suppressSliderEvents = true;
    private bool _allowAutoHide = true;
    private bool _isWarmingUp;
    private bool _hasRenderedFirstFrame;
    private string? _lastHighlightedPreset;
    private long _lastBrightnessPreviewTick;
    private long _lastNightLightPreviewTick;
    private int _pendingBrightnessVal = -1;
    private int _pendingNightLightPct = -1;
    private bool _brightnessDirty;
    private bool _nightLightDirty;

    public TrayFlyoutWindow(AppCoordinator coordinator, Action<int> openDashboardTab)
    {
        _coordinator = coordinator;
        _openDashboardTab = openDashboardTab;

        _brightnessThrottleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(BrightnessThrottleMs) };
        _brightnessThrottleTimer.Tick += (_, _) =>
        {
            _brightnessThrottleTimer.Stop();
            if (_pendingBrightnessVal >= 0)
            {
                _lastBrightnessPreviewTick = Environment.TickCount64;
                _coordinator.PreviewManualBrightness(_pendingBrightnessVal);
            }
        };

        _nightLightThrottleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(NightLightThrottleMs) };
        _nightLightThrottleTimer.Tick += (_, _) =>
        {
            _nightLightThrottleTimer.Stop();
            if (_pendingNightLightPct >= 0)
            {
                _lastNightLightPreviewTick = Environment.TickCount64;
                _coordinator.PreviewManualNightLightStrength(_pendingNightLightPct);
            }
        };

        // Auto-commit when adjusted via keyboard arrows or mouse wheel (without MouseUp)
        _brightnessCommitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(IdleCommitDebounceMs) };
        _brightnessCommitTimer.Tick += (_, _) =>
        {
            _brightnessCommitTimer.Stop();
            if (_brightnessDirty && Mouse.LeftButton != MouseButtonState.Pressed)
            {
                CommitBrightnessDrag();
            }
        };

        _nightLightCommitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(IdleCommitDebounceMs) };
        _nightLightCommitTimer.Tick += (_, _) =>
        {
            _nightLightCommitTimer.Stop();
            if (_nightLightDirty && Mouse.LeftButton != MouseButtonState.Pressed)
            {
                CommitNightLightDrag();
            }
        };

        InitializeComponent();
        _suppressSliderEvents = false;
        SourceInitialized += (_, _) =>
        {
            WindowAppearance.HideFromAltTab(this);
            WindowAppearance.ApplyWin11Style(this, isDark: ThemeManager.IsCurrentlyDark, roundedCorners: true);
            // Cloak until WPF finishes painting its very first frame -> 0ms blank-background flash!
            WindowAppearance.SetCloaked(this, true);
        };
        ContentRendered += (_, _) =>
        {
            _hasRenderedFirstFrame = true;
            if (_isWarmingUp)
            {
                _isWarmingUp = false;
                Hide();
                ShowActivated = true;
            }
            else
            {
                PositionBottomRight();
                WindowAppearance.SetCloaked(this, false);
            }
        };
        ThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) => ThemeManager.ThemeChanged -= OnThemeChanged;
    }

    /// <summary>
    /// Silently builds HWND + visual tree + first render pass off-screen while DWM-cloaked,
    /// so the user's very first tray click opens in ~3ms with zero blank flash.
    /// </summary>
    public void WarmUpSilently()
    {
        if (_hasRenderedFirstFrame || IsVisible) return;
        _isWarmingUp = true;
        _allowAutoHide = false;
        ShowActivated = false;
        Left = -32000;
        Top = -32000;
        RefreshAll();
        Show();
    }

    private void OnThemeChanged(bool isDark)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _lastHighlightedPreset = null;
            UpdateQuickThemeGlyph();
            HighlightPresetButton(_coordinator.Settings.ActiveDisplayPreset);
            RefreshEngineStatus(_coordinator.CurrentStatus);
        });
    }

    private void UpdateQuickThemeGlyph()
    {
        QuickThemeBtn.Content = ThemeManager.IsCurrentlyDark ? "☀" : "☾";
        QuickThemeBtn.ToolTip = ThemeManager.IsCurrentlyDark ? "切换到暖日白天模式" : "切换到暖咖夜间模式";
    }

    private void OnQuickThemeToggleClick(object sender, RoutedEventArgs e)
    {
        string next = ThemeManager.IsCurrentlyDark ? "Light" : "Dark";
        _coordinator.SetThemeMode(next);
    }

    public void ToggleFlyout(bool disableAutoHideForDiag = false)
    {
        _isWarmingUp = false;
        _allowAutoHide = !disableAutoHideForDiag;
        ShowActivated = true;
        if (IsVisible && !disableAutoHideForDiag)
        {
            Hide();
            return;
        }

        RefreshAll();
        PositionBottomRight();
        if (_hasRenderedFirstFrame)
        {
            WindowAppearance.SetCloaked(this, false);
        }
        Show();
        UpdateLayout();
        PositionBottomRight();
        Activate();
    }

    public void RefreshAll()
    {
        UpdateQuickThemeGlyph();
        RefreshEngineStatus(_coordinator.CurrentStatus, force: true);
        RefreshDisplayControls();
        RefreshTodayStats();
    }

    public void RefreshEngineStatus(EngineStatus status, bool force = false)
    {
        if (!force && !IsVisible) return;

        int remSec = status.State == EyeCareState.Snoozed
            ? status.SnoozeRemainingSeconds
            : status.WorkRemainingSeconds;

        CountdownText.Text = $"{remSec / 60:D2}:{remSec % 60:D2}";
        CountdownSubText.Text = status.State switch
        {
            EyeCareState.Snoozed => "推迟倒计时",
            EyeCareState.DndPaused => "免打扰中",
            EyeCareState.ManuallyPaused => "已暂停",
            EyeCareState.PossibleRest => "已自动休息",
            EyeCareState.Reminding => status.IsLongBreakActive ? "即将长休" : "即将远眺",
            _ => "下次远眺"
        };

        // Drain from full 360° circle down to 0° in sync with the countdown timer
        double remainingFraction = status.State switch
        {
            EyeCareState.Snoozed => Math.Clamp((double)status.SnoozeRemainingSeconds / Math.Max(1, _coordinator.Settings.SnoozeMinutes * 60), 0.0, 1.0),
            EyeCareState.OnBreak => Math.Clamp((double)status.BreakRemainingSeconds / Math.Max(1, status.BreakTotalSeconds), 0.0, 1.0),
            EyeCareState.PossibleRest => 1.0,
            _ => Math.Clamp((double)status.WorkRemainingSeconds / Math.Max(1, status.WorkTargetSeconds), 0.0, 1.0)
        };
        TimerArc.Data = BreakOverlayWindow.BuildArcGeometry(39, 39, 36.2, remainingFraction);

        int streakMin = status.CurrentContinuousStreakSeconds / 60;
        StreakInfoText.Text = streakMin > 0
            ? $"本轮已连续用眼 {streakMin} 分钟"
            : "本轮刚起步，状态轻松";

        int longRemMin = Math.Max(1, (status.LongBreakRemainingSeconds + 59) / 60);
        string normalSub = _coordinator.Settings.EnableLongBreak
            ? $"20-20-20 · 距离屏长休约 {longRemMin} 分钟"
            : "20-20-20 · 离座/锁屏自动重置";

        DndInfoText.Text = status.State switch
        {
            EyeCareState.DndPaused => $"自动免打扰：{status.DndReason ?? "全屏/会议"}",
            EyeCareState.PossibleRest => "已检测到离座休息并重置计时，回来操作即重新开始",
            EyeCareState.ManuallyPaused => "护眼计时已手动暂停",
            EyeCareState.Reminding when status.IsLongBreakActive => $"即将满 {_coordinator.Settings.LongBreakIntervalMinutes} 分钟，顶部胶囊倒计时结束后进入全屏长休",
            EyeCareState.Reminding => "即将到达本轮远眺时间，顶部胶囊倒计时结束后进入全屏",
            _ => normalSub
        };

        StartBreakBtn.Content = (status.State == EyeCareState.Reminding && status.IsLongBreakActive)
            ? $"离屏长休 {_coordinator.Settings.LongBreakDurationMinutes}m"
            : $"立即远眺 {_coordinator.Settings.BreakDurationSeconds}s";

        (string badge, string brushKey) = status.State switch
        {
            EyeCareState.Reminding => (status.IsLongBreakActive ? "即将长休" : "即将远眺", "WarmAccentBrush"),
            EyeCareState.DndPaused => ("免打扰", "SecondaryAccentBrush"),
            EyeCareState.ManuallyPaused => ("已暂停", "TextSecondaryBrush"),
            EyeCareState.OnBreak => (status.IsLongBreakActive ? "长休中" : "远眺中", "AccentBrush"),
            EyeCareState.PossibleRest => ("已离座", "SecondaryAccentBrush"),
            _ => ("护眼中", "AccentBrush")
        };

        var badgeBrush = ThemeManager.GetBrush(brushKey);
        StatusBadgeText.Text = badge;
        StatusBadgeText.Foreground = badgeBrush;
        StatusDot.Fill = badgeBrush;
        StatusBadge.Background = status.State == EyeCareState.Working || status.State == EyeCareState.OnBreak
            ? ThemeManager.GetBrush("AccentSoftBgBrush")
            : ThemeManager.GetBrush("GlassSoftTileBrush");
        PauseToggleBtn.Content = status.State == EyeCareState.ManuallyPaused ? "继续" : "暂停";
    }

    public void RefreshDisplayControls()
    {
        _suppressSliderEvents = true;
        try
        {
            _coordinator.RefreshNightLightState();
            string monName = _coordinator.GetPrimaryMonitorName();
            string ddcTag = _coordinator.SupportsHardwareBrightness ? "DDC/CI 硬件调光" : "系统色温模式";
            MonitorNameText.Text = $"{monName} · {ddcTag}";

            BrightnessSlider.IsEnabled = _coordinator.SupportsHardwareBrightness;
            BrightnessSlider.Value = _coordinator.CurrentBrightness;
            BrightnessValueText.Text = _coordinator.SupportsHardwareBrightness
                ? $"{_coordinator.CurrentBrightness}%"
                : "不支持";

            bool nlSupported = _coordinator.SupportsNightLight;
            bool nlOn = _coordinator.IsNightLightEnabled;
            int strength = Math.Clamp(_coordinator.CurrentNightLightStrengthPercent, 0, 100);
            KelvinSlider.IsEnabled = nlSupported;
            NightLightToggleBtn.IsEnabled = nlSupported;
            NightLightToggleBtn.Content = nlOn ? "已开启" : "已关闭";
            NightLightToggleBtn.Foreground = nlOn
                ? ThemeManager.GetBrush("WarmAccentBrush")
                : ThemeManager.GetBrush("TextMutedBrush");

            KelvinSlider.Value = strength;
            KelvinValueText.Text = nlOn
                ? $"强度 {strength}% · {_coordinator.CurrentKelvin}K"
                : $"已关闭 · {strength}%";

            ScheduleHintText.Text = $"当前策略：{_coordinator.CurrentScheduleLabel}";
            HighlightPresetButton(_coordinator.Settings.ActiveDisplayPreset);
        }
        finally
        {
            _suppressSliderEvents = false;
        }
    }

    private void RefreshTodayStats()
    {
        var today = _coordinator.GetTodaySummary();
        TodayActiveText.Text = FormatDurationShort(today.ActiveSeconds);
        int longestSec = Math.Max(today.LongestStreakSeconds, _coordinator.CurrentStatus.CurrentContinuousStreakSeconds);
        TodayStreakText.Text = FormatDurationShort(longestSec);
        int rests = today.BreaksCompleted + today.AutoRestsCompleted + today.LockRestsCompleted;
        TodayRestsText.Text = $"{rests} 次";
    }

    private void HighlightPresetButton(string activePreset)
    {
        if (string.Equals(_lastHighlightedPreset, activePreset, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        _lastHighlightedPreset = activePreset;

        var activeStyle = (Style)FindResource("ActivePresetChipButton");
        var normalStyle = (Style)FindResource("PresetChipButton");

        foreach (var btn in new[] { PresetAutoBtn, PresetOfficeBtn, PresetEveningBtn, PresetNightBtn })
        {
            bool active = string.Equals(btn.Tag as string, activePreset, StringComparison.OrdinalIgnoreCase);
            btn.Style = active ? activeStyle : normalStyle;
        }
    }

    private void PositionBottomRight()
    {
        var area = SystemParameters.WorkArea;
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight;
        if (h <= 0)
        {
            Measure(new Size(w, double.PositiveInfinity));
            h = DesiredSize.Height > 0 ? DesiredSize.Height : 430;
        }
        Left = area.Right - w - 8;
        Top = area.Bottom - h - 6;
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        // Always commit any in-flight drag preview before hiding so Night Light PREVIEWING never stays open
        FlushPendingSliderCommits();
        if (_allowAutoHide && IsVisible)
        {
            // Since AllowsTransparency=False (no WS_EX_LAYERED), Hide() has ZERO DWM overhead
            // and makes subsequent tray clicks open instantaneously (<5ms)!
            Hide();
        }
    }

    private void FlushPendingSliderCommits()
    {
        if (_brightnessDirty) CommitBrightnessDrag();
        if (_nightLightDirty) CommitNightLightDrag();
    }

    private void OnBrightnessSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSliderEvents || !IsLoaded) return;
        int val = (int)Math.Round(e.NewValue);
        BrightnessValueText.Text = $"{val}%";
        HighlightPresetButton("Custom");
        ScheduleHintText.Text = "当前策略：自定义";

        _pendingBrightnessVal = val;
        _brightnessDirty = true;

        // Leading + trailing 80ms throttle -> smooth live DDC/CI dimming on background thread, zero UI stall
        long now = Environment.TickCount64;
        if (now - _lastBrightnessPreviewTick >= BrightnessThrottleMs)
        {
            _brightnessThrottleTimer.Stop();
            _lastBrightnessPreviewTick = now;
            _coordinator.PreviewManualBrightness(val);
        }
        else if (!_brightnessThrottleTimer.IsEnabled)
        {
            _brightnessThrottleTimer.Start();
        }

        _brightnessCommitTimer.Stop();
        _brightnessCommitTimer.Start();
    }

    private void OnKelvinSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSliderEvents || !IsLoaded) return;
        int pct = (int)Math.Round(e.NewValue);
        int kelvin = NightLightBlobCodec.StrengthPercentToKelvin(pct);
        KelvinValueText.Text = $"强度 {pct}% · {kelvin}K";
        if (pct > 0)
        {
            NightLightToggleBtn.Content = "已开启";
            NightLightToggleBtn.Foreground = ThemeManager.GetBrush("WarmAccentBrush");
        }
        HighlightPresetButton("Custom");
        ScheduleHintText.Text = "当前策略：自定义";

        _pendingNightLightPct = pct;
        _nightLightDirty = true;

        // Leading + trailing 45ms throttle -> <1ms Win11 PREVIEWING=true live warmth shift on background thread
        long now = Environment.TickCount64;
        if (now - _lastNightLightPreviewTick >= NightLightThrottleMs)
        {
            _nightLightThrottleTimer.Stop();
            _lastNightLightPreviewTick = now;
            _coordinator.PreviewManualNightLightStrength(pct);
        }
        else if (!_nightLightThrottleTimer.IsEnabled)
        {
            _nightLightThrottleTimer.Start();
        }

        _nightLightCommitTimer.Stop();
        _nightLightCommitTimer.Start();
    }

    private void OnBrightnessSliderMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_suppressSliderEvents || !IsLoaded) return;
        CommitBrightnessDrag();
    }

    private void OnKelvinSliderMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_suppressSliderEvents || !IsLoaded) return;
        CommitNightLightDrag();
    }

    private void CommitBrightnessDrag()
    {
        _brightnessThrottleTimer.Stop();
        _brightnessCommitTimer.Stop();
        _brightnessDirty = false;
        _pendingBrightnessVal = -1;
        _coordinator.SetManualBrightness((int)Math.Round(BrightnessSlider.Value), saveToDisk: true, recordEvent: true);
        ScheduleHintText.Text = "当前策略：自定义";
    }

    private void CommitNightLightDrag()
    {
        _nightLightThrottleTimer.Stop();
        _nightLightCommitTimer.Stop();
        _nightLightDirty = false;
        _pendingNightLightPct = -1;
        int pct = (int)Math.Round(KelvinSlider.Value);
        _coordinator.SetManualNightLightStrength(pct, saveToDisk: true, recordEvent: true);
        RefreshDisplayControls();
    }

    private void OnToggleNightLightClick(object sender, RoutedEventArgs e)
    {
        _coordinator.ToggleNightLight();
        RefreshDisplayControls();
    }

    private void OnPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string preset })
        {
            _coordinator.SelectDisplayPreset(preset);
            RefreshDisplayControls();
        }
    }

    private void OnStartBreakClick(object sender, RoutedEventArgs e)
    {
        Hide();
        _coordinator.StartBreakNow();
    }

    private void OnTogglePauseClick(object sender, RoutedEventArgs e)
    {
        _coordinator.TogglePause();
        RefreshEngineStatus(_coordinator.CurrentStatus);
    }

    private void OnOpenDashboardClick(object sender, RoutedEventArgs e)
    {
        Hide();
        _openDashboardTab(0);
    }

    private static string FormatDurationShort(int seconds)
    {
        if (seconds < 60) return $"{seconds}s";
        int mins = seconds / 60;
        if (mins < 60) return $"{mins}m";
        return $"{mins / 60}h{mins % 60:D2}m";
    }
}
