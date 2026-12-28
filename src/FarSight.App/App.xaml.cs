using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FarSight.App.Helpers;
using FarSight.App.Services;
using FarSight.App.Views;
using FarSight.Core.Engine;
using FarSight.Core.Models;
using Forms = System.Windows.Forms;

namespace FarSight.App;

public partial class App : Application
{
    private const string MutexName = @"Global\FarSight_EyeCare_SingleInstance_v1";
    private Mutex? _singleInstanceMutex;
    private AppCoordinator? _coordinator;
    private Forms.NotifyIcon? _trayIcon;
    private Icon? _currentTrayIconHandle;
    private TrayFlyoutWindow? _flyoutWindow;
    private ReminderPillWindow? _reminderPill;
    private BreakOverlayWindow? _breakOverlay;
    private DashboardWindow? _dashboardWindow;
    private HwndSource? _powerMessageSource;
    private IntPtr _displayPowerNotifyHandle;
    private EyeCareState _lastIconState = (EyeCareState)(-1);
    private int _lastIconBucket = -1;
    private string _lastTrayTooltip = string.Empty;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Use CPU software rendering for our flat 2D tray UI so WPF NEVER loads ~150MB of legacy
        // Direct3D 9 NVIDIA/AMD driver DLLs, GPU threads, or interferes with DWM/MPO/G-Sync.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        base.OnStartup(e);

        // Diagnostic mode for automated GUI & hardware verification (renders windows and saves clean snapshots, restores monitor state, then exits)
        if (e.Args.Any(a => a.StartsWith("--diag-dir=", StringComparison.OrdinalIgnoreCase)))
        {
            string diagArg = e.Args.First(a => a.StartsWith("--diag-dir=", StringComparison.OrdinalIgnoreCase));
            string diagDir = diagArg["--diag-dir=".Length..].Trim('"');
            RunSelfDiagnostic(diagDir);
            return;
        }

        // Clean mutex handoff when relaunched by our zero-script NTFS in-place self-updater
        string? waitPidArg = e.Args.FirstOrDefault(a => a.StartsWith("--wait-pid=", StringComparison.OrdinalIgnoreCase));
        if (waitPidArg != null && int.TryParse(waitPidArg["--wait-pid=".Length..], out int prevPid) && prevPid > 0)
        {
            try
            {
                using var prev = System.Diagnostics.Process.GetProcessById(prevPid);
                prev.WaitForExit(8000);
            }
            catch { }
        }

