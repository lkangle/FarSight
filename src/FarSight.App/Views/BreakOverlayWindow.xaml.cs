using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using FarSight.App.Helpers;
using FarSight.App.Services;
using FarSight.Core.Models;

namespace FarSight.App.Views;

public partial class BreakOverlayWindow : Window
{
    private readonly AppCoordinator _coordinator;

    public BreakOverlayWindow(AppCoordinator coordinator)
    {
        InitializeComponent();
        _coordinator = coordinator;
        SourceInitialized += (_, _) => WindowAppearance.HideFromAltTab(this);
    }

    public void ShowOverlay(EngineStatus status)
    {
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;

        UpdateCountdown(status);
        if (!IsVisible)
        {
            Show();
            Activate();
        }
    }

    public void UpdateCountdown(EngineStatus status)
    {
        int rem = Math.Max(0, status.BreakRemainingSeconds);
        int total = Math.Max(1, status.BreakTotalSeconds);

        if (status.IsLongBreakActive)
        {
            OverlayBadgeText.Text = "FAR SIGHT · HOURLY LONG BREAK";
            OverlayTitleText.Text = "起身离开屏幕休息";
            OverlaySubtitleText.Text = "喝口水 · 走动伸展 · 眺望远景（请勿看手机）";
            CountdownText.FontSize = 38;
            CountdownText.Text = $"{rem / 60:D2}:{rem % 60:D2}";
        }
        else
        {
            OverlayBadgeText.Text = "FAR SIGHT · 20-20-20";
            OverlayTitleText.Text = "望向 6 米以外的远处";
            OverlaySubtitleText.Text = "放松肩颈 · 慢慢眨眼 5 次 · 让睫状肌彻底松弛";
            CountdownText.FontSize = 48;
            CountdownText.Text = rem.ToString();
        }

        double fraction = Math.Clamp((double)rem / total, 0.0, 1.0);
        ProgressArc.Data = BuildArcGeometry(86, 86, 82, fraction);
    }

    private void OnCancelBreakClick(object sender, RoutedEventArgs e)
    {
        _coordinator.CancelBreak();
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _coordinator.CancelBreak();
        }
    }

    internal static Geometry BuildArcGeometry(double cx, double cy, double radius, double fraction)
    {
        if (fraction <= 0.001) return Geometry.Empty;
        if (fraction >= 0.999) fraction = 0.999;

        double startAngle = -Math.PI / 2.0;
        double sweepAngle = fraction * 2.0 * Math.PI;
        double endAngle = startAngle + sweepAngle;

        var startPt = new Point(cx + radius * Math.Cos(startAngle), cy + radius * Math.Sin(startAngle));
        var endPt = new Point(cx + radius * Math.Cos(endAngle), cy + radius * Math.Sin(endAngle));

        bool isLargeArc = sweepAngle > Math.PI;
        var segment = new ArcSegment(endPt, new Size(radius, radius), 0, isLargeArc, SweepDirection.Clockwise, true);
        var figure = new PathFigure(startPt, new[] { segment }, false);
        return new PathGeometry(new[] { figure });
    }
}
