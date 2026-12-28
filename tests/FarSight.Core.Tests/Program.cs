using FarSight.Core.Abstractions;
using FarSight.Core.Engine;
using FarSight.Core.Models;
using FarSight.Core.Telemetry;

namespace FarSight.Core.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static int Main()
    {
        Console.WriteLine("=== FarSight.Core Automated Test Suite ===");
        Run("20-min work triggers reminder with smart typing delay", Test_20MinWork_TriggersReminder_AndSmartTypingDelay);
        Run("Guided 20s break resets work timer and records streak", Test_GuidedBreak_20s_ResetsWorkAndStreak);
        Run("Natural 2-min idle keeps counting below threshold, resets micro-break at 120s and preserves long-break", Test_NaturalIdle45s_ResetsTimer_AndStaysIdle);
        Run("Audio playback during idle prevents false rest reset", Test_AudioPlayingDuringIdle_PreventsFalseRestReset);
        Run("Screen lock for 20s always triggers lock-rest reset", Test_ScreenLock20s_GuaranteedRestReset);
        Run("Meeting and fullscreen DND defers reminder gracefully", Test_MeetingAndFullscreenDnd_DefersReminder);
        Run("Snooze and skip preserve true continuous streak", Test_SnoozeAndSkip_PreserveContinuousStreak);
        Run("Future camera IPresenceSensor extension hook works", Test_FutureCameraPresenceSensorHook);
        Run("Display schedule smooth interpolation and night plateau", Test_DisplayScheduleCalculator);
        Run("TelemetryStore persistence and LLM report generation", Test_TelemetryStore_And_LlmReportGenerator);
        Run("Windows 11 Night Light CloudStore binary codec round-trip", Test_NightLightBlobCodec);
        Run("Dual-tier hourly long break preserves budget across 20s micro-breaks", Test_DualTierHourlyLongBreak);
        Run("Default settings trigger 15s lead pill at 19:45 and reach 00:00 at 20:00", Test_DefaultSettings_TriggersReminderAtExact20Min);
        Run("Chromium multi-process audio matches foreground and ignores pure music", Test_ChromiumMultiProcessAudio_AndMusicIgnore);
        Run("First-run adaptive schedule never brightens monitor and keeps daytime 6500K", Test_AdaptiveFirstRunSchedule_NeverBrightensMonitor);
        Run("Shanghai four-season solar schedule adapts sunrise/sunset across all 365 days", Test_SolarTimeCalculator_ShanghaiSeasons);
        Run("Post-video silence or episode switch preserves full 2-min away grace", Test_VideoWatching_BriefSilenceAfterLongWatch_DoesNotInstantReset);
        Run("VersionComparer semver comparison, 24h auto-check throttle, and PE exe validation", Test_VersionComparer_AndUpdateGuards);
        Run("Long-break away reset triggers on sleep/lock >= threshold and ignores normal idle", Test_LongBreak_AwayReset_OnlyOnSleepOrLock);

        Console.WriteLine($"=== Result: {_passed} passed, {_failed} failed ===");
        return _failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}: {ex.Message}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Test_20MinWork_TriggersReminder_AndSmartTypingDelay()
    {
        var clock = new FakeClock(new DateTime(2026, 12, 25, 10, 0, 0));
        var settings = new AppSettings { WorkIntervalMinutes = 20, SmartTypingDelayMaxSeconds = 30 };
        var engine = new EyeCareEngine(settings, clock);

        int reminderCount = 0;
        engine.ReminderTriggered += () => reminderCount++;

        var activeTyping = new ActivitySnapshot(0.2, false, false, false, false, ActivityCategory.Coding);
        for (int i = 0; i < 1200; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(activeTyping);
        }

        // Still actively typing (<3s idle) -> smart delay holds back reminder briefly
        Assert(reminderCount == 0, $"Expected smart typing delay to hold reminder at 1200s, got {reminderCount}");

        // User pauses typing for 3.5s -> reminder pops immediately
        clock.AdvanceSeconds(1);
        engine.Tick(new ActivitySnapshot(3.5, false, false, false, false, ActivityCategory.Coding));
        Assert(reminderCount == 1, "Expected reminder to trigger once user paused typing");
        Assert(engine.CurrentStatus.State == EyeCareState.Reminding, "Expected state Reminding");
    }

    private static void Test_GuidedBreak_20s_ResetsWorkAndStreak()
    {
        var clock = new FakeClock(new DateTime(2026, 12, 25, 14, 0, 0));
        var settings = new AppSettings { WorkIntervalMinutes = 20, BreakDurationSeconds = 20 };
        var engine = new EyeCareEngine(settings, clock);

        int completedBreaks = 0;
        int recordedStreakSec = 0;
        engine.BreakEnded += ok => { if (ok) completedBreaks++; };
        engine.StreakCompleted += (sec, _, _) => recordedStreakSec = sec;

        var active = new ActivitySnapshot(0.5, false, false, false, false, ActivityCategory.Coding);
        for (int i = 0; i < 600; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(active);
        }

        engine.StartBreakNow();
        Assert(engine.CurrentStatus.State == EyeCareState.OnBreak, "Expected OnBreak state");

        for (int i = 0; i < 20; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(active);
        }

        Assert(completedBreaks == 1, "Expected 1 completed break");
        Assert(recordedStreakSec == 600, $"Expected streak 600s, got {recordedStreakSec}");
        Assert(engine.CurrentStatus.State == EyeCareState.Working, "Expected return to Working");
        Assert(engine.CurrentStatus.WorkSeconds == 0, "Expected WorkSeconds reset to 0");
        Assert(engine.CurrentStatus.CurrentContinuousStreakSeconds == 0, "Expected streak reset to 0");
    }

    private static void Test_NaturalIdle45s_ResetsTimer_AndStaysIdle()
    {
        var clock = new FakeClock(new DateTime(2026, 12, 25, 15, 0, 0));
        var settings = new AppSettings { WorkIntervalMinutes = 20, AutoIdleResetSeconds = 120 };
        var engine = new EyeCareEngine(settings, clock);

        int autoRests = 0;
        int recordedStreak = -1;
        engine.EventRecorded += ev => { if (ev.Type == UsageEventType.AutoRestCompleted) autoRests++; };
        engine.StreakCompleted += (sec, _, _) => recordedStreak = sec;

        var active = new ActivitySnapshot(0.5, false, false, false, false, ActivityCategory.Coding);
        for (int i = 0; i < 300; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(active);
        }

        // Reading docs / thinking motionless for 60s (<120s threshold): must stay Working, ZERO false rest!
        for (int i = 1; i <= 60; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(new ActivitySnapshot(i, false, false, false, false, ActivityCategory.Coding));
        }
        Assert(autoRests == 0 && engine.CurrentStatus.State == EyeCareState.Working,
            $"60s motionless reading must stay Working (got state={engine.CurrentStatus.State}, autoRests={autoRests})");
        Assert(engine.CurrentStatus.WorkSeconds == 360, $"Expected continuous counting 360s, got {engine.CurrentStatus.WorkSeconds}");

        // Continues idle through 120s -> triggers exactly 1 AutoRestCompleted and rolls back idle seconds from streak
        for (int i = 61; i <= 360; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(new ActivitySnapshot(i, false, false, false, false, ActivityCategory.Coding));
        }

        Assert(autoRests == 1, $"Expected exactly 1 AutoRestCompleted, got {autoRests}");
        Assert(recordedStreak == 300, $"Expected streak rolled back to 300s (true departure), got {recordedStreak}");
        Assert(engine.CurrentStatus.WorkSeconds == 0, "Expected WorkSeconds to stay 0 while still away");
        Assert(engine.CurrentStatus.LongBreakWorkSeconds == 300, $"Expected hourly long-break preserved at 300s (no idle auto-reset), got {engine.CurrentStatus.LongBreakWorkSeconds}");
        Assert(engine.CurrentStatus.State == EyeCareState.PossibleRest, "Expected PossibleRest while still away");
    }

    private static void Test_AudioPlayingDuringIdle_PreventsFalseRestReset()
    {
        var clock = new FakeClock(new DateTime(2026, 12, 25, 16, 0, 0));
        var settings = new AppSettings { WorkIntervalMinutes = 20, AutoIdleResetSeconds = 45 };
        var engine = new EyeCareEngine(settings, clock);

        int autoRests = 0;
        engine.EventRecorded += ev => { if (ev.Type == UsageEventType.AutoRestCompleted) autoRests++; };

        // Watching a video: keyboard/mouse idle 60s, but system audio is playing!
        for (int i = 1; i <= 120; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(new ActivitySnapshot(10 + i, false, IsAudioPlaying: true, false, false, ActivityCategory.BrowserAndDocs));
        }

        Assert(autoRests == 0, "Audio playing must prevent false auto-rest reset");
        Assert(engine.CurrentStatus.WorkSeconds == 120, $"Expected WorkSeconds=120 while watching video, got {engine.CurrentStatus.WorkSeconds}");
    }

    private static void Test_ScreenLock20s_GuaranteedRestReset()
    {
        var clock = new FakeClock(new DateTime(2026, 12, 25, 16, 30, 0));
        var settings = new AppSettings { WorkIntervalMinutes = 20, BreakDurationSeconds = 20 };
        var engine = new EyeCareEngine(settings, clock);

        int lockRests = 0;
        engine.EventRecorded += ev => { if (ev.Type == UsageEventType.LockRestCompleted) lockRests++; };

        var active = new ActivitySnapshot(0.5, false, false, false, false, ActivityCategory.Coding);
        for (int i = 0; i < 400; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(active);
        }

        // Win+L lock for 20s even with audio playing
        for (int i = 0; i < 20; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(new ActivitySnapshot(i, IsSessionLocked: true, IsAudioPlaying: true, false, false, ActivityCategory.Other));
        }

        Assert(lockRests == 1, $"Expected 1 LockRestCompleted, got {lockRests}");
        Assert(engine.CurrentStatus.WorkSeconds == 0, "Expected WorkSeconds reset after 20s screen lock");
    }

    private static void Test_MeetingAndFullscreenDnd_DefersReminder()
    {
        var clock = new FakeClock(new DateTime(2026, 12, 25, 11, 0, 0));
        var settings = new AppSettings { WorkIntervalMinutes = 1, SmartTypingDelayMaxSeconds = 0, EnableMeetingAndFullscreenDnd = true };
        var engine = new EyeCareEngine(settings, clock);

        int reminders = 0;
        int dndEvents = 0;
        engine.ReminderTriggered += () => reminders++;
        engine.EventRecorded += ev => { if (ev.Type == UsageEventType.DndDeferred) dndEvents++; };

        var meeting = new ActivitySnapshot(1.0, false, true, false, IsMeetingActive: true, ActivityCategory.MeetingAndMedia, "会议中");
        for (int i = 0; i < 90; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(meeting);
        }

        Assert(reminders == 0, "Must not pop reminder during active meeting");
        Assert(dndEvents == 1, $"Expected DndDeferred logged once per cycle, got {dndEvents}");
        Assert(engine.CurrentStatus.State == EyeCareState.DndPaused, "Expected DndPaused state");
    }

    private static void Test_SnoozeAndSkip_PreserveContinuousStreak()
    {
        var clock = new FakeClock(new DateTime(2026, 12, 25, 13, 0, 0));
        var settings = new AppSettings { WorkIntervalMinutes = 1, SnoozeMinutes = 2, SmartTypingDelayMaxSeconds = 0, ReminderLeadSeconds = 0 };
        var engine = new EyeCareEngine(settings, clock);

        int reminders = 0;
        engine.ReminderTriggered += () => reminders++;

        var active = new ActivitySnapshot(1.0, false, false, false, false, ActivityCategory.Coding);
        for (int i = 0; i < 60; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(active);
        }
        Assert(reminders == 1, "Expected initial reminder at 60s");

        engine.SnoozeReminder(2);
        for (int i = 0; i < 120; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(active);
        }
        Assert(reminders == 2, "Expected second reminder after 2m snooze");

        engine.SkipCycle();
        Assert(engine.CurrentStatus.WorkSeconds == 0, "SkipCycle should reset 20m cycle timer");
        Assert(engine.CurrentStatus.CurrentContinuousStreakSeconds == 180,
            $"SkipCycle must preserve true continuous streak (expected 180, got {engine.CurrentStatus.CurrentContinuousStreakSeconds})");
    }

    private static void Test_FutureCameraPresenceSensorHook()
    {
        var clock = new FakeClock(new DateTime(2026, 12, 25, 17, 0, 0));
        var settings = new AppSettings { WorkIntervalMinutes = 20, BreakDurationSeconds = 20, AutoIdleResetSeconds = 45 };
        var fakeCam = new FakePresenceSensor { IsEnabled = true, CurrentState = PresenceState.Present };
        var engine = new EyeCareEngine(settings, clock, fakeCam);

        int autoRests = 0;
        engine.EventRecorded += ev => { if (ev.Type == UsageEventType.AutoRestCompleted) autoRests++; };

        // Even with 60s keyboard idle, camera sees user staring at screen -> do NOT auto-reset
        for (int i = 1; i <= 60; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(new ActivitySnapshot(5 + i, false, false, false, false, ActivityCategory.Coding));
        }
        Assert(autoRests == 0, "Camera PresenceState.Present must block false idle reset");

        // User looks away from monitor for 20s -> resets in BreakDurationSeconds (20s)
        fakeCam.CurrentState = PresenceState.LookingAway;
        for (int i = 1; i <= 20; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(new ActivitySnapshot(0.5, false, false, false, false, ActivityCategory.Coding));
        }
        Assert(autoRests == 1, "Camera LookingAway for 20s must trigger AutoRestCompleted");
    }

    private static void Test_DisplayScheduleCalculator()
    {
        var settings = new AppSettings { AutoSeasonalSolarEnabled = false }; // Fixed 4-stage baseline (06:30 / 18:00 / 21:00 / 23:00)

        // Daytime plateau (noon) must stay exact 68% / 6500K with zero daytime Night Light
        var noon = DisplayScheduleCalculator.ComputeTarget(new DateTime(2026, 12, 25, 12, 0, 0), settings);
        Assert(noon.Brightness == 68 && noon.Kelvin == 6500, $"Expected noon plateau 68%/6500K, got {noon.Brightness}%/{noon.Kelvin}K");

        // Exact knot hits at Sunset (18:00), Night (21:00), and Late Night (23:00)
        var at18 = DisplayScheduleCalculator.ComputeTarget(new DateTime(2026, 12, 25, 18, 0, 0), settings);
        var at21 = DisplayScheduleCalculator.ComputeTarget(new DateTime(2026, 12, 25, 21, 0, 0), settings);
        var at23 = DisplayScheduleCalculator.ComputeTarget(new DateTime(2026, 12, 25, 23, 0, 0), settings);
        Assert(at18.Brightness == 58 && at18.Kelvin == 5800, $"Expected 18:00 exact 58%/5800K, got {at18.Brightness}%/{at18.Kelvin}K");
        Assert(at21.Brightness == 52 && at21.Kelvin == 5300, $"Expected 21:00 exact 52%/5300K, got {at21.Brightness}%/{at21.Kelvin}K");
        Assert(at23.Brightness == 45 && at23.Kelvin == 4800, $"Expected 23:00 exact 45%/4800K, got {at23.Brightness}%/{at23.Kelvin}K");

        // Continuous smooth monotone descent across 18:00 -> 21:00 -> 23:00 (NO flat evening shelves!)
        var at19 = DisplayScheduleCalculator.ComputeTarget(new DateTime(2026, 12, 25, 19, 0, 0), settings);
        var at20 = DisplayScheduleCalculator.ComputeTarget(new DateTime(2026, 12, 25, 20, 0, 0), settings);
        var at22 = DisplayScheduleCalculator.ComputeTarget(new DateTime(2026, 12, 25, 22, 0, 0), settings);
        Assert(at18.Kelvin > at19.Kelvin && at19.Kelvin > at20.Kelvin && at20.Kelvin > at21.Kelvin && at21.Kelvin > at22.Kelvin && at22.Kelvin > at23.Kelvin,
            $"Expected continuous monotone evening descent, got {at18.Kelvin}->{at19.Kelvin}->{at20.Kelvin}->{at21.Kelvin}->{at22.Kelvin}->{at23.Kelvin}");

        // Late night 01:30 AM must stay steady at Late Night plateau (45%, 4800K)
        var lateNight = DisplayScheduleCalculator.ComputeTarget(new DateTime(2026, 12, 26, 1, 30, 0), settings);
        Assert(lateNight.Brightness == 45 && lateNight.Kelvin == 4800,
            $"Expected 01:30 AM plateau 45%/4800K, got {lateNight.Brightness}%/{lateNight.Kelvin}K");

        // Kelvin RGB check
        var (r65, g65, b65) = DisplayScheduleCalculator.KelvinToRgbMultipliers(6500);
        Assert(r65 == 1.0 && g65 == 1.0 && b65 == 1.0, "6500K must be identity (1,1,1)");
        var (r45, g45, b45) = DisplayScheduleCalculator.KelvinToRgbMultipliers(4500);
        Assert(r45 == 1.0 && g45 < 1.0 && b45 < g45, $"4500K must reduce blue > green, got ({r45},{g45},{b45})");
    }

    private static void Test_TelemetryStore_And_LlmReportGenerator()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "FarSightTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new AppSettings();
            var day = new DateTime(2026, 12, 25, 22, 10, 0);
            using (var store = new TelemetryStore(tempDir))
            {
                for (int i = 0; i < 120; i++)
                {
                    store.RecordActiveSecond(day.AddSeconds(i), ActivityCategory.Coding, brightness: 78, kelvin: 5200, processName: "Code");
                }
                for (int i = 120; i < 180; i++)
                {
                    store.RecordActiveSecond(day.AddSeconds(i), ActivityCategory.BrowserAndDocs, brightness: 78, kelvin: 5200, processName: "chrome");
                }
                store.EndActiveProcessSession();
                store.RecordStreak(50 * 60, new DateTime(2026, 12, 25, 14, 10, 0), new DateTime(2026, 12, 25, 15, 0, 0));
                store.RecordEvent(new UsageEvent { Timestamp = new DateTimeOffset(day), Type = UsageEventType.ReminderShown, WorkSeconds = 1200, ProcessName = "Code" });
                store.RecordEvent(new UsageEvent { Timestamp = new DateTimeOffset(day.AddSeconds(20)), Type = UsageEventType.BreakCompleted, RestSeconds = 20 });
                store.RecordEvent(new UsageEvent { Timestamp = new DateTimeOffset(day.AddSeconds(30)), Type = UsageEventType.BreakCancelled, RestSeconds = 6 });
                store.RecordEvent(new UsageEvent { Timestamp = new DateTimeOffset(day.AddSeconds(40)), Type = UsageEventType.TimerPaused, WorkSeconds = 120 });
                store.RecordEvent(new UsageEvent { Timestamp = new DateTimeOffset(day.AddSeconds(50)), Type = UsageEventType.NightLightToggled, Note = "On" });
                store.Flush();
            }

            // Reload from a brand new store instance to prove persistence works
            using var reloaded = new TelemetryStore(tempDir);
            var recent = reloaded.LoadRecentDays(day, 7);
            Assert(recent.Count == 1, $"Expected 1 day persisted, got {recent.Count}");
            var summary = recent[0];
            Assert(summary.ActiveSeconds == 180, $"Expected 180 active seconds, got {summary.ActiveSeconds}");
            Assert(summary.LateNightActiveSeconds == 180, "Expected 180 late-night seconds after 22:00");
            Assert(summary.NightHighBrightnessSeconds == 180, "Expected 180 night high-brightness (>55%) seconds");
            Assert(summary.StreaksOver45Min == 1 && summary.LongestStreakWindow == "14:10-15:00", "Expected 50m streak recorded");
            Assert(summary.BreaksCompleted == 1 && summary.BreaksCancelled == 1 && summary.RemindersShown == 1, "Expected break counters persisted");
            Assert(summary.ManualPauseCount == 1 && summary.NightLightToggleCount == 1, "Expected pause & NightLight toggle counters persisted");
            Assert(summary.ProcessSeconds.GetValueOrDefault("Code") == 120, $"Expected Code=120s, got {summary.ProcessSeconds.GetValueOrDefault("Code")}");
            Assert(summary.ProcessSeconds.GetValueOrDefault("chrome") == 60, $"Expected chrome=60s, got {summary.ProcessSeconds.GetValueOrDefault("chrome")}");
            Assert(summary.ContextSwitchCount == 1, $"Expected ContextSwitchCount=1, got {summary.ContextSwitchCount}");

            string jsonlPath = Path.Combine(tempDir, "events-2026-12.jsonl");
            var lines = File.ReadAllLines(jsonlPath);
            Assert(File.Exists(jsonlPath) && lines.Length == 7, $"Expected 7 JSONL event lines (2 focus sessions + 5 events), got {lines.Length}");
            string jsonl = string.Join("\n", lines);
            Assert(jsonl.Contains("\"AppFocusSession\"") && jsonl.Contains("\"ProcessName\":\"Code\"") && jsonl.Contains("\"ProcessName\":\"chrome\""),
                "Expected AppFocusSession entries with ProcessName for Code and chrome");

            string report = LlmReportGenerator.GeneratePromptMarkdown(recent, settings, 7, day);
            Assert(report.Contains("程序员用眼习惯分析请求"), "Report missing title");
            Assert(report.Contains("14:10-15:00"), "Report missing longest streak window");
            Assert(report.Contains("编码 / IDE 与终端"), "Report missing coding category");
            Assert(report.Contains("夜间过亮(>70%)"), "Report missing night high brightness insight");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void Test_NightLightBlobCodec()
    {
        // Real Windows 11 Build 26300 bluelightreductionstate (ON, 40 bytes)
        byte[] stateOn =
        {
            0x43, 0x42, 0x01, 0x00, 0x0A, 0x02, 0x01, 0x00, 0x2A, 0x06,
            0xBD, 0xE3, 0xB8, 0xD9, 0x06, 0x2A, 0x2B, 0x0E, 0x12,
            0x43, 0x42, 0x01, 0x00, 0x10, 0x00,
            0xC6, 0x14, 0xE1, 0xC2, 0x89, 0xA9, 0xF0, 0x89, 0xE5, 0xEE, 0x01,
            0x00, 0x00, 0x00, 0x00
        };

        Assert(NightLightBlobCodec.TryDecodeEnabled(stateOn, out bool enabled1) && enabled1, "Expected ON decoded");

        var stateOff = NightLightBlobCodec.PatchEnabled(stateOn, false, 1798206000);
        Assert(stateOff != null && stateOff.Length == 38, "OFF blob should shrink by 2 bytes");
        Assert(stateOff![18] == 0x10, "Inner payload length byte should decrement by 2");
        Assert(NightLightBlobCodec.TryDecodeEnabled(stateOff, out bool enabled2) && !enabled2, "Expected OFF decoded");

        var stateOnAgain = NightLightBlobCodec.PatchEnabled(stateOff, true, 1798206000);
        Assert(stateOnAgain != null && stateOnAgain.Length == 40, "Re-enabled blob should restore 40 bytes");
        Assert(stateOnAgain![18] == 0x12, "Inner payload length byte should restore to 0x12");
        Assert(NightLightBlobCodec.TryDecodeEnabled(stateOnAgain, out bool enabled3) && enabled3, "Expected ON re-decoded");
        Assert(NightLightBlobCodec.ReadTimestamp(stateOnAgain) > NightLightBlobCodec.ReadTimestamp(stateOff), "Timestamp must strictly advance");

        // Real Windows 11 Build 26300 bluelightreductionsettings (4380K)
        byte[] settingsBlob =
        {
            0x43, 0x42, 0x01, 0x00, 0x0A, 0x02, 0x01, 0x00, 0x2A, 0x06,
            0xBB, 0xDD, 0xB9, 0xD9, 0x06, 0x2A, 0x2B, 0x0E, 0x25,
            0x43, 0x42, 0x01, 0x00, 0x02, 0x01,
            0xCA, 0x14, 0x0E, 0x11, 0x2E, 0x1E, 0x00,
            0xCA, 0x1E, 0x0E, 0x06, 0x00,
            0xCF, 0x28, 0xB8, 0x44,
            0xCA, 0x32, 0x0E, 0x11, 0x2E, 0x05, 0x00,
            0xCA, 0x3C, 0x0E, 0x06, 0x2E, 0x36, 0x00,
            0x00, 0x00, 0x00, 0x00
        };

        Assert(NightLightBlobCodec.TryDecodeKelvin(settingsBlob, out int k0) && k0 == 4380, $"Expected 4380K, got {k0}");
        Assert(NightLightBlobCodec.KelvinToStrengthPercent(4380) == 40, "Expected 4380K == 40% Win11 Night Light strength");
        Assert(NightLightBlobCodec.StrengthPercentToKelvin(0) == 6500 && NightLightBlobCodec.StrengthPercentToKelvin(100) == 1200, "Strength bounds mismatch");
        Assert(!NightLightBlobCodec.IsPreviewing(settingsBlob), "Original blob should not have preview flag");

        // Test Build 26300 PREVIEWING (C2 46 01) pulse insert & clean removal + +2s monotonic timestamp
        var withPreview = NightLightBlobCodec.PatchKelvin(settingsBlob, 5300, 1798206100, previewing: true);
        Assert(withPreview != null && withPreview.Length == settingsBlob.Length + 3, "Preview blob should grow by 3 bytes (C2 46 01)");
        Assert(NightLightBlobCodec.IsPreviewing(withPreview), "Expected preview flag ON");
        Assert(NightLightBlobCodec.TryDecodeKelvin(withPreview, out int pk) && pk == 5300, "Expected 5300K with preview ON");

        var afterPreview = NightLightBlobCodec.PatchKelvin(withPreview, 5300, 1798206100, previewing: false);
        Assert(afterPreview != null && afterPreview.Length == settingsBlob.Length, "Preview cleanup should restore exact original length");
        Assert(!NightLightBlobCodec.IsPreviewing(afterPreview), "Expected preview flag cleared");
        Assert(NightLightBlobCodec.ReadTimestamp(afterPreview!) >= NightLightBlobCodec.ReadTimestamp(withPreview!) + 2, "Expected >= +2s timestamp step");

        foreach (int targetK in new[] { 1200, 2700, 4800, 5300, 5800, 6500 })
        {
            var patched = NightLightBlobCodec.PatchKelvin(settingsBlob, targetK, 1798206100);
            int decodedK = 0;
            bool ok = patched != null && NightLightBlobCodec.TryDecodeKelvin(patched, out decodedK);
            Assert(ok && decodedK == targetK,
                $"Kelvin round-trip failed for {targetK}, got {decodedK}");
        }
    }

    private static void Test_DualTierHourlyLongBreak()
    {
        var clock = new FakeClock(new DateTime(2026, 12, 25, 10, 0, 0));
        var settings = new AppSettings
        {
            WorkIntervalMinutes = 20,
            BreakDurationSeconds = 20,
            EnableLongBreak = true,
            LongBreakIntervalMinutes = 60,
            LongBreakDurationMinutes = 5,
            SmartTypingDelayMaxSeconds = 0,
            ReminderLeadSeconds = 0
        };
        var engine = new EyeCareEngine(settings, clock);

        int longBreakCompleted = 0;
        engine.EventRecorded += ev =>
        {
            if (ev.Type == UsageEventType.LongBreakCompleted) longBreakCompleted++;
        };

        var active = new ActivitySnapshot(1.0, false, false, false, false, ActivityCategory.Coding, null, "Code");

        // Cycle 1 (20m) -> micro-break (20s) should NOT reset hourly budget
        for (int i = 0; i < 1200; i++) { clock.AdvanceSeconds(1); engine.Tick(active); }
        Assert(engine.CurrentStatus.State == EyeCareState.Reminding && !engine.CurrentStatus.IsLongBreakActive, "Cycle 1 should trigger micro-break");
        engine.StartBreakNow();
        for (int i = 0; i < 20; i++) { clock.AdvanceSeconds(1); engine.Tick(active); }
        Assert(engine.CurrentStatus.LongBreakWorkSeconds == 1200, "20s micro-break must preserve hourly long-break counter");

        // Cycle 2 (40m total) -> micro-break (20s)
        for (int i = 0; i < 1200; i++) { clock.AdvanceSeconds(1); engine.Tick(active); }
        Assert(!engine.CurrentStatus.IsLongBreakActive, "Cycle 2 (40m) should still be micro-break");
        engine.StartBreakNow();
        for (int i = 0; i < 20; i++) { clock.AdvanceSeconds(1); engine.Tick(active); }
        Assert(engine.CurrentStatus.LongBreakWorkSeconds == 2400, "Expected 2400s accumulated toward 60m long break");

        // Cycle 3 (60m total) -> must trigger Long Break (5m)
        for (int i = 0; i < 1200; i++) { clock.AdvanceSeconds(1); engine.Tick(active); }
        Assert(engine.CurrentStatus.State == EyeCareState.Reminding && engine.CurrentStatus.IsLongBreakActive,
            "At 60m accumulated work, reminder must upgrade to hourly Long Break");

        engine.StartBreakNow();
        Assert(engine.CurrentStatus.BreakTotalSeconds == 300, $"Expected 300s long break, got {engine.CurrentStatus.BreakTotalSeconds}");
        for (int i = 0; i < 300; i++) { clock.AdvanceSeconds(1); engine.Tick(active); }
        Assert(longBreakCompleted == 1, $"Expected 1 LongBreakCompleted event, got {longBreakCompleted}");
        Assert(engine.CurrentStatus.LongBreakWorkSeconds == 0 && !engine.CurrentStatus.IsLongBreakActive,
            "Completing long break must reset hourly counter");
    }

    private static void Test_DefaultSettings_TriggersReminderAtExact20Min()
    {
        var clock = new FakeClock(new DateTime(2026, 12, 26, 0, 30, 0));
        var settings = new AppSettings(); // Default SmartTypingDelayMaxSeconds == 0, ReminderLeadSeconds == 15
        var engine = new EyeCareEngine(settings, clock);

        int reminderCount = 0;
        engine.ReminderTriggered += () => reminderCount++;

        var activeTyping = new ActivitySnapshot(0.1, false, false, false, false, ActivityCategory.Coding, null, "Antigravity");
        for (int i = 0; i < 1185; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(activeTyping);
        }

        Assert(reminderCount == 1, $"Default settings must trigger 15s lead capsule at 19:45 (1185s), got {reminderCount}");
        Assert(engine.CurrentStatus.State == EyeCareState.Reminding, "Expected Reminding at 19:45");
        Assert(engine.CurrentStatus.WorkRemainingSeconds == 15, $"Expected 15s remaining at 19:45, got {engine.CurrentStatus.WorkRemainingSeconds}");

        // Next 15s count smoothly down to 00:00 while pill perimeter ring unwinds
        for (int i = 0; i < 15; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(activeTyping);
        }
        Assert(engine.CurrentStatus.WorkRemainingSeconds == 0, "Expected 00:00 remaining at exact 20:00");
    }

    private static void Test_ChromiumMultiProcessAudio_AndMusicIgnore()
    {
        var music = new HashSet<string>(AppSettings.CreateDefaultMusicProcesses(), StringComparer.OrdinalIgnoreCase);
        var meetings = new HashSet<string>(AppSettings.CreateDefaultMeetingProcesses(), StringComparer.OrdinalIgnoreCase);
        var videos = new HashSet<string>(new[] { "bilibili", "vlc", "mpv", "PotPlayerMini64" }, StringComparer.OrdinalIgnoreCase);

        // Chromium multi-process: ego main window PID=12256, AudioService subprocess PID=26752 -> MUST match!
        Assert(AudioSessionPolicy.ShouldTreatAsWatching(26752, "ego", 12256, "ego", music, meetings, videos),
            "Chromium AudioService subprocess (different PID, same process name 'ego') must match foreground");

        // Same for Chrome / Edge
        Assert(AudioSessionPolicy.ShouldTreatAsWatching(9999, "chrome", 1111, "chrome", music, meetings, videos),
            "Chrome AudioService subprocess must match foreground");

        // Background non-foreground browser playing audio must STILL be ignored (so background web music doesn't block rest)
        Assert(!AudioSessionPolicy.ShouldTreatAsWatching(26752, "ego", 5524, "Antigravity", music, meetings, videos),
            "Non-foreground browser audio should remain ignored");

        // Pure music app in foreground or background must ALWAYS be ignored
        Assert(!AudioSessionPolicy.ShouldTreatAsWatching(8888, "cloudmusic", 8888, "cloudmusic", music, meetings, videos),
            "Pure music player cloudmusic must be ignored");

        // Dedicated video player & meeting app always count as watching
        Assert(AudioSessionPolicy.ShouldTreatAsWatching(7777, "bilibili", 5524, "Antigravity", music, meetings, videos),
            "Dedicated bilibili video player must count as watching");
        Assert(AudioSessionPolicy.ShouldTreatAsWatching(6666, "wemeetapp", 5524, "Antigravity", music, meetings, videos),
            "Meeting app audio must count as watching");
    }

    private static void Test_AdaptiveFirstRunSchedule_NeverBrightensMonitor()
    {
        // User who prefers 40% daytime brightness -> first-run 4-stage schedule must NEVER exceed 40%
        var low = AppSettings.CreateAdaptiveSchedule(40);
        Assert(low.Count == 4, "Expected 4 schedule stages");
        Assert(low.All(p => p.Brightness <= 40), "Adaptive schedule must never brighten above user's 40% current brightness");
        Assert(low[0].Brightness == 40 && low[0].Kelvin == 6500, "Sunrise stage should anchor at 40% / 6500K");
        Assert(low[3].Brightness < low[0].Brightness && low[3].Kelvin == 4800, "Late-night stage should gently step down brightness and warm to 4800K");

        // Legacy 5-node migration preserves custom brightness/kelvin cleanly into 4 stages
        var legacy5 = new List<SchedulePoint>
        {
            new() { Hour = 8, Minute = 30, Brightness = 50, Kelvin = 6500 },
            new() { Hour = 17, Minute = 30, Brightness = 48, Kelvin = 6500 },
            new() { Hour = 19, Minute = 30, Brightness = 42, Kelvin = 5700 },
            new() { Hour = 21, Minute = 0, Brightness = 38, Kelvin = 5200 },
            new() { Hour = 23, Minute = 0, Brightness = 32, Kelvin = 4700 }
        };
        var migrated = AppSettings.MigrateLegacy5To4(legacy5);
        Assert(migrated.Count == 4 && migrated[0].Brightness == 50 && migrated[1].Kelvin == 5700 && migrated[3].Brightness == 32,
            "Legacy 5-node schedule must migrate cleanly to 4 stages preserving user preferences");

        // User at 95% overly bright screen -> safely caps at standard 68% daytime ceiling
        var high = AppSettings.CreateAdaptiveSchedule(95);
        Assert(high[0].Brightness == 68 && high[0].Kelvin == 6500, "High monitor brightness should cap at standard 68% / 6500K");

        // Verify daytime noon interpolation stays at 6500K (zero daytime Night Light flash)
        var noon = DisplayScheduleCalculator.ComputeTarget(new DateTime(2026, 12, 26, 12, 0, 0), new AppSettings());
        Assert(noon.Kelvin == 6500, $"Expected noon Kelvin == 6500, got {noon.Kelvin}");
    }

    private static void Test_SolarTimeCalculator_ShanghaiSeasons()
    {
        // 1. Verify NOAA solar accuracy across 4 seasons + IsNightTime for Auto Theme
        var (winRise, winSet) = SolarTimeCalculator.ComputeShanghaiSolarTimes(new DateTime(2026, 12, 22));
        Assert(winRise >= new TimeSpan(6, 44, 0) && winRise <= new TimeSpan(6, 56, 0), $"Winter sunrise expected ~06:50, got {winRise}");
        Assert(winSet >= new TimeSpan(16, 50, 0) && winSet <= new TimeSpan(17, 2, 0), $"Winter sunset expected ~16:56, got {winSet}");
        Assert(SolarTimeCalculator.IsNightTime(new DateTime(2026, 12, 26, 18, 30, 0)), "Winter 18:30 is after 16:58 sunset -> must be Night/Dark");
        Assert(!SolarTimeCalculator.IsNightTime(new DateTime(2026, 12, 26, 12, 0, 0)), "Winter 12:00 must be Day/Light");

        var (sprRise, sprSet) = SolarTimeCalculator.ComputeShanghaiSolarTimes(new DateTime(2026, 3, 21));
        Assert(sprRise >= new TimeSpan(5, 50, 0) && sprRise <= new TimeSpan(6, 4, 0), $"Spring sunrise expected ~05:56, got {sprRise}");
        Assert(sprSet >= new TimeSpan(18, 0, 0) && sprSet <= new TimeSpan(18, 14, 0), $"Spring sunset expected ~18:06, got {sprSet}");

        var (sumRise, sumSet) = SolarTimeCalculator.ComputeShanghaiSolarTimes(new DateTime(2026, 6, 21));
        Assert(sumRise >= new TimeSpan(4, 44, 0) && sumRise <= new TimeSpan(4, 58, 0), $"Summer sunrise expected ~04:50, got {sumRise}");
        Assert(sumSet >= new TimeSpan(18, 55, 0) && sumSet <= new TimeSpan(19, 8, 0), $"Summer sunset expected ~19:01, got {sumSet}");
        Assert(!SolarTimeCalculator.IsNightTime(new DateTime(2026, 6, 21, 18, 30, 0)), "Summer 18:30 is before 19:01 sunset -> must stay Day/Light");

        var (autRise, autSet) = SolarTimeCalculator.ComputeShanghaiSolarTimes(new DateTime(2026, 9, 23));
        Assert(autRise >= new TimeSpan(5, 38, 0) && autRise <= new TimeSpan(5, 52, 0), $"Autumn sunrise expected ~05:44, got {autRise}");
        Assert(autSet >= new TimeSpan(17, 46, 0) && autSet <= new TimeSpan(18, 0, 0), $"Autumn sunset expected ~17:52, got {autSet}");

        // 2. Verify all 365 days of 2026 produce strictly ordered 4 stages while preserving custom brightness/kelvin
        var customValues = AppSettings.CreateAdaptiveSchedule(50);
        for (int day = 0; day < 365; day++)
        {
            var d = new DateTime(2026, 1, 1).AddDays(day);
            var seasonal = SolarTimeCalculator.ApplySeasonalSolarTimes(customValues, d);
            Assert(seasonal.Count == 4, $"Day {d:yyyy-MM-dd} expected 4 stages");
            for (int i = 0; i < 3; i++)
            {
                Assert(seasonal[i].TotalMinutes < seasonal[i + 1].TotalMinutes,
                    $"Day {d:yyyy-MM-dd} stage {i} ({seasonal[i].TimeLabel}) must precede stage {i + 1} ({seasonal[i + 1].TimeLabel})");
            }
            Assert(seasonal[0].Brightness == 50 && seasonal[3].Kelvin == 4800,
                $"Day {d:yyyy-MM-dd} must preserve user Brightness/Kelvin values");
            Assert(SolarTimeCalculator.MatchesSeasonalTimes(seasonal, d),
                $"Day {d:yyyy-MM-dd} must round-trip MatchesSeasonalTimes");
        }

        // 3. Verify continuous evening curve shifts dynamically at 17:30 between Winter (sunset 17:00) vs Summer (sunset 19:00)
        var settings = new AppSettings { AutoSeasonalSolarEnabled = true };
        var winter1730 = DisplayScheduleCalculator.ComputeTarget(new DateTime(2026, 12, 26, 17, 30, 0), settings);
        var summer1730 = DisplayScheduleCalculator.ComputeTarget(new DateTime(2026, 6, 21, 17, 30, 0), settings);
        Assert(winter1730.Kelvin < 5800 && winter1730.SegmentLabel == "自动 · 傍晚",
            $"Winter 17:30 (past 17:00 sunset) expected <5800K / 自动 · 傍晚, got {winter1730.Kelvin}K / {winter1730.SegmentLabel}");
        Assert(summer1730.Kelvin == 6500 && summer1730.SegmentLabel == "自动 · 白天",
            $"Summer 17:30 (before 18:00 pre-sunset ramp) must remain 6500K / 自动 · 白天, got {summer1730.Kelvin}K / {summer1730.SegmentLabel}");
    }

    private static void Test_VideoWatching_BriefSilenceAfterLongWatch_DoesNotInstantReset()
    {
        var clock = new FakeClock(new DateTime(2026, 12, 26, 16, 0, 0));
        var settings = new AppSettings { WorkIntervalMinutes = 20, AutoIdleResetSeconds = 120 };
        var engine = new EyeCareEngine(settings, clock);

        int autoRests = 0;
        engine.EventRecorded += ev => { if (ev.Type == UsageEventType.AutoRestCompleted) autoRests++; };

        // Watch a video in ego for 10 minutes (600s) without touching mouse or keyboard
        for (int i = 1; i <= 600; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(new ActivitySnapshot(i, false, IsAudioPlaying: true, false, false, ActivityCategory.BrowserAndDocs, ForegroundProcessName: "ego"));
        }
        Assert(autoRests == 0 && engine.CurrentStatus.WorkSeconds == 600,
            $"Expected 600s active watching, got work={engine.CurrentStatus.WorkSeconds}, autoRests={autoRests}");

        // Episode transitions / 30s silent pause while IdleSeconds is already 601..630 (>= 120s!):
        // MUST NOT trigger instant reset!
        for (int i = 601; i <= 630; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(new ActivitySnapshot(i, false, IsAudioPlaying: false, false, false, ActivityCategory.BrowserAndDocs, ForegroundProcessName: "ego"));
        }
        Assert(autoRests == 0 && engine.CurrentStatus.State == EyeCareState.Working,
            $"30s silence after 10-min video must NOT instant-reset (autoRests={autoRests}, state={engine.CurrentStatus.State})");

        // Next episode starts playing -> resets away grace cleanly
        for (int i = 631; i <= 660; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(new ActivitySnapshot(i, false, IsAudioPlaying: true, false, false, ActivityCategory.BrowserAndDocs, ForegroundProcessName: "ego"));
        }
        Assert(autoRests == 0 && engine.CurrentStatus.WorkSeconds == 660,
            $"Expected resumed watching work=660, got {engine.CurrentStatus.WorkSeconds}");

        // Now video truly stops and user walks away for full 120s -> triggers AutoRestCompleted at exact 120s post-stop
        for (int i = 661; i <= 780; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(new ActivitySnapshot(i, false, IsAudioPlaying: false, false, false, ActivityCategory.BrowserAndDocs, ForegroundProcessName: "ego"));
        }
        Assert(autoRests == 1 && engine.CurrentStatus.State == EyeCareState.PossibleRest,
            $"Expected AutoRestCompleted after full 120s post-video silence (autoRests={autoRests}, state={engine.CurrentStatus.State})");
    }

    private static void Test_VersionComparer_AndUpdateGuards()
    {
        // Semantic version comparison across tag & AssemblyVersion formats
        Assert(VersionComparer.IsNewerVersion("0.0.5", "v0.0.6"), "v0.0.6 must be newer than 0.0.5");
        Assert(VersionComparer.IsNewerVersion("0.0.6.0", "v0.1.0"), "v0.1.0 must be newer than 0.0.6.0");
        Assert(!VersionComparer.IsNewerVersion("0.0.6.0", "v0.0.6"), "Same version v0.0.6 vs 0.0.6.0 must NOT be newer");
        Assert(!VersionComparer.IsNewerVersion("v0.0.7", "v0.0.6"), "Older version v0.0.6 must NOT be newer than v0.0.7");
        Assert(!VersionComparer.IsNewerVersion("0.0.6", "not-a-version"), "Malformed tag must fail safely");

        // 24-hour daily auto-check throttle
        var t0 = new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);
        Assert(VersionComparer.ShouldRunDailyAutoCheck(true, null, t0), "First-ever check should run when enabled");
        Assert(!VersionComparer.ShouldRunDailyAutoCheck(false, null, t0), "Disabled auto-check must never run");
        Assert(!VersionComparer.ShouldRunDailyAutoCheck(true, t0, t0.AddHours(12)), "12h later must skip auto-check");
        Assert(VersionComparer.ShouldRunDailyAutoCheck(true, t0, t0.AddHours(24)), "24h later must allow auto-check");

        // Downloaded executable PE header + size guard (prevents replacing exe with HTML error page)
        byte[] validPe = { (byte)'M', (byte)'Z', 0x90, 0x00 };
        byte[] htmlErr = { (byte)'<', (byte)'!', (byte)'D', (byte)'O' };
        Assert(VersionComparer.IsValidWindowsExecutable(validPe, 820_000, 820_000), "Valid MZ 820KB binary must pass");
        Assert(!VersionComparer.IsValidWindowsExecutable(htmlErr, 820_000, 820_000), "HTML payload must be rejected");
        Assert(!VersionComparer.IsValidWindowsExecutable(validPe, 12_000, 820_000), "Truncated 12KB payload must be rejected");
        Assert(!VersionComparer.IsValidWindowsExecutable(validPe, 500_000, 820_000), "Size mismatch must be rejected");

        // Release note summary strips markdown headings & SHA256 lines cleanly
        string summary = VersionComparer.SummarizeReleaseNotes("## v0.0.6 更新日志\n- **新图标**：双主题高清图标\n- 新增应用内自动更新\n- SHA256: ABCD");
        Assert(summary.Contains("新图标") && !summary.Contains("SHA256") && !summary.Contains("##"),
            $"Unexpected release summary: {summary}");
    }

    private static void Test_LongBreak_AwayReset_OnlyOnSleepOrLock()
    {
        var clock = new FakeClock(new DateTime(2026, 12, 27, 1, 23, 0));
        var settings = new AppSettings
        {
            WorkIntervalMinutes = 20,
            LongBreakIntervalMinutes = 60,
            LongBreakDurationMinutes = 5,
            LongBreakAwayResetMinutes = 10,
            AutoIdleResetSeconds = 120
        };
        var engine = new EyeCareEngine(settings, clock);
        var active = new ActivitySnapshot(0.5, false, false, false, false, ActivityCategory.Coding, null, "Code");
        var locked = new ActivitySnapshot(10.0, IsSessionLocked: true, false, false, false, ActivityCategory.Coding, null, "Code");

        // 1. Work 30 minutes (1800s)
        for (int i = 0; i < 1800; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(active);
        }
        Assert(engine.CurrentStatus.LongBreakWorkSeconds >= 1700, $"Expected ~1800s long break work, got {engine.CurrentStatus.LongBreakWorkSeconds}");

        // 2. Normal keyboard/mouse idle for 15 minutes (900s >= 10 min) WITHOUT lock/sleep -> must NOT reset long break!
        for (int i = 1; i <= 900; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(new ActivitySnapshot(i, false, false, false, false, ActivityCategory.Coding, null, "Code"));
        }
        Assert(engine.CurrentStatus.LongBreakWorkSeconds >= 1600,
            $"Normal idle without lock/sleep must NOT reset long break, got {engine.CurrentStatus.LongBreakWorkSeconds}");

        // 3. Short screen lock for 5 minutes (300s < 10 min) -> must NOT reset long break
        for (int i = 0; i < 300; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(locked);
        }
        Assert(engine.CurrentStatus.LongBreakWorkSeconds >= 1600,
            $"5-min lock (<10 min threshold) must NOT reset long break, got {engine.CurrentStatus.LongBreakWorkSeconds}");

        // 4. Continue lock for another 5 minutes (total 600s == 10 min) -> MUST reset long break to 0!
        for (int i = 0; i < 300; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(locked);
        }
        Assert(engine.CurrentStatus.LongBreakWorkSeconds == 0,
            $"10-min lock must reset long break to 0, got {engine.CurrentStatus.LongBreakWorkSeconds}");

        // 5. Work 58 minutes (3480s), then PC sleeps overnight for 9 hours (wall-clock jump) -> MUST reset both long break & work!
        for (int i = 0; i < 3480; i++)
        {
            clock.AdvanceSeconds(1);
            engine.Tick(active);
        }
        Assert(engine.CurrentStatus.LongBreakWorkSeconds >= 3400, $"Expected ~3480s before sleep, got {engine.CurrentStatus.LongBreakWorkSeconds}");

        clock.AdvanceSeconds(9 * 3600); // Overnight 9h sleep
        engine.Tick(active);
        Assert(engine.CurrentStatus.LongBreakWorkSeconds <= 1,
            $"Overnight 9h sleep must reset long break immediately on wake, got {engine.CurrentStatus.LongBreakWorkSeconds}");
        Assert(engine.CurrentStatus.WorkSeconds <= 1,
            $"Overnight 9h sleep must reset micro-break work timer on wake, got {engine.CurrentStatus.WorkSeconds}");
    }

    private sealed class FakeClock : IClock
    {
        public FakeClock(DateTime start) => Now = start;
        public DateTime Now { get; private set; }
        public DateTimeOffset NowOffset => new(Now);
        public void AdvanceSeconds(int sec) => Now = Now.AddSeconds(sec);
    }

    private sealed class FakePresenceSensor : IPresenceSensor
    {
        public bool IsEnabled { get; set; }
        public PresenceState CurrentState { get; set; } = PresenceState.Unknown;
        public PresenceReading ReadPresence() => new(CurrentState, 65.0, 0.99);
    }
}