        _singleInstanceMutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        if (!createdNew && waitPidArg != null)
        {
            try { createdNew = _singleInstanceMutex.WaitOne(3000); } catch (AbandonedMutexException) { createdNew = true; }
        }
        if (!createdNew)
        {
            MessageBox.Show("FarSight 已在系统托盘后台运行。", "FarSight", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            SafeCleanup();
            args.Handled = false;
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => SafeCleanup();
        SessionEnding += (_, _) => SafeCleanup();

        _coordinator = new AppCoordinator();
        AppUpdateService.CleanupPreviousUpdateArtifacts();
        ThemeManager.ApplyTheme(_coordinator.Settings.ThemeMode);
        _coordinator.ThemeModeChanged += mode => Dispatcher.BeginInvoke(() => ThemeManager.ApplyTheme(mode));
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnSystemUserPreferenceChanged;

        // Lazy-create all WPF windows on demand so tray idle stays ultra-lightweight (~25-40MB)
        _coordinator.StatusUpdated += OnStatusUpdated;
        _coordinator.ReminderShown += () => Dispatcher.BeginInvoke(() =>
        {
            _reminderPill ??= new ReminderPillWindow(_coordinator);
            _reminderPill.ShowGentleReminder();
        });
        _coordinator.ReminderHidden += () => Dispatcher.BeginInvoke(() =>
        {
            if (_reminderPill != null)
            {
                _reminderPill.Close();
                _reminderPill = null;
            }
        });
        _coordinator.BreakOverlayRequested += () => Dispatcher.BeginInvoke(() =>
        {
            _breakOverlay ??= new BreakOverlayWindow(_coordinator);
            _breakOverlay.ShowOverlay(_coordinator.CurrentStatus);
        });
        _coordinator.BreakOverlayClosed += () => Dispatcher.BeginInvoke(() =>
        {
            if (_breakOverlay != null)
            {
                _breakOverlay.Close();
                _breakOverlay = null;
            }
        });
        _coordinator.DisplayStateChanged += () => Dispatcher.BeginInvoke(() =>
        {
            if (_coordinator != null && string.Equals(_coordinator.Settings.ThemeMode, "Auto", StringComparison.OrdinalIgnoreCase))
            {
                ThemeManager.ApplyTheme("Auto");
            }
            if (_flyoutWindow != null && _flyoutWindow.IsVisible)
            {
                _flyoutWindow.RefreshDisplayControls();
            }
        });

        InitializeTrayIcon();
        InitializeDisplayPowerWatcher();
        UpdateTrayIcon(_coordinator.CurrentStatus);

        // Silently pre-warm TrayFlyoutWindow 1s after startup while DWM-cloaked off-screen,
        // so the user's very first tray click opens instantaneously with ZERO blank background flash!
        var warmupTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        warmupTimer.Tick += (_, _) =>
        {
            warmupTimer.Stop();
            if (_coordinator != null && _flyoutWindow == null)
            {
                _flyoutWindow = new TrayFlyoutWindow(_coordinator, OpenDashboard);
                _flyoutWindow.Closed += (_, _) => _flyoutWindow = null;
                _flyoutWindow.WarmUpSilently();
            }
        };
        warmupTimer.Start();

        // Silent daily background update check (15s after launch, at most once per 24h, zero popup)
        var updateCheckTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(15) };
        updateCheckTimer.Tick += (_, _) =>
        {
            updateCheckTimer.Stop();
            if (_coordinator == null) return;
            var s = _coordinator.Settings;
            if (VersionComparer.ShouldRunDailyAutoCheck(s.AutoCheckUpdates, s.LastUpdateCheckUtc, DateTimeOffset.UtcNow))
            {
                _ = Task.Run(async () =>
                {
                    await _coordinator.Updater.CheckForUpdatesAsync().ConfigureAwait(false);
                    _coordinator.MarkUpdateCheckedNow();
                });
            }
        };
        updateCheckTimer.Start();
    }

    private void InitializeTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开快捷面板", null, (_, _) => Dispatcher.BeginInvoke(ToggleFlyout));
        menu.Items.Add("立即远眺 20 秒", null, (_, _) => Dispatcher.BeginInvoke(() => _coordinator?.StartBreakNow()));
        menu.Items.Add("暂停 / 继续护眼", null, (_, _) => Dispatcher.BeginInvoke(() => _coordinator?.TogglePause()));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("用眼统计与设置", null, (_, _) => Dispatcher.BeginInvoke(() => OpenDashboard(0)));
        menu.Items.Add($"检查更新 ({AppUpdateService.CurrentVersionLabel})", null, (_, _) => Dispatcher.BeginInvoke(() =>
        {
            OpenDashboard(3);
            _dashboardWindow?.TriggerManualUpdateCheck();
        }));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出 FarSight", null, (_, _) => Dispatcher.BeginInvoke(ShutdownApp));

        _trayIcon = new Forms.NotifyIcon
        {
            Text = "FarSight 远眺助手",
            Visible = true,
            ContextMenuStrip = menu
        };

