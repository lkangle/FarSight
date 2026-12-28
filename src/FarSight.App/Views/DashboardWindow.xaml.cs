using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using FarSight.App.Helpers;
using FarSight.App.Services;
using FarSight.Core.Engine;
using FarSight.Core.Models;
using Microsoft.Win32;

namespace FarSight.App.Views;

public partial class DashboardWindow : Window
{
    private static readonly string[] StageNames = { "日出", "日落", "夜间", "深夜" };
    private static readonly System.Windows.Media.Imaging.BitmapImage DarkBrandLogo = LoadFrozenLogo("FarSight.png");
    private static readonly System.Windows.Media.Imaging.BitmapImage LightBrandLogo = LoadFrozenLogo("FarSightLight.png");

    private static System.Windows.Media.Imaging.BitmapImage LoadFrozenLogo(string fileName)
    {
        var bmp = new System.Windows.Media.Imaging.BitmapImage();
        bmp.BeginInit();
        bmp.UriSource = new Uri($"pack://application:,,,/Assets/{fileName}", UriKind.Absolute);
        bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }
    private static readonly Dictionary<string, string> KnownAppAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["wemeetapp"] = "腾讯会议",
        ["TencentMeeting"] = "腾讯会议",
        ["Feishu"] = "飞书",
        ["Lark"] = "飞书海外",
        ["Zoom"] = "Zoom",
        ["Teams"] = "Teams",
        ["ms-teams"] = "Teams",
        ["DingTalk"] = "钉钉",
        ["obs64"] = "OBS 录屏",
        ["cloudmusic"] = "网易云音乐",
        ["QQMusic"] = "QQ 音乐",
        ["SodaMusic"] = "汽水音乐",
        ["KuGou"] = "酷狗音乐",
        ["KwMusic"] = "酷我音乐",
        ["Ximalaya"] = "喜马拉雅",
        ["咪咕音乐"] = "咪咕音乐",
        ["Spotify"] = "Spotify",
        ["AppleMusic"] = "Apple Music",
        ["iTunes"] = "iTunes",
        ["lx-music-desktop"] = "洛雪音乐",
        ["MusicFree"] = "MusicFree",
        ["YesPlayMusic"] = "YesPlayMusic",
        ["Listen1"] = "Listen 1",
        ["foobar2000"] = "foobar2000",
        ["MusicBee"] = "MusicBee",
        ["AIMP"] = "AIMP",
        ["Cider"] = "Cider",
        ["PotPlayerMini64"] = "PotPlayer",
        ["vlc"] = "VLC",
        ["bilibili"] = "哔哩哔哩",
        ["chrome"] = "Chrome",
        ["msedge"] = "Edge",
        ["Code"] = "VS Code",
        ["WeChat"] = "微信",
        ["Weixin"] = "微信"
    };

    private readonly AppCoordinator _coordinator;
    private readonly List<ScheduleRowModel> _scheduleRows = new();
    private readonly DispatcherTimer _autoRefreshTimer;
    private readonly DispatcherTimer _rulesAutoSaveTimer;
    private readonly DispatcherTimer _rulesFeedbackResetTimer;
    private ScheduleRowModel? _activePopupRow;
    private bool _activePopupIsBrightness;
    private bool _suppressPopupSlider;
    private bool _suppressRuleSliders = true;
    private bool _hasPendingRulesSave;
    private bool _isDayView = true;
    private bool _allowRealClose;
    private DateTime _selectedDate = DateTime.Now.Date;
    private DateTime _lastKnownToday = DateTime.Now.Date;

    public DashboardWindow(AppCoordinator coordinator)
    {
        InitializeComponent();
        UpdateBrandLogo();
        _coordinator = coordinator;
        _autoRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _autoRefreshTimer.Tick += (_, _) =>
        {
            if (IsVisible && WindowState != WindowState.Minimized && PageStats.Visibility == Visibility.Visible)
            {
                LoadSidebarMonitor();
                LoadStats();
            }
        };
        _rulesAutoSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _rulesAutoSaveTimer.Tick += (_, _) =>
        {
            _rulesAutoSaveTimer.Stop();
            CommitRulesAutoSave("✓ 规则已自动保存并生效");
        };
        _rulesFeedbackResetTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _rulesFeedbackResetTimer.Tick += (_, _) =>
        {
            _rulesFeedbackResetTimer.Stop();
            ResetTransientFeedbackLabels();
        };

        SourceInitialized += (_, _) =>
        {
            WindowAppearance.ApplyWin11Style(this, isDark: ThemeManager.IsCurrentlyDark, roundedCorners: true);
            // Cloak until WPF finishes painting its very first frame -> 0ms blank-background flash!
            WindowAppearance.SetCloaked(this, true);
        };
        ContentRendered += (_, _) =>
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Render, () => WindowAppearance.SetCloaked(this, false));
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && AppRulesModalOverlay.Visibility == Visibility.Visible && !RunningAppsPopup.IsOpen)
            {
                CloseAppRulesModal();
                e.Handled = true;
            }
        };
        ThemeManager.ThemeChanged += OnThemeChanged;
        _coordinator.DisplayStateChanged += OnDisplayStateChanged;
        _coordinator.Updater.StateChanged += OnUpdateStateChanged;
        StateChanged += (_, _) => UpdateAutoRefreshTimerState();
        IsVisibleChanged += (_, _) => UpdateAutoRefreshTimerState();
        Closing += (_, e) =>
        {
            FlushPendingRulesAutoSave();
            if (!_allowRealClose)
            {
                // Hide to tray instead of tearing down visual tree so reopening Settings is instant (~3ms),
                // while clearing transient view state so reopening feels like a freshly opened window.
                ResetTransientViewState();
                e.Cancel = true;
                Hide();
            }
        };
        Closed += (_, _) =>
        {
            _autoRefreshTimer.Stop();
            _rulesAutoSaveTimer.Stop();
            _rulesFeedbackResetTimer.Stop();
            ThemeManager.ThemeChanged -= OnThemeChanged;
            _coordinator.DisplayStateChanged -= OnDisplayStateChanged;
            _coordinator.Updater.StateChanged -= OnUpdateStateChanged;
        };
        LoadAllData();
        ApplyUpdateStateToUi(_coordinator.Updater.LatestResult);
        UpdateAutoRefreshTimerState();
    }

    public void ForceClose()
    {
        _allowRealClose = true;
        Close();
    }

    private void OnDisplayStateChanged()
    {
        if (!IsVisible) return;
        Dispatcher.BeginInvoke(() =>
        {
            LoadSidebarMonitor();
            if (PageStats.Visibility == Visibility.Visible)
            {
                LoadStats();
            }
        });
    }

    private void UpdateAutoRefreshTimerState()
    {
        bool shouldRun = IsVisible && WindowState != WindowState.Minimized && PageStats?.Visibility == Visibility.Visible;
        if (shouldRun && !_autoRefreshTimer.IsEnabled)
        {
            _autoRefreshTimer.Start();
        }
        else if (!shouldRun && _autoRefreshTimer.IsEnabled)
        {
            _autoRefreshTimer.Stop();
        }
    }

    private void UpdateBrandLogo()
    {
        if (BrandLogoImage != null)
        {
            BrandLogoImage.Source = ThemeManager.IsCurrentlyDark ? DarkBrandLogo : LightBrandLogo;
        }
    }

    private void OnThemeChanged(bool isDark)
    {
        Dispatcher.BeginInvoke(() =>
        {
            UpdateBrandLogo();
            HighlightThemeButtons();
            LoadStats();
            RebuildScheduleRows(ParseScheduleInputs() is { Count: > 0 } cur
                ? cur
                : DisplayScheduleCalculator.GetEffectiveSchedule(DateTime.Today, _coordinator.Settings));
            RebuildAppRuleChips();
            RenderCurveCanvas();
        });
    }

    private void OnThemeModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string mode })
        {
            _coordinator.SetThemeMode(mode);
            HighlightThemeButtons();
            string label = mode switch { "Light" => "日间", "Dark" => "夜间", _ => "自动（随日出日落）" };
            ShowGeneralAutoSaveFeedback($"✓ 外观主题已切换为 {label}");
        }
    }

    private void HighlightThemeButtons()
    {
        string mode = _coordinator.Settings.ThemeMode;
        var activeStyle = (Style)FindResource("ActiveThemeSwitchChipButton");
        var normalStyle = (Style)FindResource("ThemeSwitchChipButton");

        foreach (var btn in new[] { ThemeAutoBtn, ThemeLightBtn, ThemeDarkBtn })
        {
            bool active = string.Equals(btn.Tag as string, mode, StringComparison.OrdinalIgnoreCase);
            btn.Style = active ? activeStyle : normalStyle;
        }
    }

    public void SelectTab(int index)
    {
        switch (index)
        {
            case 1: NavDisplay.IsChecked = true; break;
            case 2: NavRules.IsChecked = true; break;
            case 3: NavGeneral.IsChecked = true; break;
            default: NavStats.IsChecked = true; index = 0; break;
        }
        SwitchPage(index);
    }

    /// <summary>
    /// Resets transient view state when reopening a hidden window so it behaves like a fresh window
    /// (while keeping in-session state intact when switching tabs while the window remains open).
    /// </summary>
    public void PrepareForReopen()
    {
        ResetTransientViewState();
    }

    private void ResetTransientViewState()
    {
        DateTime today = DateTime.Now.Date;
        _selectedDate = today;
        _lastKnownToday = today;
        _isDayView = true;

        if (ValueSliderPopup != null) ValueSliderPopup.IsOpen = false;
        CloseAppRulesModal();
        _rulesFeedbackResetTimer.Stop();
        ResetTransientFeedbackLabels();
    }

    private void ResetTransientFeedbackLabels()
    {
        var muted = ThemeManager.GetBrush("TextMutedBrush");
        if (SaveFeedbackText != null)
        {
            SaveFeedbackText.Foreground = muted;
            SaveFeedbackText.Text = "修改自动生效";
        }
        if (AppsFeedbackText != null)
        {
            AppsFeedbackText.Foreground = muted;
            AppsFeedbackText.Text = "修改自动生效";
        }
        if (GeneralFeedbackText != null)
        {
            GeneralFeedbackText.Foreground = muted;
            GeneralFeedbackText.Text = "修改自动生效";
        }
    }

    public void LoadAllData()
    {
        HighlightThemeButtons();
        LoadSidebarMonitor();
        LoadStats();
        LoadSettingsForm();
        RenderCurveCanvas();
    }

    private void SwitchPage(int index)
    {
        if (PageStats == null) return;

        CloseAppRulesModal();
        PageStats.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        PageDisplay.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        PageRules.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        PageGeneral.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;

        (PageTitleText.Text, PageSubtitleText.Text) = index switch
        {
            1 => ("亮度与色温", "外接屏 DDC/CI 硬件背光与全天平滑色温曲线"),
            2 => ("护眼节律", "20-20-20 微远眺、离屏长休与智能场景免打扰"),
            3 => ("通用设置", "外观主题、开机自启、版本更新与本地数据管理"),
            _ => ("用眼概览", "每日盯屏节奏、连续专注时长与休息达成率")
        };

        if (index == 0)
        {
            LoadStats();
        }
        else if (index == 1)
        {
            Dispatcher.BeginInvoke(RenderCurveCanvas);
        }
        else if (index == 2)
        {
            RefreshAppRuleCountBadges();
        }
        else if (index == 3)
        {
            ApplyUpdateStateToUi(_coordinator.Updater.LatestResult);
        }
        UpdateAutoRefreshTimerState();
    }

    private void LoadSidebarMonitor()
    {
        _coordinator.RefreshNightLightState();
        string name = _coordinator.GetPrimaryMonitorName();
        int idx = name.IndexOf('(');
        SidebarMonitorName.Text = idx > 0 ? name[..idx].Trim() : name;
        string nlState = _coordinator.IsNightLightEnabled
            ? $"夜间强度 {_coordinator.CurrentNightLightStrengthPercent}%"
            : "夜间模式关";
        SidebarMonitorMetrics.Text = $"{_coordinator.CurrentBrightness}% · {nlState}";
    }

    public void SetStatsScope(bool isDayView)
    {
        _isDayView = isDayView;
        LoadStats();
    }

    private void LoadStats()
    {
        DateTime todayDate = DateTime.Now.Date;
        if (todayDate != _lastKnownToday)
        {
            if (_selectedDate == _lastKnownToday)
            {
                _selectedDate = todayDate;
            }
            _lastKnownToday = todayDate;
        }
        if (_selectedDate > todayDate) _selectedDate = todayDate;

        // Update Day/Week segmented toggle without layout shift
        var activeStyle = (Style)FindResource("ActiveThemeSwitchChipButton");
        var normalStyle = (Style)FindResource("ThemeSwitchChipButton");
        ScopeDayBtn.Style = _isDayView ? activeStyle : normalStyle;
        ScopeWeekBtn.Style = _isDayView ? normalStyle : activeStyle;

        DayStepperGrid.Visibility = _isDayView ? Visibility.Visible : Visibility.Collapsed;
        WeekRangeLabel.Visibility = _isDayView ? Visibility.Collapsed : Visibility.Visible;
        HourlyChartView.Visibility = _isDayView ? Visibility.Visible : Visibility.Collapsed;
        WeeklyChartView.Visibility = _isDayView ? Visibility.Collapsed : Visibility.Visible;

        var recent = _coordinator.LoadRecentSummaries(30);

        if (_isDayView)
        {
            RenderDayStatsView(recent, todayDate);
        }
        else
        {
            RenderWeekStatsView(recent, todayDate);
        }
    }

    private void RenderDayStatsView(IReadOnlyList<DailySummary> recent, DateTime todayDate)
    {
        string activeKey = _selectedDate.ToString("yyyy-MM-dd");
        bool isToday = _selectedDate == todayDate;
        string dayPrefix = isToday ? "今日" : _selectedDate.ToString("MM-dd");

        CurrentDateBtn.Content = isToday ? "今天" : _selectedDate.ToString("MM-dd");
        CurrentDateBtn.Foreground = isToday
            ? ThemeManager.GetBrush("TextPrimaryBrush")
            : ThemeManager.GetBrush("AccentBrush");
        CurrentDateBtn.ToolTip = isToday ? "当前为今天" : "点击快速回到今天";
        NextDayBtn.IsEnabled = !isToday;
        NextDayBtn.Opacity = isToday ? 0.35 : 1.0;
        PrevDayBtn.IsEnabled = (todayDate - _selectedDate).TotalDays < 29;
        PrevDayBtn.Opacity = PrevDayBtn.IsEnabled ? 1.0 : 0.35;

        ChartTitleText.Text = isToday ? "今日每小时盯屏分布" : $"{dayPrefix} 每小时盯屏分布";
        ChartSubtitleText.Text = isToday ? "24 小时粒度 · 自动实时刷新" : "24 小时粒度 · 历史单日复盘";

        DailySummary? selected = isToday
            ? _coordinator.GetTodaySummary()
            : recent.FirstOrDefault(x => x.Date == activeKey);

        KpiActiveTitle.Text = $"{dayPrefix}活跃盯屏";
        KpiStreakTitle.Text = $"{dayPrefix}最长连盯";
        KpiRestsTitle.Text = "20-20-20 有效休息";
        CategorySectionTitle.Text = $"{dayPrefix}用眼场景分布";

        if (selected == null || (selected.ActiveSeconds == 0 && !isToday))
        {
            KpiTodayActive.Text = "0 分钟";
            KpiTodaySpan.Text = "时段：当日无记录";
            KpiLongestStreak.Text = "0 分钟";
            KpiStreakWindow.Text = "窗口：-";
            KpiRestsCount.Text = "0 次";
            KpiRestsBreakdown.Text = "远眺 0 · 自动休 0";
            KpiOpticalTitle.Text = $"{dayPrefix}光学均态";
            KpiOpticalState.Text = "暂无记录";
            KpiNightHigh.Text = "夜间高亮：0m";
        }
        else
        {
            KpiTodayActive.Text = FormatDurationFriendly(selected.ActiveSeconds);
            KpiTodaySpan.Text = (selected.FirstActiveTime != null && selected.LastActiveTime != null)
                ? $"时段：{selected.FirstActiveTime} - {selected.LastActiveTime}"
                : "时段：尚无记录";

            int longestSec = isToday
                ? Math.Max(selected.LongestStreakSeconds, _coordinator.CurrentStatus.CurrentContinuousStreakSeconds)
                : selected.LongestStreakSeconds;
            KpiLongestStreak.Text = $"{Math.Round(longestSec / 60.0, 1):0.#} 分钟";
            KpiStreakWindow.Text = selected.LongestStreakWindow != null
                ? $"窗口：{selected.LongestStreakWindow}"
                : (isToday ? "窗口：实时统计中" : "窗口：-");

            int autoRests = selected.AutoRestsCompleted + selected.LockRestsCompleted;
            KpiRestsCount.Text = $"{selected.BreaksCompleted + autoRests} 次";
            KpiRestsBreakdown.Text = $"远眺 {selected.BreaksCompleted} · 自动休 {autoRests}";

            if (isToday)
            {
                KpiOpticalTitle.Text = "当前光学状态";
                string opticalNl = _coordinator.IsNightLightEnabled
                    ? $"强度 {_coordinator.CurrentNightLightStrengthPercent}%"
                    : "夜间关";
                KpiOpticalState.Text = _coordinator.SupportsHardwareBrightness
                    ? $"{_coordinator.CurrentBrightness}% · {opticalNl}"
                    : opticalNl;
            }
            else
            {
                KpiOpticalTitle.Text = $"{dayPrefix}夜间均态";
                if (selected.AvgNightBrightness.HasValue && selected.AvgNightKelvin.HasValue)
                {
                    int avgStrength = NightLightBlobCodec.KelvinToStrengthPercent(selected.AvgNightKelvin.Value);
                    KpiOpticalState.Text = $"{Math.Round(selected.AvgNightBrightness.Value):0}% · 强度 {avgStrength}%";
                }
                else if (selected.AvgDayBrightness.HasValue)
                {
                    KpiOpticalTitle.Text = $"{dayPrefix}日间均亮";
                    KpiOpticalState.Text = $"{Math.Round(selected.AvgDayBrightness.Value):0}%";
                }
                else
                {
                    KpiOpticalState.Text = "无光学采样";
                }
            }
            KpiNightHigh.Text = $"夜间高亮：{selected.NightHighBrightnessMinutes:0.#}m";
        }

        BuildHourlyColumnChart(selected, isToday);
        BuildCategoryBar(selected?.CategorySeconds, dayPrefix, isToday);
    }

    private void RenderWeekStatsView(IReadOnlyList<DailySummary> recent, DateTime todayDate)
    {
        DateTime startDate = todayDate.AddDays(-6);
        WeekRangeLabel.Content = "近 7 天 · 今天";
        WeekRangeLabel.ToolTip = $"{startDate:MM-dd} ~ {todayDate:MM-dd}（点击快速回到今天）";
        ChartTitleText.Text = "近 7 天活跃盯屏趋势";
        ChartSubtitleText.Text = "点击任意一天柱条可下钻查看当日 24 小时分布";

        var weekDays = new List<DailySummary>();
        for (int i = 6; i >= 0; i--)
        {
            string key = todayDate.AddDays(-i).ToString("yyyy-MM-dd");
            var found = i == 0
                ? _coordinator.GetTodaySummary()
                : recent.FirstOrDefault(x => x.Date == key);
            if (found != null) weekDays.Add(found);
        }

        int totalActiveSec = weekDays.Sum(d => d.ActiveSeconds);
        int activeDayCount = Math.Max(1, weekDays.Count(d => d.ActiveSeconds > 0));
        int avgDailySec = totalActiveSec / activeDayCount;

        KpiActiveTitle.Text = "近 7 天总活跃";
        KpiTodayActive.Text = FormatDurationFriendly(totalActiveSec);
        KpiTodaySpan.Text = $"活跃日均：{FormatDurationFriendly(avgDailySec)}";

        var worstDay = weekDays.OrderByDescending(d => d.LongestStreakSeconds).FirstOrDefault();
        int longestWeekSec = Math.Max(
            worstDay?.LongestStreakSeconds ?? 0,
            _coordinator.CurrentStatus.CurrentContinuousStreakSeconds);
        KpiStreakTitle.Text = "7 天最长连盯";
        KpiLongestStreak.Text = $"{Math.Round(longestWeekSec / 60.0, 1):0.#} 分钟";
        KpiStreakWindow.Text = worstDay != null && worstDay.LongestStreakSeconds > 0
            ? $"发生于 {worstDay.Date[5..]} {worstDay.LongestStreakWindow}"
            : "窗口：暂无记录";

        int breaks = weekDays.Sum(d => d.BreaksCompleted);
        int autoRests = weekDays.Sum(d => d.AutoRestsCompleted + d.LockRestsCompleted);
        KpiRestsTitle.Text = "7 天有效休息";
        KpiRestsCount.Text = $"{breaks + autoRests} 次";
        KpiRestsBreakdown.Text = $"远眺 {breaks} · 自动休 {autoRests}";

        KpiOpticalTitle.Text = "当前光学状态";
        string opticalNl = _coordinator.IsNightLightEnabled
            ? $"强度 {_coordinator.CurrentNightLightStrengthPercent}%"
            : "夜间关";
        KpiOpticalState.Text = _coordinator.SupportsHardwareBrightness
            ? $"{_coordinator.CurrentBrightness}% · {opticalNl}"
            : opticalNl;
        double nightHighMin = Math.Round(weekDays.Sum(d => d.NightHighBrightnessSeconds) / 60.0, 1);
        KpiNightHigh.Text = $"7 天夜间高亮：{nightHighMin:0.#}m";

        var mergedCategories = new Dictionary<string, int>();
        foreach (var d in weekDays)
        {
            foreach (var kv in d.CategorySeconds)
            {
                mergedCategories[kv.Key] = mergedCategories.GetValueOrDefault(kv.Key) + kv.Value;
            }
        }

        CategorySectionTitle.Text = "近 7 天用眼场景分布";
        BuildWeeklyColumnChart(weekDays, todayDate);
        BuildCategoryBar(mergedCategories, "近 7 天", isToday: true);
    }

    private void BuildHourlyColumnChart(DailySummary? day, bool isToday)
    {
        HourlyBarsGrid.Children.Clear();
        HourlyAxisGrid.Children.Clear();

        var hours = day?.HourlyActiveSeconds is { Length: 24 } arr ? arr : new int[24];
        int peakSec = hours.Max();
        double maxScaleSec = Math.Max(600.0, Math.Min(3600.0, Math.Ceiling(peakSec / 600.0) * 600.0));
        if (peakSec > maxScaleSec) maxScaleSec = peakSec;

        HourlyPeakLabel.Text = peakSec > 0
            ? $"峰值：{Math.Round(peakSec / 60.0, 1):0.#}m / 小时"
            : "峰值：0m / 小时";

        var accentBrush = ThemeManager.GetBrush("AccentBrush");
        var barGradBrush = ThemeManager.GetBrush("ChartBarGradientBrush");
        var lateGradBrush = ThemeManager.GetBrush("ChartBarLateGradientBrush");
        var trackBrush = ThemeManager.GetBrush("BgChartTrackBrush");
        var mutedBrush = ThemeManager.GetBrush("TextMutedBrush");
        var secondaryBrush = ThemeManager.GetBrush("TextSecondaryBrush");

        int currentHour = DateTime.Now.Hour;

        for (int h = 0; h < 24; h++)
        {
            int sec = hours[h];
            double mins = Math.Round(sec / 60.0, 1);
            bool isLateNight = h >= 22 || h < 5;
            bool isNowHour = isToday && h == currentHour;

            var cell = new Border
            {
                Background = Brushes.Transparent,
                Padding = new Thickness(0, 2, 0, 2),
                Cursor = Cursors.Hand,
                ToolTip = sec > 0
                    ? (isLateNight ? $"{h:D2}:00 · {mins:0.#} 分钟（深夜）" : $"{h:D2}:00 · {mins:0.#} 分钟")
                    : $"{h:D2}:00 · 无活跃记录"
            };
            ToolTipService.SetInitialShowDelay(cell, 60);
            ToolTipService.SetBetweenShowDelay(cell, 0);
            ToolTipService.SetPlacement(cell, System.Windows.Controls.Primitives.PlacementMode.Top);

            // Sleek 14px rounded capsule track with vertical coral/amber gradient fill
            var track = new Border
            {
                Background = trackBrush,
                CornerRadius = new CornerRadius(7),
                Width = 14,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Stretch,
                ClipToBounds = true
            };
            cell.MouseEnter += (_, _) => track.Opacity = 0.88;
            cell.MouseLeave += (_, _) => track.Opacity = 1.0;

            if (sec > 0)
            {
                double ratio = Math.Clamp(sec / maxScaleSec, 0.08, 1.0);
                var fillGrid = new Grid();
                fillGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.0 - ratio, GridUnitType.Star) });
                fillGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(ratio, GridUnitType.Star) });

                var fillBar = new Border
                {
                    Background = isLateNight ? lateGradBrush : barGradBrush,
                    CornerRadius = new CornerRadius(7)
                };
                Grid.SetRow(fillBar, 1);
                fillGrid.Children.Add(fillBar);
                track.Child = fillGrid;
            }

            cell.Child = track;
            HourlyBarsGrid.Children.Add(cell);

            // Bottom 24h axis labels (every 3h + 23 for clean uncrowded rhythm)
            bool showTick = h % 3 == 0 || h == 23;
            var tickText = new TextBlock
            {
                Text = showTick ? $"{h:D2}" : string.Empty,
                FontSize = 10,
                Foreground = isNowHour ? accentBrush : (showTick ? secondaryBrush : mutedBrush),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 4, 0, 0)
            };
            HourlyAxisGrid.Children.Add(tickText);
        }
    }

    private void BuildWeeklyColumnChart(IReadOnlyList<DailySummary> weekDays, DateTime todayDate)
    {
        WeeklyChartGrid.Children.Clear();
        int peakDaySec = weekDays.Select(x => x.ActiveSeconds).DefaultIfEmpty(0).Max();
        double maxSec = Math.Max(3600.0, peakDaySec);
        WeeklyPeakLabel.Text = peakDaySec > 0
            ? $"最高：{Math.Round(peakDaySec / 3600.0, 1):0.#}h / 天"
            : "最高：0h / 天";

        var accentBrush = ThemeManager.GetBrush("AccentBrush");
        var barGradBrush = ThemeManager.GetBrush("ChartBarGradientBrush");
        var pastGradBrush = ThemeManager.GetBrush("ChartBarPastGradientBrush");
        var trackBrush = ThemeManager.GetBrush("BgChartTrackBrush");
        var secondaryBrush = ThemeManager.GetBrush("TextSecondaryBrush");
        var hoverTileBrush = ThemeManager.GetBrush("NavHoverBgBrush");

        string[] weekDayNames = { "周日", "周一", "周二", "周三", "周四", "周五", "周六" };

        for (int i = 6; i >= 0; i--)
        {
            DateTime colDate = todayDate.AddDays(-i);
            string dateKey = colDate.ToString("yyyy-MM-dd");
            bool isToday = i == 0;
            bool isYesterday = i == 1;

            var day = weekDays.FirstOrDefault(x => x.Date == dateKey);
            int activeSec = day?.ActiveSeconds ?? 0;
            int rests = day == null ? 0 : (day.BreaksCompleted + day.AutoRestsCompleted + day.LockRestsCompleted);
            string dayLabel = isToday ? "今天" : (isYesterday ? "昨天" : weekDayNames[(int)colDate.DayOfWeek]);
            string durationLabel = activeSec > 0 ? FormatDurationFriendly(activeSec) : "无记录";

            var colCard = new Border
            {
                Margin = new Thickness(4, 0, 4, 0),
                Padding = new Thickness(4, 4, 4, 2),
                CornerRadius = new CornerRadius(12),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                ToolTip = $"{dayLabel} ({dateKey[5..]}) · {durationLabel} · {rests} 次休息（点击下钻）"
            };
            ToolTipService.SetInitialShowDelay(colCard, 60);
            ToolTipService.SetBetweenShowDelay(colCard, 0);
            ToolTipService.SetPlacement(colCard, System.Windows.Controls.Primitives.PlacementMode.Top);

            // Clean 2-row column: wide 32px rounded capsule + bottom day label (matching HTML Week view)
            var col = new Grid();
            col.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            col.RowDefinitions.Add(new RowDefinition { Height = new GridLength(22) });

            var barHost = new Border
            {
                Background = trackBrush,
                CornerRadius = new CornerRadius(10),
                Width = 32,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Stretch,
                Margin = new Thickness(0, 2, 0, 0),
                ClipToBounds = true
            };

            DateTime capturedDate = colDate;
            colCard.MouseEnter += (_, _) => colCard.Background = hoverTileBrush;
            colCard.MouseLeave += (_, _) => colCard.Background = Brushes.Transparent;
            colCard.MouseLeftButtonUp += (_, _) =>
            {
                _selectedDate = capturedDate;
                _isDayView = true;
                LoadStats();
            };
            if (activeSec > 0)
            {
                double ratio = Math.Clamp(activeSec / maxSec, 0.10, 1.0);
                var fillGrid = new Grid();
                fillGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.0 - ratio, GridUnitType.Star) });
                fillGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(ratio, GridUnitType.Star) });

                var fill = new Border
                {
                    Background = isToday ? barGradBrush : pastGradBrush,
                    CornerRadius = new CornerRadius(10)
                };
                Grid.SetRow(fill, 1);
                fillGrid.Children.Add(fill);
                barHost.Child = fillGrid;
            }
            Grid.SetRow(barHost, 0);

            var bottomLabel = new TextBlock
            {
                Text = dayLabel,
                FontSize = 11,
                Foreground = isToday ? accentBrush : secondaryBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom
            };
            Grid.SetRow(bottomLabel, 1);

            col.Children.Add(barHost);
            col.Children.Add(bottomLabel);
            colCard.Child = col;
            WeeklyChartGrid.Children.Add(colCard);
        }
    }

    private void BuildCategoryBar(Dictionary<string, int>? categories, string dayPrefix, bool isToday)
    {
        CategoryBarGrid.Children.Clear();
        CategoryBarGrid.ColumnDefinitions.Clear();
        CategoryLegendPanel.Children.Clear();

        if (categories == null || categories.Count == 0 || categories.Values.Sum() == 0)
        {
            CategoryLegendPanel.Children.Add(new TextBlock
            {
                Text = isToday
                    ? "暂无场景数据，正常使用电脑几分钟后自动呈现。"
                    : $"{dayPrefix} 暂无记录到的用眼场景数据。",
                FontSize = 11.5,
                Foreground = ThemeManager.GetBrush("TextMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
            return;
        }

        int total = categories.Values.Sum();
        int colIdx = 0;
        int legendCount = 0;
        foreach (var kv in categories.OrderByDescending(k => k.Value))
        {
            if (kv.Value <= 0) continue;
            var brush = GetCategoryBrush(kv.Key);
            CategoryBarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(kv.Value, GridUnitType.Star) });
            var seg = new Border { Background = brush };
            Grid.SetColumn(seg, colIdx++);
            CategoryBarGrid.Children.Add(seg);

            if (legendCount < 5)
            {
                double pct = Math.Round(100.0 * kv.Value / total);
                double mins = Math.Round(kv.Value / 60.0, 1);
                var legendItem = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center };
                legendItem.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = brush, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center });
                legendItem.Children.Add(new TextBlock
                {
                    Text = $"{TranslateCategory(kv.Key)} {mins:0.#}m ({pct}%)",
                    FontSize = 11.5,
                    Foreground = ThemeManager.GetBrush("TextSecondaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center
                });
                CategoryLegendPanel.Children.Add(legendItem);
                legendCount++;
            }
        }
    }

    private static string FormatDurationFriendly(int seconds)
    {
        if (seconds < 3600)
        {
            return $"{Math.Round(seconds / 60.0, 1):0.#} 分钟";
        }
        return $"{Math.Round(seconds / 3600.0, 1):0.0} 小时";
    }

    private void LoadSettingsForm()
    {
        var s = _coordinator.Settings;
        var monitors = _coordinator.GetMonitors();
        DetectedMonitorText.Text = monitors.Count > 0
            ? string.Join(" · ", monitors.Select(m => m.Name))
            : "默认显示器";

        bool hasDdc = _coordinator.SupportsHardwareBrightness;
        DdcBadgeText.Text = hasDdc ? "DDC/CI 已连接" : "仅软件色温";

        AutoScheduleCheck.IsChecked = s.AutoDisplayScheduleEnabled;
        GammaEnabledCheck.IsChecked = s.EnableColorTempGamma;
        BreakDimCheck.IsChecked = s.DimMonitorDuringBreak;

        _suppressRuleSliders = true;
        try
        {
            WorkIntervalSlider.Value = Math.Clamp(s.WorkIntervalMinutes, 5, 60);
            BreakDurationSlider.Value = Math.Clamp(s.BreakDurationSeconds, 10, 60);
            SnoozeMinutesSlider.Value = Math.Clamp(s.SnoozeMinutes, 1, 15);
            AutoIdleResetSlider.Value = Math.Clamp(s.AutoIdleResetSeconds, 30, 300);
            RefreshRuleSliderLabels();
            LongBreakCheck.IsChecked = s.EnableLongBreak;
            RefreshLongBreakPills();
            BreakEndChimeCheck.IsChecked = s.PlayBreakEndChime;
            DndCheck.IsChecked = s.EnableMeetingAndFullscreenDnd;
            AutoStartCheck.IsChecked = s.AutoStartWithWindows;
            AutoUpdateCheck.IsChecked = s.AutoCheckUpdates;
        }
        finally
        {
            _suppressRuleSliders = false;
        }

        CurrentVersionText.Text = AppUpdateService.CurrentVersionLabel;
        DataDirectoryPathText.Text = $"便携路径：{_coordinator.DataDirectory}";
        RebuildScheduleRows(DisplayScheduleCalculator.GetEffectiveSchedule(DateTime.Today, s));
        RefreshAppRuleCountBadges();
        RebuildAppRuleChips();
    }

    private void RebuildScheduleRows(List<SchedulePoint> points)
    {
        ScheduleRowsPanel.Children.Clear();
        _scheduleRows.Clear();

        var cellStyle = (Style)FindResource("CompactCellInput");
        var secondaryBrush = (Brush)FindResource("TextSecondaryBrush");
        var accentBrush = (Brush)FindResource("AccentBrush");
        var warmBrush = (Brush)FindResource("WarmAccentBrush");

        var ordered = points.OrderBy(p => p.TotalMinutes).ToList();
        for (int i = 0; i < ordered.Count; i++)
        {
            var pt = ordered[i];
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(114) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(138) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(142) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var stageText = new TextBlock
            {
                Text = i < StageNames.Length ? StageNames[i] : $"节点 {i + 1}",
                FontSize = 12,
                Foreground = secondaryBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0)
            };

            var timeBox = new TextBox { Text = pt.TimeLabel, Style = cellStyle, Margin = new Thickness(6, 0, 6, 0) };

            var (brightPill, brightText, brightFill) = CreateValuePill($"{pt.Brightness}%", pt.Brightness / 100.0, accentBrush);
            var (kelvinPill, kelvinText, kelvinFill) = CreateValuePill($"{pt.Kelvin}K", (pt.Kelvin - 2700.0) / (6500.0 - 2700.0), warmBrush);

            var swatch = new Border
            {
                Height = 14,
                CornerRadius = new CornerRadius(7),
                Margin = new Thickness(14, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Background = BuildKelvinPreviewBrush(pt.Kelvin, pt.Brightness)
            };

            var rowModel = new ScheduleRowModel(
                timeBox,
                Math.Clamp(pt.Brightness, 0, 100),
                Math.Clamp(pt.Kelvin, 2700, 6500),
                brightPill, brightText, brightFill,
                kelvinPill, kelvinText, kelvinFill,
                swatch);

            timeBox.TextChanged += (_, _) => RenderCurveCanvas();

            brightPill.MouseLeftButtonUp += (_, _) => OpenValueSliderPopup(rowModel, isBrightness: true, brightPill);
            brightPill.MouseWheel += (_, e) =>
            {
                int step = e.Delta > 0 ? 2 : -2;
                UpdateScheduleRowValue(rowModel, isBrightness: true, rowModel.Brightness + step);
                e.Handled = true;
            };

            kelvinPill.MouseLeftButtonUp += (_, _) => OpenValueSliderPopup(rowModel, isBrightness: false, kelvinPill);
            kelvinPill.MouseWheel += (_, e) =>
            {
                int step = e.Delta > 0 ? 100 : -100;
                UpdateScheduleRowValue(rowModel, isBrightness: false, rowModel.Kelvin + step);
                e.Handled = true;
            };

            Grid.SetColumn(stageText, 0);
            Grid.SetColumn(timeBox, 1);
            Grid.SetColumn(brightPill, 2);
            Grid.SetColumn(kelvinPill, 3);
            Grid.SetColumn(swatch, 4);

            grid.Children.Add(stageText);
            grid.Children.Add(timeBox);
            grid.Children.Add(brightPill);
            grid.Children.Add(kelvinPill);
            grid.Children.Add(swatch);

            ScheduleRowsPanel.Children.Add(grid);
            _scheduleRows.Add(rowModel);
        }
    }

    private (Border Pill, TextBlock Label, Border ProgressFill) CreateValuePill(string text, double ratio, Brush barBrush)
    {
        var pill = new Border
        {
            Height = 32,
            Margin = new Thickness(6, 0, 6, 0),
            Background = ThemeManager.GetBrush("BgInputBrush"),
            BorderBrush = ThemeManager.GetBrush("BorderSubtleBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Cursor = Cursors.Hand,
            ClipToBounds = true,
            ToolTip = "点击滑块调节，或直接滚轮微调"
        };

        var root = new Grid();
        var label = new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 2)
        };

        var barTrack = new Border
        {
            Height = 2.5,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = ThemeManager.GetBrush("SliderTrackBrush")
        };
        var barFill = new Border
        {
            Height = 2.5,
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = barBrush,
            Width = Math.Clamp(ratio, 0.0, 1.0) * 124.0
        };
        barTrack.Child = barFill;

        root.Children.Add(label);
        root.Children.Add(barTrack);
        pill.Child = root;

        pill.MouseEnter += (_, _) =>
        {
            pill.BorderBrush = ThemeManager.GetBrush("BorderHoverBrush");
            pill.Background = ThemeManager.GetBrush("BgCardHoverBrush");
        };
        pill.MouseLeave += (_, _) =>
        {
            pill.BorderBrush = ThemeManager.GetBrush("BorderSubtleBrush");
            pill.Background = ThemeManager.GetBrush("BgInputBrush");
        };

        return (pill, label, barFill);
    }

    private void OpenValueSliderPopup(ScheduleRowModel row, bool isBrightness, UIElement placementTarget)
    {
        _activePopupRow = row;
        _activePopupIsBrightness = isBrightness;
        _suppressPopupSlider = true;
        try
        {
            if (isBrightness)
            {
                PopupTitleText.Text = "滑动调整硬件亮度";
                PopupValueText.Text = $"{row.Brightness}%";
                PopupValueText.Foreground = (Brush)FindResource("AccentBrush");
                PopupSlider.Minimum = 0;
                PopupSlider.Maximum = 100;
                PopupSlider.SmallChange = 1;
                PopupSlider.LargeChange = 5;
                PopupSlider.Tag = ThemeManager.GetBrush("AccentBrush");
                PopupSlider.Value = row.Brightness;
            }
            else
            {
                int strength = NightLightBlobCodec.KelvinToStrengthPercent(row.Kelvin);
                PopupTitleText.Text = "滑动调整色温（Win11 强度）";
                PopupValueText.Text = $"{row.Kelvin}K · {strength}%";
                PopupValueText.Foreground = ThemeManager.GetBrush("WarmAccentBrush");
                PopupSlider.Minimum = 2700;
                PopupSlider.Maximum = 6500;
                PopupSlider.SmallChange = 100;
                PopupSlider.LargeChange = 200;
                PopupSlider.Tag = ThemeManager.GetBrush("WarmAccentBrush");
                PopupSlider.Value = row.Kelvin;
            }
        }
        finally
        {
            _suppressPopupSlider = false;
        }

        ValueSliderPopup.PlacementTarget = placementTarget;
        ValueSliderPopup.IsOpen = true;
    }

    private void OnPopupSliderValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressPopupSlider || _activePopupRow == null) return;
        int val = _activePopupIsBrightness
            ? (int)Math.Round(e.NewValue)
            : (int)(Math.Round(e.NewValue / 100.0) * 100);
        UpdateScheduleRowValue(_activePopupRow, _activePopupIsBrightness, val);
    }

    private void UpdateScheduleRowValue(ScheduleRowModel row, bool isBrightness, int newValue)
    {
        if (isBrightness)
        {
            row.Brightness = Math.Clamp(newValue, 0, 100);
            row.BrightnessText.Text = $"{row.Brightness}%";
            row.BrightnessBar.Width = (row.Brightness / 100.0) * 124.0;
            if (_activePopupRow == row && _activePopupIsBrightness)
            {
                PopupValueText.Text = $"{row.Brightness}%";
            }
        }
        else
        {
            row.Kelvin = Math.Clamp(newValue, 2700, 6500);
            row.KelvinText.Text = $"{row.Kelvin}K";
            row.KelvinBar.Width = ((row.Kelvin - 2700.0) / (6500.0 - 2700.0)) * 128.0;
            if (_activePopupRow == row && !_activePopupIsBrightness)
            {
                int strength = NightLightBlobCodec.KelvinToStrengthPercent(row.Kelvin);
                PopupValueText.Text = $"{row.Kelvin}K · {strength}%";
            }
        }

        row.Swatch.Background = BuildKelvinPreviewBrush(row.Kelvin, row.Brightness);
        RenderCurveCanvas();
    }

    private void OnCurveCanvasSizeChanged(object sender, SizeChangedEventArgs e) => RenderCurveCanvas();

    private void RenderCurveCanvas()
    {
        if (CurveCanvas == null || CurveCanvas.ActualWidth < 50 || CurveCanvas.ActualHeight < 30) return;

        CurveCanvas.Children.Clear();
        double w = CurveCanvas.ActualWidth;
        double h = CurveCanvas.ActualHeight;
        double padL = 14, padR = 14, padT = 14, padB = 22;
        double plotW = w - padL - padR;
        double plotH = h - padT - padB;

        // Soft theme-adaptive gridlines + X-axis hour labels
        var gridBrush = ThemeManager.GetBrush("DividerBrush");
        var labelBrush = ThemeManager.GetBrush("TextMutedBrush");

        for (int g = 0; g <= 2; g++)
        {
            double y = padT + plotH * (g / 2.0);
            CurveCanvas.Children.Add(new Line { X1 = padL, X2 = w - padR, Y1 = y, Y2 = y, Stroke = gridBrush, StrokeThickness = 1 });
        }

        foreach (int hr in new[] { 0, 6, 12, 18, 24 })
        {
            double x = padL + plotW * (hr / 24.0);
            CurveCanvas.Children.Add(new Line { X1 = x, X2 = x, Y1 = padT, Y2 = padT + plotH, Stroke = gridBrush, StrokeThickness = 1 });
            var lbl = new TextBlock { Text = $"{hr:D2}:00", FontSize = 10, Foreground = labelBrush };
            Canvas.SetLeft(lbl, Math.Clamp(x - 14, 4, w - 34));
            Canvas.SetTop(lbl, h - 17);
            CurveCanvas.Children.Add(lbl);
        }

        // Build preview schedule directly from current table inputs (already seasonal-adjusted when active)
        var previewSettings = new AppSettings
        {
            AutoDisplayScheduleEnabled = true,
            AutoSeasonalSolarEnabled = false,
            ActiveDisplayPreset = "Auto",
            DisplaySchedule = ParseScheduleInputs()
        };
        if (previewSettings.DisplaySchedule.Count == 0)
        {
            previewSettings.DisplaySchedule = SolarTimeCalculator.ApplySeasonalSolarTimes(
                AppSettings.CreateDefaultSchedule(), DateTime.Today);
        }

        if (CurveSeasonSubText != null)
        {
            var (_, todaySunset) = SolarTimeCalculator.ComputeShanghaiSolarTimes(DateTime.Today);
            bool matchesSeasonal = SolarTimeCalculator.MatchesSeasonalTimes(previewSettings.DisplaySchedule, DateTime.Today);
            CurveSeasonSubText.Text = matchesSeasonal
                ? $"· 四季自适应 · 今日日落 {todaySunset:hh\\:mm}"
                : $"· 自定义时刻 · 今日日落 {todaySunset:hh\\:mm}";
        }

        var ordered = previewSettings.DisplaySchedule.OrderBy(p => p.TotalMinutes).ToList();
        var brightPts = new PointCollection();
        var kelvinPts = new PointCollection();
        var brightAreaPts = new PointCollection();
        var kelvinAreaPts = new PointCollection();
        double baseY = padT + plotH;

        brightAreaPts.Add(new Point(padL, baseY));
        kelvinAreaPts.Add(new Point(padL, baseY));

        // High-density 4-minute cosine S-curve sampling -> silk-smooth curves with zero angular kinks or rounding steps
        for (int m = 0; m <= 1440; m += 4)
        {
            double sampleMin = m == 1440 ? 1439.99 : m;
            var (bVal, kVal) = DisplayScheduleCalculator.SampleSmoothCurve(sampleMin, ordered);
            double x = padL + plotW * (m / 1440.0);
            double yB = padT + plotH * (1.0 - bVal / 100.0);
            double yK = padT + plotH * (1.0 - (kVal - 2700.0) / (6500.0 - 2700.0));
            var pb = new Point(x, yB);
            var pk = new Point(x, yK);
            brightPts.Add(pb);
            kelvinPts.Add(pk);
            brightAreaPts.Add(pb);
            kelvinAreaPts.Add(pk);
        }

        brightAreaPts.Add(new Point(padL + plotW, baseY));
        kelvinAreaPts.Add(new Point(padL + plotW, baseY));

        var accentBrush = ThemeManager.GetBrush("AccentBrush");
        var warmBrush = ThemeManager.GetBrush("WarmAccentBrush");
        Color accentColor = accentBrush is SolidColorBrush ab ? ab.Color : Color.FromRgb(255, 123, 84);
        Color warmColor = warmBrush is SolidColorBrush wb ? wb.Color : Color.FromRgb(255, 178, 77);

        var warmAreaFill = new LinearGradientBrush(
            Color.FromArgb(ThemeManager.IsCurrentlyDark ? (byte)42 : (byte)34, warmColor.R, warmColor.G, warmColor.B),
            Color.FromArgb(0, warmColor.R, warmColor.G, warmColor.B),
            90);
        warmAreaFill.Freeze();

        var brightAreaFill = new LinearGradientBrush(
            Color.FromArgb(ThemeManager.IsCurrentlyDark ? (byte)52 : (byte)42, accentColor.R, accentColor.G, accentColor.B),
            Color.FromArgb(0, accentColor.R, accentColor.G, accentColor.B),
            90);
        brightAreaFill.Freeze();

        CurveCanvas.Children.Add(new Polygon { Points = kelvinAreaPts, Fill = warmAreaFill, StrokeThickness = 0 });
        CurveCanvas.Children.Add(new Polygon { Points = brightAreaPts, Fill = brightAreaFill, StrokeThickness = 0 });

        CurveCanvas.Children.Add(new Polyline
        {
            Points = kelvinPts,
            Stroke = warmBrush,
            StrokeThickness = 2.2,
            Opacity = 0.9,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        });

        CurveCanvas.Children.Add(new Polyline
        {
            Points = brightPts,
            Stroke = accentBrush,
            StrokeThickness = 2.6,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        });

        // Current time marker line + glowing indicator dots on both curves
        var now = DateTime.Now;
        double nowMin = now.Hour * 60.0 + now.Minute + now.Second / 60.0;
        double nowX = padL + plotW * (nowMin / 1440.0);
        CurveCanvas.Children.Add(new Line
        {
            X1 = nowX, X2 = nowX,
            Y1 = padT - 4, Y2 = padT + plotH,
            Stroke = ThemeManager.GetBrush("TextSecondaryBrush"),
            StrokeThickness = 1.2,
            StrokeDashArray = new DoubleCollection { 3, 2 }
        });

        var (nowB, nowK) = DisplayScheduleCalculator.SampleSmoothCurve(nowMin, ordered);
        double nowYB = padT + plotH * (1.0 - nowB / 100.0);
        double nowYK = padT + plotH * (1.0 - (nowK - 2700.0) / (6500.0 - 2700.0));

        var dotK = new Ellipse
        {
            Width = 8.0, Height = 8.0,
            Fill = warmBrush,
            Stroke = ThemeManager.GetBrush("ToggleThumbBrush"),
            StrokeThickness = 1.6
        };
        Canvas.SetLeft(dotK, nowX - 4);
        Canvas.SetTop(dotK, nowYK - 4);
        CurveCanvas.Children.Add(dotK);

        var dotB = new Ellipse
        {
            Width = 9.0, Height = 9.0,
            Fill = accentBrush,
            Stroke = ThemeManager.GetBrush("ToggleThumbBrush"),
            StrokeThickness = 1.8
        };
        Canvas.SetLeft(dotB, nowX - 4.5);
        Canvas.SetTop(dotB, nowYB - 4.5);
        CurveCanvas.Children.Add(dotB);
    }

    private List<SchedulePoint> ParseScheduleInputs()
    {
        var list = new List<SchedulePoint>();
        foreach (var row in _scheduleRows)
        {
            if (TimeSpan.TryParse(row.TimeBox.Text.Trim(), out var ts))
            {
                list.Add(new SchedulePoint
                {
                    Hour = Math.Clamp(ts.Hours, 0, 23),
                    Minute = Math.Clamp(ts.Minutes, 0, 59),
                    Brightness = Math.Clamp(row.Brightness, 0, 100),
                    Kelvin = Math.Clamp(row.Kelvin, 2700, 6500)
                });
            }
        }
        return list.OrderBy(p => p.TotalMinutes).ToList();
    }

    private void OnNavChecked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag } && int.TryParse(tag, out int idx))
        {
            SwitchPage(idx);
        }
    }

    private void OnTitleBarDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            DragMove();
        }
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnCloseToTrayClick(object sender, RoutedEventArgs e) => Close();

    private void OnInstantToggleClick(object sender, RoutedEventArgs e)
    {
        var s = _coordinator.Settings;
        string feedback;

        if (ReferenceEquals(sender, AutoScheduleCheck))
        {
            bool on = AutoScheduleCheck.IsChecked == true;
            s.AutoDisplayScheduleEnabled = on;
            s.ActiveDisplayPreset = on ? "Auto" : "Custom";
            _coordinator.SaveSettings(s);
            feedback = on ? "✓ 已开启 24 小时自动曲线并立即生效" : "✓ 已关闭自动曲线（保持当前手动亮度/色温）";
            DisplaySaveFeedback.Foreground = ThemeManager.GetBrush("AccentBrush");
            DisplaySaveFeedback.Text = feedback;
        }
        else if (ReferenceEquals(sender, GammaEnabledCheck))
        {
            bool on = GammaEnabledCheck.IsChecked == true;
            s.EnableColorTempGamma = on;
            _coordinator.SaveSettings(s);
            feedback = on ? "✓ 已开启 Win11 夜间模式自动色温联动" : "✓ 已关闭色温联动（仅调节显示器硬件亮度）";
            DisplaySaveFeedback.Foreground = ThemeManager.GetBrush("AccentBrush");
            DisplaySaveFeedback.Text = feedback;
        }
        else if (ReferenceEquals(sender, BreakDimCheck))
        {
            bool on = BreakDimCheck.IsChecked == true;
            s.DimMonitorDuringBreak = on;
            _coordinator.SaveSettings(s);
            feedback = on ? "✓ 已开启远眺休息时临时柔暗屏幕" : "✓ 已关闭远眺柔暗";
            DisplaySaveFeedback.Foreground = ThemeManager.GetBrush("AccentBrush");
            DisplaySaveFeedback.Text = feedback;
        }
        else if (ReferenceEquals(sender, LongBreakCheck))
        {
            bool on = LongBreakCheck.IsChecked == true;
            s.EnableLongBreak = on;
            _coordinator.SaveSettings(s, applyDisplay: false);
            RefreshLongBreakPills();
            ShowRulesAutoSaveFeedback(on
                ? $"✓ 已自动保存：每 {s.LongBreakIntervalMinutes} 分钟长休 {s.LongBreakDurationMinutes} 分钟"
                : "✓ 已自动保存：关闭每小时离屏长休");
        }
        else if (ReferenceEquals(sender, BreakEndChimeCheck))
        {
            bool on = BreakEndChimeCheck.IsChecked == true;
            s.PlayBreakEndChime = on;
            _coordinator.SaveSettings(s, applyDisplay: false);
            if (on) GentleChimePlayer.PlaySoftChimeAsync();
            ShowRulesAutoSaveFeedback(on ? "✓ 已自动保存：开启远眺结束轻音提示" : "✓ 已自动保存：关闭休息结束提示音");
        }
        else if (ReferenceEquals(sender, DndCheck))
        {
            bool on = DndCheck.IsChecked == true;
            s.EnableMeetingAndFullscreenDnd = on;
            _coordinator.SaveSettings(s, applyDisplay: false);
            ShowRulesAutoSaveFeedback(on ? "✓ 已自动保存：开启会议/全屏免打扰" : "✓ 已自动保存：关闭自动免打扰");
        }
        else if (ReferenceEquals(sender, AutoStartCheck))
        {
            bool on = AutoStartCheck.IsChecked == true;
            s.AutoStartWithWindows = on;
            _coordinator.SaveSettings(s, applyDisplay: false);
            ShowGeneralAutoSaveFeedback(on ? "✓ 已自动保存：开启跟随 Windows 开机自启" : "✓ 已自动保存：关闭开机自启");
        }
        else if (ReferenceEquals(sender, AutoUpdateCheck))
        {
            bool on = AutoUpdateCheck.IsChecked == true;
            s.AutoCheckUpdates = on;
            _coordinator.SaveSettings(s, applyDisplay: false);
            ShowGeneralAutoSaveFeedback(on ? "✓ 已开启每日静默检查更新" : "✓ 已关闭自动检查更新（仅手动检查）");
        }

        LoadSidebarMonitor();
        LoadStats();
    }

    private static readonly int[] LongBreakIntervals = { 45, 50, 60, 90 };
    private static readonly int[] LongBreakDurations = { 3, 5, 10 };
    private static readonly int[] LongBreakAwayResets = { 5, 10, 15, 30 };

    private void RefreshLongBreakPills()
    {
        var s = _coordinator.Settings;
        LongBreakIntervalBtn.Content = $"每 {s.LongBreakIntervalMinutes} 分";
        LongBreakDurationBtn.Content = $"休 {s.LongBreakDurationMinutes} 分";
        LongBreakAwayResetBtn.Content = $"离屏 {s.LongBreakAwayResetMinutes} 分";
        double opacity = s.EnableLongBreak ? 1.0 : 0.45;
        LongBreakIntervalBtn.Opacity = opacity;
        LongBreakDurationBtn.Opacity = opacity;
        LongBreakAwayResetBtn.Opacity = opacity;
    }

    private void OnPreviewChimeClick(object sender, RoutedEventArgs e)
    {
        GentleChimePlayer.PlaySoftChimeAsync();
        ShowRulesAutoSaveFeedback("♪ 已播放休息结束柔音试听");
    }

    private void OnCycleLongBreakIntervalClick(object sender, RoutedEventArgs e) => StepLongBreakInterval(+1);
    private void OnCycleLongBreakDurationClick(object sender, RoutedEventArgs e) => StepLongBreakDuration(+1);
    private void OnCycleLongBreakAwayResetClick(object sender, RoutedEventArgs e) => StepLongBreakAwayReset(+1);

    private void OnLongBreakIntervalWheel(object sender, MouseWheelEventArgs e)
    {
        StepLongBreakInterval(e.Delta > 0 ? +1 : -1);
        e.Handled = true;
    }

    private void OnLongBreakDurationWheel(object sender, MouseWheelEventArgs e)
    {
        StepLongBreakDuration(e.Delta > 0 ? +1 : -1);
        e.Handled = true;
    }

    private void OnLongBreakAwayResetWheel(object sender, MouseWheelEventArgs e)
    {
        StepLongBreakAwayReset(e.Delta > 0 ? +1 : -1);
        e.Handled = true;
    }

    private void StepLongBreakInterval(int delta)
    {
        var s = _coordinator.Settings;
        int idx = Array.IndexOf(LongBreakIntervals, s.LongBreakIntervalMinutes);
        if (idx < 0) idx = 2; // default 60
        idx = (idx + delta + LongBreakIntervals.Length) % LongBreakIntervals.Length;
        s.LongBreakIntervalMinutes = LongBreakIntervals[idx];
        s.EnableLongBreak = true;
        LongBreakCheck.IsChecked = true;
        _coordinator.SaveSettings(s, applyDisplay: false);
        RefreshLongBreakPills();
        ShowRulesAutoSaveFeedback($"✓ 已自动保存：每 {s.LongBreakIntervalMinutes} 分钟长休");
    }

    private void StepLongBreakDuration(int delta)
    {
        var s = _coordinator.Settings;
        int idx = Array.IndexOf(LongBreakDurations, s.LongBreakDurationMinutes);
        if (idx < 0) idx = 1; // default 5
        idx = (idx + delta + LongBreakDurations.Length) % LongBreakDurations.Length;
        s.LongBreakDurationMinutes = LongBreakDurations[idx];
        s.EnableLongBreak = true;
        LongBreakCheck.IsChecked = true;
        _coordinator.SaveSettings(s, applyDisplay: false);
        RefreshLongBreakPills();
        ShowRulesAutoSaveFeedback($"✓ 已自动保存：长休 {s.LongBreakDurationMinutes} 分钟");
    }

    private void StepLongBreakAwayReset(int delta)
    {
        var s = _coordinator.Settings;
        int idx = Array.IndexOf(LongBreakAwayResets, s.LongBreakAwayResetMinutes);
        if (idx < 0) idx = 1; // default 10
        idx = (idx + delta + LongBreakAwayResets.Length) % LongBreakAwayResets.Length;
        s.LongBreakAwayResetMinutes = LongBreakAwayResets[idx];
        s.EnableLongBreak = true;
        LongBreakCheck.IsChecked = true;
        _coordinator.SaveSettings(s, applyDisplay: false);
        RefreshLongBreakPills();
        ShowRulesAutoSaveFeedback($"✓ 已自动保存：锁屏/休眠满 {s.LongBreakAwayResetMinutes} 分钟清零长休");
    }

    private void ScheduleRulesAutoSave()
    {
        _hasPendingRulesSave = true;
        _rulesAutoSaveTimer.Stop();
        _rulesAutoSaveTimer.Start();
    }

    private void FlushPendingRulesAutoSave()
    {
        if (_hasPendingRulesSave)
        {
            _rulesAutoSaveTimer.Stop();
            CommitRulesAutoSave("✓ 规则已自动保存并生效");
        }
    }

    private void CommitRulesAutoSave(string feedback)
    {
        _hasPendingRulesSave = false;
        var s = _coordinator.Settings;
        s.WorkIntervalMinutes = (int)Math.Round(WorkIntervalSlider.Value);
        s.BreakDurationSeconds = (int)Math.Round(BreakDurationSlider.Value);
        s.SnoozeMinutes = (int)Math.Round(SnoozeMinutesSlider.Value);
        s.AutoIdleResetSeconds = (int)Math.Round(AutoIdleResetSlider.Value);
        s.EnableLongBreak = LongBreakCheck.IsChecked == true;
        s.EnableMeetingAndFullscreenDnd = DndCheck.IsChecked == true;
        s.AutoStartWithWindows = AutoStartCheck.IsChecked == true;

        _coordinator.SaveSettings(s, applyDisplay: false);
        ShowRulesAutoSaveFeedback(feedback);
    }

    private void ShowRulesAutoSaveFeedback(string text)
    {
        SaveFeedbackText.Foreground = ThemeManager.GetBrush("AccentBrush");
        SaveFeedbackText.Text = text;
        _rulesFeedbackResetTimer.Stop();
        _rulesFeedbackResetTimer.Start();
    }

    private void ShowGeneralAutoSaveFeedback(string text)
    {
        if (GeneralFeedbackText == null) return;
        GeneralFeedbackText.Foreground = ThemeManager.GetBrush("AccentBrush");
        GeneralFeedbackText.Text = text;
        _rulesFeedbackResetTimer.Stop();
        _rulesFeedbackResetTimer.Start();
    }

    private void ShowAppsAutoSaveFeedback(string text)
    {
        AppsFeedbackText.Foreground = ThemeManager.GetBrush("AccentBrush");
        AppsFeedbackText.Text = text;
        _rulesFeedbackResetTimer.Stop();
        _rulesFeedbackResetTimer.Start();
    }

    private static string FormatAppDisplayLabel(string procName)
    {
        if (KnownAppAliases.TryGetValue(procName, out string? alias) &&
            !string.Equals(alias, procName, StringComparison.OrdinalIgnoreCase))
        {
            return $"{alias} ({procName})";
        }
        return procName;
    }

    private void RefreshAppRuleCountBadges()
    {
        if (ManageMeetingAppsBtn != null)
        {
            ManageMeetingAppsBtn.Content = $"名单 ({_coordinator.Settings.MeetingProcessNames.Count}) ›";
        }
        if (ManageMusicAppsBtn != null)
        {
            ManageMusicAppsBtn.Content = $"名单 ({_coordinator.Settings.IgnoredMusicProcessNames.Count}) ›";
        }
    }

    private void RebuildAppRuleChips()
    {
        RefreshAppRuleCountBadges();
        if (ModalChipsPanel == null || AppRulesModalOverlay == null || AppRulesModalOverlay.Visibility != Visibility.Visible) return;
        var items = _appPickerTargetIsMeeting
            ? _coordinator.Settings.MeetingProcessNames
            : _coordinator.Settings.IgnoredMusicProcessNames;
        PopulateChipPanel(ModalChipsPanel, items, isMeeting: _appPickerTargetIsMeeting);
    }

    private void OnOpenAppRulesModalClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string targetTag }) return;
        _appPickerTargetIsMeeting = string.Equals(targetTag, "Meeting", StringComparison.OrdinalIgnoreCase);
        AppRulesModalTitle.Text = _appPickerTargetIsMeeting ? "会议与免打扰应用" : "忽略背景音频（纯音乐软件）";
        AppRulesModalSub.Text = _appPickerTargetIsMeeting
            ? "前台或语音会议期间自动静默延后远眺提醒"
            : "后台听歌时不阻止离座休息判定（非前台浏览器背景音频也会自动忽略）";
        PickModalAppBtn.Tag = _appPickerTargetIsMeeting ? "Meeting" : "Music";
        AppRulesModalOverlay.Visibility = Visibility.Visible;
        RebuildAppRuleChips();
    }

    private void OnCloseAppRulesModalClick(object sender, RoutedEventArgs e) => CloseAppRulesModal();
    private void OnCloseAppRulesModalScrimClick(object sender, MouseButtonEventArgs e) => CloseAppRulesModal();

    private void CloseAppRulesModal()
    {
        if (RunningAppsPopup != null) RunningAppsPopup.IsOpen = false;
        if (AppRulesModalOverlay != null) AppRulesModalOverlay.Visibility = Visibility.Collapsed;
    }

    private void OnResetCurrentModalAppsClick(object sender, RoutedEventArgs e)
    {
        var s = _coordinator.Settings;
        if (_appPickerTargetIsMeeting)
        {
            s.MeetingProcessNames = AppSettings.CreateDefaultMeetingProcesses();
            _coordinator.SaveSettings(s, applyDisplay: false);
            RebuildAppRuleChips();
            ShowAppsAutoSaveFeedback("✓ 已恢复默认会议/免打扰应用");
        }
        else
        {
            s.IgnoredMusicProcessNames = AppSettings.CreateDefaultMusicProcesses();
            _coordinator.SaveSettings(s, applyDisplay: false);
            RebuildAppRuleChips();
            ShowAppsAutoSaveFeedback("✓ 已恢复默认纯音乐忽略列表");
        }
    }

    // --- Version & In-App Self-Updater UI ---
    private bool _isUpdateBusy;

    public void TriggerManualUpdateCheck()
    {
        if (_isUpdateBusy) return;
        _ = RunUpdateCheckAsync();
    }

    private void OnUpdateStateChanged(UpdateCheckResult result)
    {
        Dispatcher.BeginInvoke(() => ApplyUpdateStateToUi(result));
    }

    private void ApplyUpdateStateToUi(UpdateCheckResult result)
    {
        if (UpdateStatusText == null || UpdateActionBtn == null) return;

        bool hasUpdate = result.Status == UpdateCheckStatus.UpdateAvailable && result.Release != null;
        if (NavGeneralUpdateDot != null)
        {
            NavGeneralUpdateDot.Visibility = hasUpdate ? Visibility.Visible : Visibility.Collapsed;
        }

        UpdateStatusText.Text = result.Status == UpdateCheckStatus.Idle
            ? "基于 GitHub Releases · 便携单文件原地热更新"
            : result.Message;
        UpdateStatusText.Foreground = hasUpdate || result.Status == UpdateCheckStatus.UpToDate
            ? ThemeManager.GetBrush("AccentBrush")
            : ThemeManager.GetBrush("TextMutedBrush");

        if (hasUpdate && result.Release != null)
        {
            UpdateActionBtn.Style = (Style)FindResource("PrimaryPillButton");
            UpdateActionBtn.Content = $"更新至 {result.Release.TagName}";
            UpdateActionBtn.IsEnabled = !_isUpdateBusy;
            UpdateSummaryText.Text = result.Release.Summary;
            UpdateDetailPanel.Visibility = Visibility.Visible;
            UpdateProgressTrack.Visibility = Visibility.Collapsed;
        }
        else if (result.Status == UpdateCheckStatus.Downloading || result.Status == UpdateCheckStatus.ReadyToRestart)
        {
            UpdateActionBtn.Style = (Style)FindResource("SubtlePillButton");
            UpdateActionBtn.Content = result.Status == UpdateCheckStatus.ReadyToRestart ? "正在重启…" : "下载中…";
            UpdateActionBtn.IsEnabled = false;
            UpdateDetailPanel.Visibility = Visibility.Visible;
            UpdateProgressTrack.Visibility = Visibility.Visible;
        }
        else
        {
            UpdateActionBtn.Style = (Style)FindResource("SubtlePillButton");
            UpdateActionBtn.Content = result.Status == UpdateCheckStatus.Checking ? "检查中…" : "检查更新";
            UpdateActionBtn.IsEnabled = result.Status != UpdateCheckStatus.Checking && !_isUpdateBusy;
            UpdateDetailPanel.Visibility = Visibility.Collapsed;
            UpdateProgressTrack.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnUpdateActionClick(object sender, RoutedEventArgs e)
    {
        if (_isUpdateBusy) return;
        var current = _coordinator.Updater.LatestResult;
        if (current.Status == UpdateCheckStatus.UpdateAvailable && current.Release != null)
        {
            await DownloadAndInstallUpdateAsync(current.Release);
        }
        else
        {
            await RunUpdateCheckAsync();
        }
    }

    private async Task RunUpdateCheckAsync()
    {
        _isUpdateBusy = true;
        try
        {
            await _coordinator.Updater.CheckForUpdatesAsync();
            _coordinator.MarkUpdateCheckedNow();
        }
        finally
        {
            _isUpdateBusy = false;
            ApplyUpdateStateToUi(_coordinator.Updater.LatestResult);
        }
    }

    private async Task DownloadAndInstallUpdateAsync(UpdateReleaseInfo release)
    {
        _isUpdateBusy = true;
        UpdateDetailPanel.Visibility = Visibility.Visible;
        UpdateProgressTrack.Visibility = Visibility.Visible;
        UpdateProgressFill.Width = 0;

        var progress = new Progress<double>(ratio =>
        {
            double trackW = UpdateProgressTrack.ActualWidth > 0 ? UpdateProgressTrack.ActualWidth : 580;
            UpdateProgressFill.Width = Math.Clamp(ratio, 0.0, 1.0) * trackW;
            UpdateStatusText.Text = $"正在下载 {release.TagName}… {(int)Math.Round(ratio * 100)}%";
        });

        try
        {
            var (ok, stagedPath, errMsg) = await _coordinator.Updater.DownloadUpdateAsync(release, progress);
            if (!ok || string.IsNullOrWhiteSpace(stagedPath))
            {
                UpdateStatusText.Foreground = ThemeManager.GetBrush("WarmAccentBrush");
                UpdateStatusText.Text = errMsg;
                UpdateProgressTrack.Visibility = Visibility.Collapsed;
                UpdateActionBtn.Style = (Style)FindResource("SubtlePillButton");
                UpdateActionBtn.Content = "重试更新";
                UpdateActionBtn.IsEnabled = true;
                return;
            }

            // Flush all active telemetry & settings cleanly before atomic exe swap and restart
            _coordinator.FlushBeforeExit();
            if (AppUpdateService.LaunchAtomicSwapAndRestart(stagedPath))
            {
                _allowRealClose = true;
                Application.Current.Shutdown();
            }
            else
            {
                UpdateStatusText.Foreground = ThemeManager.GetBrush("WarmAccentBrush");
                UpdateStatusText.Text = "无法启动更新替换脚本，请前往 Releases 手动覆盖 FarSight.exe";
                UpdateActionBtn.IsEnabled = true;
            }
        }
        finally
        {
            _isUpdateBusy = false;
        }
    }

    private void OnOpenReleasesClick(object sender, RoutedEventArgs e)
    {
        string url = _coordinator.Updater.LatestResult.Release?.HtmlUrl ?? AppUpdateService.ReleasesUrl;
        OpenUrlSafe(url);
    }

    private void OnOpenRepoClick(object sender, RoutedEventArgs e) => OpenUrlSafe(AppUpdateService.RepoUrl);

    private static void OpenUrlSafe(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch { }
    }

    private void PopulateChipPanel(WrapPanel panel, List<string> items, bool isMeeting)
    {
        panel.Children.Clear();
        if (items.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "暂未添加应用，点击右上角「+ 添加应用」即可挑选。",
                FontSize = 11.5,
                Foreground = ThemeManager.GetBrush("TextMutedBrush"),
                Margin = new Thickness(4, 4, 0, 0)
            });
            return;
        }

        var chipBg = ThemeManager.GetBrush("ButtonBgBrush");
        var chipHoverBg = ThemeManager.GetBrush("ButtonHoverBgBrush");
        var chipBorder = ThemeManager.GetBrush("ButtonBorderBrush");
        var textPrimary = ThemeManager.GetBrush("TextPrimaryBrush");
        var textMuted = ThemeManager.GetBrush("TextMutedBrush");
        var accentBrush = ThemeManager.GetBrush("AccentBrush");

        foreach (string rawName in items)
        {
            string proc = rawName;
            var chip = new Border
            {
                Background = chipBg,
                BorderBrush = chipBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 4, 7, 4),
                Margin = new Thickness(0, 0, 6, 6)
            };

            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(new TextBlock
            {
                Text = FormatAppDisplayLabel(proc),
                FontSize = 11.5,
                Foreground = textPrimary,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            });

            var removeBtn = new TextBlock
            {
                Text = "×",
                FontSize = 13,
                Foreground = textMuted,
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
                ToolTip = $"移除 {proc}",
                Padding = new Thickness(2, 0, 2, 1)
            };
            removeBtn.MouseEnter += (_, _) => removeBtn.Foreground = accentBrush;
            removeBtn.MouseLeave += (_, _) => removeBtn.Foreground = textMuted;
            removeBtn.MouseLeftButtonUp += (_, _) => RemoveAppRule(proc, isMeeting);

            chip.MouseEnter += (_, _) => chip.Background = chipHoverBg;
            chip.MouseLeave += (_, _) => chip.Background = chipBg;

            row.Children.Add(removeBtn);
            chip.Child = row;
            panel.Children.Add(chip);
        }
    }

    private void AddAppRule(string rawInput, bool isMeeting)
    {
        var entries = (rawInput ?? string.Empty)
            .Split(new[] { ',', '，', ';', '；' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? x[..^4] : x)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .ToList();

        if (entries.Count == 0) return;

        var s = _coordinator.Settings;
        var list = isMeeting ? s.MeetingProcessNames : s.IgnoredMusicProcessNames;
        int added = 0;
        foreach (string item in entries)
        {
            if (!list.Any(existing => string.Equals(existing, item, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(item);
                added++;
            }
        }

        if (added > 0)
        {
            _coordinator.SaveSettings(s, applyDisplay: false);
            RebuildAppRuleChips();
            ShowAppsAutoSaveFeedback($"✓ 已添加 {FormatAppDisplayLabel(entries[0])}");
        }
        else
        {
            ShowAppsAutoSaveFeedback("该应用已在列表中");
        }
    }

    private void RemoveAppRule(string proc, bool isMeeting)
    {
        var s = _coordinator.Settings;
        var list = isMeeting ? s.MeetingProcessNames : s.IgnoredMusicProcessNames;
        int removed = list.RemoveAll(x => string.Equals(x, proc, StringComparison.OrdinalIgnoreCase));
        if (removed > 0)
        {
            _coordinator.SaveSettings(s, applyDisplay: false);
            RebuildAppRuleChips();
            ShowAppsAutoSaveFeedback($"✓ 已移除 {FormatAppDisplayLabel(proc)}");
        }
    }

    public void OpenAppRulesModalForDiag(bool isMeeting)
    {
        _appPickerTargetIsMeeting = isMeeting;
        AppRulesModalTitle.Text = isMeeting ? "会议与免打扰应用" : "忽略背景音频（纯音乐软件）";
        AppRulesModalSub.Text = isMeeting
            ? "前台或语音会议期间自动静默延后远眺提醒"
            : "后台听歌时不阻止离座休息判定（非前台浏览器背景音频也会自动忽略）";
        PickModalAppBtn.Tag = isMeeting ? "Meeting" : "Music";
        AppRulesModalOverlay.Visibility = Visibility.Visible;
        RebuildAppRuleChips();
    }

    private bool _appPickerTargetIsMeeting = true;
    private IReadOnlyList<string> _cachedRunningApps = Array.Empty<string>();

    private void OnOpenRunningAppsPickerClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string targetTag) return;
        _appPickerTargetIsMeeting = string.Equals(targetTag, "Meeting", StringComparison.OrdinalIgnoreCase);

        RunningAppsPopupTitle.Text = _appPickerTargetIsMeeting
            ? "添加到「会议与免打扰应用」"
            : "添加到「忽略背景音频（纯音乐）」";

        _cachedRunningApps = _coordinator.GetRunningDesktopProcesses();
        AppPickerSearchBox.Text = string.Empty;
        AppPickerSearchPlaceholder.Visibility = Visibility.Visible;
        RenderAppPickerList(string.Empty);

        RunningAppsPopup.PlacementTarget = btn;
        RunningAppsPopup.IsOpen = true;
        Dispatcher.BeginInvoke(() => AppPickerSearchBox.Focus());
    }

    private void OnAppPickerSearchChanged(object sender, TextChangedEventArgs e)
    {
        string q = AppPickerSearchBox.Text ?? string.Empty;
        AppPickerSearchPlaceholder.Visibility = string.IsNullOrEmpty(q) ? Visibility.Visible : Visibility.Collapsed;
        RenderAppPickerList(q.Trim());
    }

    private void OnAppPickerSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            string raw = (AppPickerSearchBox.Text ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(raw))
            {
                AddAppRule(raw, _appPickerTargetIsMeeting);
                RunningAppsPopup.IsOpen = false;
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            RunningAppsPopup.IsOpen = false;
            e.Handled = true;
        }
    }

    private void OnBrowseExeAppClick(object sender, RoutedEventArgs e)
    {
        RunningAppsPopup.IsOpen = false;
        var dlg = new OpenFileDialog
        {
            Title = "选择应用程序 (.exe)",
            Filter = "应用程序 (*.exe)|*.exe",
            CheckFileExists = true,
            Multiselect = true
        };
        if (dlg.ShowDialog(this) == true)
        {
            var names = dlg.FileNames
                .Select(f => System.IO.Path.GetFileNameWithoutExtension(f))
                .Where(n => !string.IsNullOrWhiteSpace(n));
            AddAppRule(string.Join(",", names), _appPickerTargetIsMeeting);
        }
    }

    private void RenderAppPickerList(string filter)
    {
        RunningAppsListPanel.Children.Clear();
        var existingList = _appPickerTargetIsMeeting
            ? _coordinator.Settings.MeetingProcessNames
            : _coordinator.Settings.IgnoredMusicProcessNames;

        var filtered = string.IsNullOrEmpty(filter)
            ? _cachedRunningApps
            : _cachedRunningApps
                .Where(p => p.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                            FormatAppDisplayLabel(p).Contains(filter, StringComparison.OrdinalIgnoreCase))
                .ToList();

        var hoverBg = ThemeManager.GetBrush("ButtonHoverBgBrush");
        var primaryFg = ThemeManager.GetBrush("TextPrimaryBrush");
        var mutedFg = ThemeManager.GetBrush("TextMutedBrush");
        var accentFg = ThemeManager.GetBrush("AccentBrush");

        if (filtered.Count == 0)
        {
            string msg = string.IsNullOrEmpty(filter)
                ? "未检测到其他可见桌面应用，可点下方选择 .exe"
                : $"未匹配到运行中应用，按回车直接添加 \"{filter}\"";
            RunningAppsListPanel.Children.Add(new TextBlock
            {
                Text = msg,
                FontSize = 11.5,
                Foreground = mutedFg,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(4, 6, 4, 6)
            });
            return;
        }

        foreach (string procName in filtered)
        {
            string captured = procName;
            bool alreadyAdded = existingList.Any(x => string.Equals(x, captured, StringComparison.OrdinalIgnoreCase));

            var rowBorder = new Border
            {
                Background = Brushes.Transparent,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 6, 8, 6),
                Cursor = alreadyAdded ? Cursors.Arrow : Cursors.Hand
            };
            var rowGrid = new Grid();
            rowGrid.Children.Add(new TextBlock
            {
                Text = FormatAppDisplayLabel(captured),
                FontSize = 12,
                Foreground = alreadyAdded ? mutedFg : primaryFg,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            if (alreadyAdded)
            {
                rowGrid.Children.Add(new TextBlock
                {
                    Text = "已添加",
                    FontSize = 10.5,
                    Foreground = accentFg,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            else
            {
                rowBorder.MouseEnter += (_, _) => rowBorder.Background = hoverBg;
                rowBorder.MouseLeave += (_, _) => rowBorder.Background = Brushes.Transparent;
                rowBorder.MouseLeftButtonUp += (_, _) =>
                {
                    AddAppRule(captured, _appPickerTargetIsMeeting);
                    RunningAppsPopup.IsOpen = false;
                };
            }
            rowBorder.Child = rowGrid;
            RunningAppsListPanel.Children.Add(rowBorder);
        }
    }

    private void OnSaveSettingsClick(object sender, RoutedEventArgs e)
    {
        var s = _coordinator.Settings;

        s.AutoDisplayScheduleEnabled = AutoScheduleCheck.IsChecked == true;
        s.EnableColorTempGamma = GammaEnabledCheck.IsChecked == true;
        s.ActiveDisplayPreset = s.AutoDisplayScheduleEnabled ? "Auto" : "Custom";
        s.DimMonitorDuringBreak = BreakDimCheck.IsChecked == true;

        var parsed = ParseScheduleInputs();
        if (parsed.Count > 0)
        {
            s.DisplaySchedule = parsed;
            s.AutoSeasonalSolarEnabled = SolarTimeCalculator.MatchesSeasonalTimes(parsed, DateTime.Today);
        }

        _coordinator.SaveSettings(s, applyDisplay: true);
        DisplaySaveFeedback.Foreground = ThemeManager.GetBrush("AccentBrush");
        DisplaySaveFeedback.Text = s.AutoSeasonalSolarEnabled
            ? "✓ 护眼曲线已保存（四季自适应）"
            : "✓ 自定义时刻护眼曲线已保存并生效";
        LoadSidebarMonitor();
        LoadStats();
        RenderCurveCanvas();
    }

    private void OnRuleSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressRuleSliders || WorkIntervalValText == null) return;
        RefreshRuleSliderLabels();
        ScheduleRulesAutoSave();
    }

    private void OnRuleSliderWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not Border { Tag: string tag }) return;
        Slider? slider = tag switch
        {
            "Work" => WorkIntervalSlider,
            "Break" => BreakDurationSlider,
            "Snooze" => SnoozeMinutesSlider,
            "Idle" => AutoIdleResetSlider,
            _ => null
        };
        if (slider == null) return;

        double delta = e.Delta > 0 ? slider.SmallChange : -slider.SmallChange;
        slider.Value = Math.Clamp(slider.Value + delta, slider.Minimum, slider.Maximum);
        e.Handled = true;
    }

    private void RefreshRuleSliderLabels()
    {
        WorkIntervalValText.Text = $"{(int)Math.Round(WorkIntervalSlider.Value)} 分钟";
        BreakDurationValText.Text = $"{(int)Math.Round(BreakDurationSlider.Value)} 秒";
        SnoozeMinutesValText.Text = $"{(int)Math.Round(SnoozeMinutesSlider.Value)} 分钟";
        int idleSec = (int)Math.Round(AutoIdleResetSlider.Value);
        AutoIdleResetValText.Text = idleSec >= 60
            ? (idleSec % 60 == 0 ? $"{idleSec / 60} 分钟" : $"{idleSec / 60} 分 {idleSec % 60} 秒")
            : $"{idleSec} 秒";
    }

    private void OnResetScheduleClick(object sender, RoutedEventArgs e)
    {
        RebuildScheduleRows(SolarTimeCalculator.ApplySeasonalSolarTimes(
            AppSettings.CreateDefaultSchedule(), DateTime.Today));
        AutoScheduleCheck.IsChecked = true;
        DisplaySaveFeedback.Foreground = ThemeManager.GetBrush("TextMutedBrush");
        DisplaySaveFeedback.Text = "已恢复四季推荐曲线（点击保存生效）";
        RenderCurveCanvas();
    }

    private void OnStatsScopeClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string scope })
        {
            _isDayView = string.Equals(scope, "Day", StringComparison.OrdinalIgnoreCase);
            LoadStats();
        }
    }

    private void OnPrevDayClick(object sender, RoutedEventArgs e)
    {
        DateTime minDate = DateTime.Now.Date.AddDays(-29);
        if (_selectedDate > minDate)
        {
            _selectedDate = _selectedDate.AddDays(-1);
            LoadStats();
        }
    }

    private void OnNextDayClick(object sender, RoutedEventArgs e)
    {
        DateTime today = DateTime.Now.Date;
        if (_selectedDate < today)
        {
            _selectedDate = _selectedDate.AddDays(1);
            LoadStats();
        }
    }

    private void OnBackToTodayClick(object sender, RoutedEventArgs e)
    {
        _selectedDate = DateTime.Now.Date;
        _isDayView = true;
        LoadSidebarMonitor();
        LoadStats();
    }

    private void OnOpenNightLightClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "ms-settings:nightlight",
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void OnOpenDataFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _coordinator.DataDirectory,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private static Brush BuildKelvinPreviewBrush(int kelvin, int brightness)
    {
        var (r, g, b) = DisplayScheduleCalculator.KelvinToRgbMultipliers(kelvin);
        double lum = 0.45 + 0.55 * Math.Clamp(brightness, 0, 100) / 100.0;
        byte cr = (byte)Math.Clamp((int)Math.Round(255 * r * lum), 30, 255);
        byte cg = (byte)Math.Clamp((int)Math.Round(255 * g * lum), 30, 255);
        byte cb = (byte)Math.Clamp((int)Math.Round(255 * b * lum), 30, 255);
        var brush = new LinearGradientBrush(
            Color.FromRgb(cr, cg, cb),
            Color.FromArgb(140, cr, cg, cb),
            0);
        brush.Freeze();
        return brush;
    }

    private static readonly Brush CodingBrush = CreateFrozenBrush(255, 123, 84);
    private static readonly Brush BrowserBrush = CreateFrozenBrush(255, 178, 77);
    private static readonly Brush MeetingBrush = CreateFrozenBrush(116, 168, 255);
    private static readonly Brush CommBrush = CreateFrozenBrush(186, 146, 245);
    private static readonly Brush OtherBrush = CreateFrozenBrush(138, 145, 160);

    private static Brush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    private static Brush GetCategoryBrush(string key) => key switch
    {
        nameof(ActivityCategory.Coding) => CodingBrush,
        nameof(ActivityCategory.BrowserAndDocs) => BrowserBrush,
        nameof(ActivityCategory.MeetingAndMedia) => MeetingBrush,
        nameof(ActivityCategory.Communication) => CommBrush,
        _ => OtherBrush
    };

    private static string TranslateCategory(string key) => key switch
    {
        nameof(ActivityCategory.Coding) => "编码",
        nameof(ActivityCategory.BrowserAndDocs) => "阅读/浏览器",
        nameof(ActivityCategory.MeetingAndMedia) => "会议/影音",
        nameof(ActivityCategory.Communication) => "通讯",
        nameof(ActivityCategory.Other) => "其他",
        _ => "未分类"
    };

    private sealed class ScheduleRowModel
    {
        public ScheduleRowModel(
            TextBox timeBox,
            int brightness,
            int kelvin,
            Border brightnessPill,
            TextBlock brightnessText,
            Border brightnessBar,
            Border kelvinPill,
            TextBlock kelvinText,
            Border kelvinBar,
            Border swatch)
        {
            TimeBox = timeBox;
            Brightness = brightness;
            Kelvin = kelvin;
            BrightnessPill = brightnessPill;
            BrightnessText = brightnessText;
            BrightnessBar = brightnessBar;
            KelvinPill = kelvinPill;
            KelvinText = kelvinText;
            KelvinBar = kelvinBar;
            Swatch = swatch;
        }

        public TextBox TimeBox { get; }
        public int Brightness { get; set; }
        public int Kelvin { get; set; }
        public Border BrightnessPill { get; }
        public TextBlock BrightnessText { get; }
        public Border BrightnessBar { get; }
        public Border KelvinPill { get; }
        public TextBlock KelvinText { get; }
        public Border KelvinBar { get; }
        public Border Swatch { get; }
    }
}
