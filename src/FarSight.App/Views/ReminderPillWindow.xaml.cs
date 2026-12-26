using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using FarSight.App.Helpers;
using FarSight.App.Services;

namespace FarSight.App.Views;

public partial class ReminderPillWindow : Window
{
    private const double AutoEnterTotalSeconds = 10.0;
    private readonly AppCoordinator _coordinator;
    private readonly DispatcherTimer _countdownTimer;
    private double _remainingSeconds = AutoEnterTotalSeconds;
    private DateTime _lastTickUtc;
    private bool _isLongBreak;

    public ReminderPillWindow(AppCoordinator coordinator)
    {
        InitializeComponent();
        _coordinator = coordinator;
        SourceInitialized += (_, _) => WindowAppearance.MakeNonActivatingToolWindow(this);
        _countdownTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        _countdownTimer.Tick += OnCountdownTick;
        Closed += (_, _) => _countdownTimer.Stop();
    }

    public void ShowGentleReminder(bool startAutoCountdown = true)
    {
        var st = _coordinator.CurrentStatus;
        _isLongBreak = st.IsLongBreakActive;
        _remainingSeconds = AutoEnterTotalSeconds;
        _lastTickUtc = DateTime.UtcNow;

        if (_isLongBreak)
        {
            int longMins = Math.Max(_coordinator.Settings.LongBreakIntervalMinutes, st.LongBreakWorkSeconds / 60);
            int longDur = _coordinator.Settings.LongBreakDurationMinutes;
            TitleText.Text = $"已累计用眼 {longMins} 分钟 · 离屏长休 {longDur} 分钟";
        }
        else
        {
            int mins = Math.Max(1, st.WorkSeconds / 60);
            int breakSec = _coordinator.Settings.BreakDurationSeconds;
            TitleText.Text = $"已连续用眼 {mins} 分钟 · 远眺 {breakSec} 秒";
        }
        SnoozeBtn.Content = $"延后 {_coordinator.Settings.SnoozeMinutes}m";

        UpdateCountdownVisuals(pausedByHover: false);

        if (!IsVisible)
        {
            PositionTopCenter();
            Show();
        }

        UpdateLayout();
        PositionTopCenter();
        UpdatePerimeterRing(1.0);

        if (startAutoCountdown)
        {
            _countdownTimer.Start();
        }
        else
        {
            _countdownTimer.Stop();
        }
    }

    public void SetPreviewProgressForDiag(double fraction, int displaySec)
    {
        _countdownTimer.Stop();
        _remainingSeconds = displaySec;
        UpdateCountdownVisuals(pausedByHover: false);
        UpdateLayout();
        PositionTopCenter();
        UpdatePerimeterRing(fraction);
    }

    private void OnCountdownTick(object? sender, EventArgs e)
    {
        if (!IsVisible)
        {
            _countdownTimer.Stop();
            return;
        }

        var now = DateTime.UtcNow;
        double dt = Math.Clamp((now - _lastTickUtc).TotalSeconds, 0.0, 0.25);
        _lastTickUtc = now;

        // Pause auto-enter while hovering so user never gets surprised mid-click on Snooze/Skip
        if (IsMouseOver)
        {
            UpdateCountdownVisuals(pausedByHover: true);
            return;
        }

        _remainingSeconds = Math.Max(0.0, _remainingSeconds - dt);
        double fraction = Math.Clamp(_remainingSeconds / AutoEnterTotalSeconds, 0.0, 1.0);
        UpdateCountdownVisuals(pausedByHover: false);
        UpdatePerimeterRing(fraction);

        if (_remainingSeconds <= 0.001)
        {
            _countdownTimer.Stop();
            Hide();
            _coordinator.StartBreakNow();
        }
    }

    private void UpdateCountdownVisuals(bool pausedByHover)
    {
        int sec = Math.Max(1, (int)Math.Ceiling(_remainingSeconds));
        string modeLabel = _isLongBreak ? "全屏长休" : "全屏远眺";
        SubtitleText.Text = pausedByHover
            ? $"已悬停暂停 · 移开鼠标后自动进入{modeLabel}"
            : $"{sec} 秒后自动进入{modeLabel}（悬停暂停）";
        CountdownBadgeText.Text = $"{sec}s";
    }

    private void UpdatePerimeterRing(double fraction)
    {
        double w = PillBorder.ActualWidth;
        double h = PillBorder.ActualHeight;
        if (w <= 4 || h <= 4) return;

        double thickness = CountdownRingRect.StrokeThickness;
        double insetW = Math.Max(1.0, w - thickness);
        double insetH = Math.Max(1.0, h - thickness);
        double r = Math.Min(CountdownRingRect.RadiusX, Math.Min(insetW, insetH) / 2.0);

        double perimeterPx = 2.0 * Math.Max(0, insetW - 2.0 * r)
                           + 2.0 * Math.Max(0, insetH - 2.0 * r)
                           + 2.0 * Math.PI * r;
        double dashUnits = perimeterPx / thickness;
        double visibleUnits = Math.Clamp(fraction, 0.0, 1.0) * dashUnits;

        CountdownRingRect.StrokeDashArray = visibleUnits <= 0.05
            ? new DoubleCollection { 0, dashUnits + 4 }
            : new DoubleCollection { visibleUnits, dashUnits + 4 };
        CountdownRingRect.StrokeDashOffset = 0;
    }

    private void PositionTopCenter()
    {
        var area = SystemParameters.WorkArea;
        double w = ActualWidth;
        if (w <= 0)
        {
            Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            w = DesiredSize.Width > 0 ? DesiredSize.Width : 520;
        }
        Left = area.Left + (area.Width - w) / 2.0;
        Top = area.Top + 14;
    }

    private void OnSnoozeClick(object sender, RoutedEventArgs e)
    {
        _countdownTimer.Stop();
        Hide();
        _coordinator.SnoozeReminder();
    }

    private void OnSkipClick(object sender, RoutedEventArgs e)
    {
        _countdownTimer.Stop();
        Hide();
        _coordinator.SkipCycle();
    }
}