        _trayIcon.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
            {
                Dispatcher.BeginInvoke(ToggleFlyout);
            }
        };
    }

    private void ToggleFlyout()
    {
        if (_coordinator == null) return;
        if (_flyoutWindow == null || !_flyoutWindow.IsLoaded)
        {
            _flyoutWindow = new TrayFlyoutWindow(_coordinator, OpenDashboard);
            _flyoutWindow.Closed += (_, _) => _flyoutWindow = null;
        }
        _flyoutWindow.ToggleFlyout();
    }

    private void OnStatusUpdated(EngineStatus status)
    {
        // Only marshal to WPF UI thread when something visible or icon/tooltip actually needs updating
        double remaining = status.State == EyeCareState.PossibleRest
            ? 1.0
            : Math.Clamp(1.0 - status.WorkProgress, 0.0, 1.0);
        int bucket = (int)Math.Round(remaining * 12);
        int remMin = (status.WorkRemainingSeconds + 59) / 60;
        string nextTooltip = $"FarSight · 下次远眺约 {remMin} 分钟 | 亮度 {_coordinator?.CurrentBrightness}%";
        if (nextTooltip.Length > 63) nextTooltip = nextTooltip[..63];

        bool needTrayUpdate = status.State != _lastIconState || bucket != _lastIconBucket || nextTooltip != _lastTrayTooltip;
        bool needUiUpdate = (_flyoutWindow != null && _flyoutWindow.IsVisible) || (_breakOverlay != null && _breakOverlay.IsVisible);

        if (!needTrayUpdate && !needUiUpdate)
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (_flyoutWindow != null && _flyoutWindow.IsVisible)
            {
                _flyoutWindow.RefreshEngineStatus(status);
            }
            if (_breakOverlay != null && _breakOverlay.IsVisible)
            {
                _breakOverlay.UpdateCountdown(status);
            }
            if (needTrayUpdate)
            {
                UpdateTrayIcon(status);
            }
        });
    }

    private void UpdateTrayIcon(EngineStatus status)
    {
        if (_trayIcon == null) return;

        double remaining = status.State == EyeCareState.PossibleRest
            ? 1.0
            : Math.Clamp(1.0 - status.WorkProgress, 0.0, 1.0);
        int bucket = (int)Math.Round(remaining * 12);
        if (status.State != _lastIconState || bucket != _lastIconBucket)
        {
            _lastIconState = status.State;
            _lastIconBucket = bucket;

            var nextIcon = TrayIconGenerator.CreateIcon(status.State, remaining);
            _trayIcon.Icon = nextIcon;
            _currentTrayIconHandle?.Dispose();
            _currentTrayIconHandle = nextIcon;
        }

        int remMin = (status.WorkRemainingSeconds + 59) / 60;
        string tooltip = $"FarSight · 下次远眺约 {remMin} 分钟 | 亮度 {_coordinator?.CurrentBrightness}%";
        if (tooltip.Length > 63) tooltip = tooltip[..63];
        if (tooltip != _lastTrayTooltip)
        {
            _lastTrayTooltip = tooltip;
            _trayIcon.Text = tooltip;
        }
    }

    private void OpenDashboard(int tabIndex)
    {
        if (_coordinator == null) return;
        bool isFresh = _dashboardWindow == null || !_dashboardWindow.IsLoaded;
        if (isFresh)
        {
            _dashboardWindow = new DashboardWindow(_coordinator);
            _dashboardWindow.Closed += (_, _) => _dashboardWindow = null;
        }

        _dashboardWindow!.SelectTab(tabIndex);
        if (!isFresh)
        {
            if (!_dashboardWindow.IsVisible)
            {
                _dashboardWindow.PrepareForReopen();
            }
            _dashboardWindow.LoadAllData();
        }
        if (!_dashboardWindow.IsVisible)
        {
            _dashboardWindow.Show();
        }
        if (_dashboardWindow.WindowState == WindowState.Minimized)
        {
            _dashboardWindow.WindowState = WindowState.Normal;
        }
        _dashboardWindow.Activate();
    }

    private void RunSelfDiagnostic(string diagDir)
    {
        Directory.CreateDirectory(diagDir);
        var logLines = new List<string>();
        try
        {
            using var display = new DdcCiDisplayController();
            var monitors = display.GetMonitors();
            logLines.Add($"Monitors: {monitors.Count}");
            foreach (var m in monitors)
            {
                logLines.Add($"  - {m.Name} | DDC/CI={m.SupportsDdcCi} | Brightness={m.CurrentBrightness} ({m.MinBrightness}-{m.MaxBrightness})");
            }

            // Safe non-intrusive DDC/CI round-trip test (delta 1% then immediately restore)
            if (display.SupportsHardwareBrightness)
            {
                int orig = display.CurrentBrightness;
                int probe = orig > 10 ? orig - 1 : orig + 1;
                bool okSet = display.SetBrightnessSync(probe);
                Thread.Sleep(120);
                bool okRestore = display.SetBrightnessSync(orig);
                logLines.Add($"DDC/CI RoundTrip ({orig}->{probe}->{orig}): set={okSet}, restore={okRestore}");
            }

            // Non-destructive Windows 11 native Night Light detection check
            logLines.Add($"Win11 NightLight: Supported={display.SupportsNightLight}, Enabled={display.IsNightLightEnabled}, Strength={display.CurrentNightLightStrengthPercent}%, Kelvin={display.CurrentKelvin}K");

            // Activity sensor live check (includes per-process Core Audio & running desktop apps enumeration)
            using var sensor = new WindowsActivitySensor(AppSettings.CreateDefaultMeetingProcesses(), AppSettings.CreateDefaultMusicProcesses());
            var snap = sensor.Capture();
            var runningApps = sensor.GetRunningDesktopProcesses();
            logLines.Add($"ActivitySensor: Idle={snap.IdleSeconds:0.2}s VisualAudio={snap.IsAudioPlaying} Fullscreen={snap.IsFullscreenApp} Category={snap.ForegroundCategory} RunningApps={runningApps.Count}");
            logLines.Add($"AudioSessions(non-system): {sensor.DescribeAudioSessionsForDiag()}");

            // Render actual WPF windows cleanly in BOTH Warm Day and Warm Night modes for visual verification
            using var coordinator = new AppCoordinator(
                overrideDataDirectory: Path.Combine(diagDir, "diag_data"),
                applyDisplayOnStart: false);

            // Day Mode snapshots + UI latency benchmark
            var sw = System.Diagnostics.Stopwatch.StartNew();
            ThemeManager.ApplyResolved(isDark: false);
            var flyoutDay = new TrayFlyoutWindow(coordinator, _ => { });
            flyoutDay.ToggleFlyout(disableAutoHideForDiag: true);
            DoEvents();
            long tFlyoutCreate = sw.ElapsedMilliseconds;
            SaveWindowSnapshot(flyoutDay, Path.Combine(diagDir, "flyout_day.png"));

            // Measure cached re-open + control refresh latency (must be <10ms!)
            flyoutDay.Hide();
            sw.Restart();
            flyoutDay.ToggleFlyout(disableAutoHideForDiag: true);
            long tFlyoutReopen = sw.ElapsedMilliseconds;

            sw.Restart();
            flyoutDay.RefreshDisplayControls();
            long tRefreshControls = sw.ElapsedMilliseconds;
            logLines.Add($"UI Perf: FlyoutReopen={tFlyoutReopen}ms, RefreshControls={tRefreshControls}ms");
            flyoutDay.Close();

            var dashDay = new DashboardWindow(coordinator);
            dashDay.Show();
            dashDay.SelectTab(0); DoEvents();
            SaveWindowSnapshot(dashDay, Path.Combine(diagDir, "dash_day_0.png"));
            sw.Restart();
            dashDay.SelectTab(1);
            long tTabSwitch1 = sw.ElapsedMilliseconds;
            DoEvents();
            SaveWindowSnapshot(dashDay, Path.Combine(diagDir, "dash_day_1.png"));
            sw.Restart();
            dashDay.SelectTab(2);
            long tTabSwitch2 = sw.ElapsedMilliseconds;
            DoEvents();
            SaveWindowSnapshot(dashDay, Path.Combine(diagDir, "dash_day_2.png"));
            dashDay.OpenAppRulesModalForDiag(isMeeting: true); DoEvents();
            SaveWindowSnapshot(dashDay, Path.Combine(diagDir, "dash_day_2_modal.png"));
            dashDay.SelectTab(3); DoEvents();
            SaveWindowSnapshot(dashDay, Path.Combine(diagDir, "dash_day_3.png"));

            // Live verification of GitHub Releases updater API check (non-destructive read-only GET)
            var updRes = coordinator.Updater.CheckForUpdatesAsync().GetAwaiter().GetResult();
            logLines.Add($"UpdaterCheck: Current={AppUpdateService.CurrentVersionLabel} Status={updRes.Status} Msg={updRes.Message} Tag={updRes.Release?.TagName ?? "-"}");

            // Switch live to Warm Night Mode on the SAME open DashboardWindow to test instant hot-swap!
            sw.Restart();
            ThemeManager.ApplyResolved(isDark: true);
            long tThemeSwap = sw.ElapsedMilliseconds;
            logLines.Add($"UI Perf: TabSwitch1={tTabSwitch1}ms, TabSwitch2={tTabSwitch2}ms, ThemeHotSwap={tThemeSwap}ms");
            dashDay.SelectTab(3); DoEvents();
            SaveWindowSnapshot(dashDay, Path.Combine(diagDir, "dash_night_3.png"));
            dashDay.SelectTab(2); DoEvents();
            SaveWindowSnapshot(dashDay, Path.Combine(diagDir, "dash_night_2.png"));
            dashDay.SelectTab(1); DoEvents();
            SaveWindowSnapshot(dashDay, Path.Combine(diagDir, "dash_night_1.png"));
            dashDay.SelectTab(0);
            dashDay.SetStatsScope(isDayView: true); DoEvents();
            SaveWindowSnapshot(dashDay, Path.Combine(diagDir, "dash_night_0_day.png"));
            dashDay.SetStatsScope(isDayView: false); DoEvents();
            SaveWindowSnapshot(dashDay, Path.Combine(diagDir, "dash_night_0_week.png"));
            dashDay.ForceClose();

            var flyoutNight = new TrayFlyoutWindow(coordinator, _ => { });
            flyoutNight.ToggleFlyout(disableAutoHideForDiag: true);
            DoEvents();
            SaveWindowSnapshot(flyoutNight, Path.Combine(diagDir, "flyout_night.png"));
            flyoutNight.Close();

            var pill = new ReminderPillWindow(coordinator);
            pill.ShowGentleReminder(startAutoCountdown: false);
            DoEvents();
            pill.SetPreviewProgressForDiag(0.70, 7);
            DoEvents();
            logLines.Add($"ReminderPill Night: Visible={pill.IsVisible}, Bounds=({pill.Left:0},{pill.Top:0},{pill.ActualWidth:0}x{pill.ActualHeight:0})");
            SaveWindowSnapshot(pill, Path.Combine(diagDir, "reminder_pill.png"));
            ThemeManager.ApplyResolved(isDark: false);
            pill.SetPreviewProgressForDiag(0.45, 5);
            DoEvents();
            SaveWindowSnapshot(pill, Path.Combine(diagDir, "reminder_pill_day.png"));
            pill.Close();

            ThemeManager.ApplyResolved(isDark: true);
            var overlay = new BreakOverlayWindow(coordinator);
            overlay.ShowOverlay(coordinator.CurrentStatus);
            DoEvents();
            logLines.Add($"BreakOverlay: Visible={overlay.IsVisible}, Bounds=({overlay.Left:0},{overlay.Top:0},{overlay.ActualWidth:0}x{overlay.ActualHeight:0})");
            SaveWindowSnapshot(overlay, Path.Combine(diagDir, "break_overlay.png"));
            overlay.Close();

            logLines.Add("GUI Snapshots: OK");
            File.WriteAllLines(Path.Combine(diagDir, "diag.log"), logLines);
        }
        catch (Exception ex)
        {
            logLines.Add($"ERROR: {ex}");
            File.WriteAllLines(Path.Combine(diagDir, "diag.log"), logLines);
            Environment.ExitCode = 1;
        }
        finally
        {
            Shutdown();
        }
    }

    private static void DoEvents()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
        Thread.Sleep(150);
    }

    private static void SaveWindowSnapshot(Window window, string outputPath)
    {
        window.UpdateLayout();
        int width = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
        int height = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
        var rtb = new RenderTargetBitmap(width * 2, height * 2, 192, 192, PixelFormats.Pbgra32);
        rtb.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(outputPath);
        encoder.Save(fs);
    }

    private void ShutdownApp()
    {
        SafeCleanup();
        Shutdown();
    }

    private void OnSystemUserPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category == Microsoft.Win32.UserPreferenceCategory.General && _coordinator != null)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_coordinator != null && string.Equals(_coordinator.Settings.ThemeMode, "Auto", StringComparison.OrdinalIgnoreCase))
                {
                    ThemeManager.ApplyTheme("Auto");
                }
            });
        }
    }

    private void InitializeDisplayPowerWatcher()
    {
        try
        {
            var parameters = new HwndSourceParameters("FarSightPowerWatcher")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0
            };
            _powerMessageSource = new HwndSource(parameters);
            _powerMessageSource.AddHook(PowerWatcherWndProc);
            Guid displayGuid = Win32Native.GUID_CONSOLE_DISPLAY_STATE;
            _displayPowerNotifyHandle = Win32Native.RegisterPowerSettingNotification(
                _powerMessageSource.Handle,
                ref displayGuid,
                Win32Native.DEVICE_NOTIFY_WINDOW_HANDLE);
        }
        catch { }
    }

    private IntPtr PowerWatcherWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32Native.WM_POWERBROADCAST &&
            wParam.ToInt32() == Win32Native.PBT_POWERSETTINGCHANGE &&
            lParam != IntPtr.Zero)
        {
            try
            {
                var setting = System.Runtime.InteropServices.Marshal.PtrToStructure<Win32Native.POWERBROADCAST_SETTING>(lParam);
                if (setting.PowerSetting == Win32Native.GUID_CONSOLE_DISPLAY_STATE)
                {
                    // 0 = Display Off, 1 = Display On, 2 = Display Dimmed
                    _coordinator?.SetDisplayOff(setting.Data == 0);
                }
            }
            catch { }
        }
        return IntPtr.Zero;
    }

    private void SafeCleanup()
    {
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnSystemUserPreferenceChanged;
        try
        {
            if (_displayPowerNotifyHandle != IntPtr.Zero)
            {
                Win32Native.UnregisterPowerSettingNotification(_displayPowerNotifyHandle);
                _displayPowerNotifyHandle = IntPtr.Zero;
            }
            if (_powerMessageSource != null)
            {
                _powerMessageSource.RemoveHook(PowerWatcherWndProc);
                _powerMessageSource.Dispose();
                _powerMessageSource = null;
            }
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                _trayIcon = null;
            }
            _currentTrayIconHandle?.Dispose();
            _currentTrayIconHandle = null;

            _dashboardWindow?.ForceClose();
            _dashboardWindow = null;
            _flyoutWindow?.Close();
            _flyoutWindow = null;

            _coordinator?.Dispose();
            _coordinator = null;

            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
        }
        catch
        {
            // Ensure shutdown always completes cleanly
        }
    }
}
