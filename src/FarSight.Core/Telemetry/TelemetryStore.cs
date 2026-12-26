using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FarSight.Core.Models;

namespace FarSight.Core.Telemetry;

/// <summary>
/// Persists structured eye-usage telemetry locally:
/// - Append-only event stream: logs/events-yyyy-MM.jsonl
/// - Per-day aggregated summary: logs/daily-yyyy-MM.json (atomic writes, LLM-ready)
/// </summary>
public sealed class TelemetryStore : IDisposable
{
    private readonly string _logsDir;
    private readonly object _sync = new();
    private readonly JsonSerializerOptions _jsonlOptions;
    private readonly JsonSerializerOptions _summaryOptions;

    private string? _loadedMonthKey;
    private Dictionary<string, DailySummary> _monthSummaries = new();
    private bool _dirty;
    private DateTime _lastFlushUtc = DateTime.UtcNow;

    // Active foreground app focus session tracker (logs sessions >= 30s on switch/flush)
    private string? _activeProcessName;
    private ActivityCategory _activeProcessCategory;
    private DateTime? _activeProcessStart;
    private DateTime _activeProcessLastTick;
    private int _activeProcessSeconds;
    private int _activeProcessLastBrightness;
    private int _activeProcessLastKelvin;

    public TelemetryStore(string logsDirectory)
    {
        _logsDir = logsDirectory;
        Directory.CreateDirectory(_logsDir);

        _jsonlOptions = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() }
        };
        _summaryOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        };
    }

    public string LogsDirectory => _logsDir;

    public void RecordActiveSecond(DateTime now, ActivityCategory category, int brightness, int kelvin, string? processName = null)
    {
        lock (_sync)
        {
            var summary = GetOrCreateDay(now);
            summary.ActiveSeconds++;

            string hhmm = now.ToString("HH:mm");
            summary.FirstActiveTime ??= hhmm;
            summary.LastActiveTime = hhmm;

            if (now.Hour >= 0 && now.Hour < 24)
            {
                summary.HourlyActiveSeconds[now.Hour]++;
            }

            if (now.Hour >= 22 || now.Hour < 5)
            {
                summary.LateNightActiveSeconds++;
            }

            string catKey = category.ToString();
            summary.CategorySeconds[catKey] = summary.CategorySeconds.GetValueOrDefault(catKey) + 1;

            // Record per-process active time, context switches, and focus sessions (>=30s)
            string procKey = NormalizeProcessKey(summary.ProcessSeconds, processName);
            summary.ProcessSeconds[procKey] = summary.ProcessSeconds.GetValueOrDefault(procKey) + 1;
            TrackProcessFocusLocked(summary, now, procKey, category, brightness, kelvin);

            // Sample optical exposure once every 10 active seconds (or accumulate per second for precision)
            bool isNightOpticalWindow = now.Hour > 19 || (now.Hour == 19 && now.Minute >= 30) || now.Hour < 6;
            if (isNightOpticalWindow)
            {
                summary.NightBrightnessSum += brightness;
                summary.NightKelvinSum += kelvin;
                summary.NightOpticalSamples++;
                if (brightness > 70)
                {
                    summary.NightHighBrightnessSeconds++;
                }
            }
            else
            {
                summary.DayBrightnessSum += brightness;
                summary.DayOpticalSamples++;
            }

            _dirty = true;
            if ((DateTime.UtcNow - _lastFlushUtc).TotalSeconds >= 60)
            {
                FlushLocked();
            }
        }
    }

    public void EndActiveProcessSession()
    {
        lock (_sync)
        {
            FlushActiveProcessSessionLocked();
        }
    }

    public void RecordStreak(int streakSeconds, DateTime start, DateTime end)
    {
        lock (_sync)
        {
            var summary = GetOrCreateDay(end);
            if (streakSeconds > summary.LongestStreakSeconds)
            {
                summary.LongestStreakSeconds = streakSeconds;
                summary.LongestStreakWindow = $"{start:HH:mm}-{end:HH:mm}";
            }

            if (streakSeconds >= 30 * 60)
            {
                summary.StreaksOver30Min++;
            }
            if (streakSeconds >= 45 * 60)
            {
                summary.StreaksOver45Min++;
            }

            _dirty = true;
            FlushLocked();
        }
    }

    public void RecordEvent(UsageEvent ev)
    {
        lock (_sync)
        {
            // 1. Append to monthly JSONL event log
            string monthKey = ev.Timestamp.LocalDateTime.ToString("yyyy-MM");
            string jsonlPath = Path.Combine(_logsDir, $"events-{monthKey}.jsonl");
            string line = JsonSerializer.Serialize(ev, _jsonlOptions);
            File.AppendAllText(jsonlPath, line + Environment.NewLine, Encoding.UTF8);

            // 2. Update daily summary counters
            var summary = GetOrCreateDay(ev.Timestamp.LocalDateTime);
            switch (ev.Type)
            {
                case UsageEventType.ReminderShown:
                    summary.RemindersShown++;
                    break;
                case UsageEventType.BreakCompleted:
                    summary.BreaksCompleted++;
                    break;
                case UsageEventType.LongBreakCompleted:
                    summary.LongBreaksCompleted++;
                    summary.BreaksCompleted++;
                    break;
                case UsageEventType.BreakCancelled:
                    summary.BreaksCancelled++;
                    break;
                case UsageEventType.AutoRestCompleted:
                    summary.AutoRestsCompleted++;
                    break;
                case UsageEventType.LockRestCompleted:
                    summary.LockRestsCompleted++;
                    break;
                case UsageEventType.ReminderSnoozed:
                    summary.RemindersSnoozed++;
                    break;
                case UsageEventType.ReminderSkipped:
                    summary.RemindersSkipped++;
                    break;
                case UsageEventType.DndDeferred:
                    summary.DndDeferredCount++;
                    break;
                case UsageEventType.ManualBrightnessChanged:
                    summary.ManualBrightnessOverrides++;
                    break;
                case UsageEventType.TimerPaused:
                    summary.ManualPauseCount++;
                    FlushActiveProcessSessionLocked();
                    break;
                case UsageEventType.NightLightToggled:
                    summary.NightLightToggleCount++;
                    break;
            }

            _dirty = true;
            FlushLocked();
        }
    }

    public DailySummary GetTodaySummary(DateTime today)
    {
        lock (_sync)
        {
            var s = GetOrCreateDay(today);
            return CloneSummary(s);
        }
    }

    public IReadOnlyList<DailySummary> LoadRecentDays(DateTime endDate, int days)
    {
        lock (_sync)
        {
            days = Math.Clamp(days, 1, 365);
            var startDate = endDate.Date.AddDays(-(days - 1));
            var months = new HashSet<string>();
            for (var d = startDate; d <= endDate.Date; d = d.AddDays(1))
            {
                months.Add(d.ToString("yyyy-MM"));
            }

            var all = new Dictionary<string, DailySummary>();
            foreach (string monthKey in months)
            {
                // Reuse already-loaded in-memory month dictionary for zero disk I/O during live 5s auto-refresh
                var loaded = string.Equals(monthKey, _loadedMonthKey, StringComparison.Ordinal)
                    ? _monthSummaries
                    : ReadMonthFile(monthKey);
                foreach (var kv in loaded)
                {
                    all[kv.Key] = kv.Value;
                }
            }

            var result = new List<DailySummary>();
            for (var d = startDate; d <= endDate.Date; d = d.AddDays(1))
            {
                string key = d.ToString("yyyy-MM-dd");
                if (all.TryGetValue(key, out var summary))
                {
                    result.Add(summary);
                }
            }

            return result;
        }
    }

    public void Flush()
    {
        lock (_sync)
        {
            FlushLocked();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            FlushActiveProcessSessionLocked();
            FlushLocked();
        }
    }

    private static string NormalizeProcessKey(Dictionary<string, int> existing, string? processName)
    {
        string raw = string.IsNullOrWhiteSpace(processName) ? "Unknown" : processName.Trim();
        foreach (string key in existing.Keys)
        {
            if (string.Equals(key, raw, StringComparison.OrdinalIgnoreCase))
            {
                return key;
            }
        }
        return raw;
    }

    private void TrackProcessFocusLocked(
        DailySummary summary,
        DateTime now,
        string procKey,
        ActivityCategory category,
        int brightness,
        int kelvin)
    {
        bool gapExceeded = _activeProcessStart.HasValue && (now - _activeProcessLastTick).TotalSeconds > 30;
        bool switchedProcess = _activeProcessName != null && !string.Equals(_activeProcessName, procKey, StringComparison.OrdinalIgnoreCase);

        if (gapExceeded || switchedProcess)
        {
            FlushActiveProcessSessionLocked();
            if (switchedProcess)
            {
                summary.ContextSwitchCount++;
                string switchKey = NormalizeProcessKey(summary.ProcessSwitches, procKey);
                summary.ProcessSwitches[switchKey] = summary.ProcessSwitches.GetValueOrDefault(switchKey) + 1;
            }
        }
        else if (_activeProcessName == null)
        {
            string switchKey = NormalizeProcessKey(summary.ProcessSwitches, procKey);
            summary.ProcessSwitches[switchKey] = summary.ProcessSwitches.GetValueOrDefault(switchKey) + 1;
        }

        if (!_activeProcessStart.HasValue)
        {
            _activeProcessName = procKey;
            _activeProcessCategory = category;
            _activeProcessStart = now;
            _activeProcessSeconds = 0;
        }

        _activeProcessSeconds++;
        _activeProcessLastTick = now;
        _activeProcessLastBrightness = brightness;
        _activeProcessLastKelvin = kelvin;
    }

    private void FlushActiveProcessSessionLocked()
    {
        if (_activeProcessStart.HasValue && _activeProcessSeconds >= 30 && !string.IsNullOrEmpty(_activeProcessName))
        {
            var start = _activeProcessStart.Value;
            var end = _activeProcessLastTick;
            var ev = new UsageEvent
            {
                Timestamp = new DateTimeOffset(end),
                Type = UsageEventType.AppFocusSession,
                WorkSeconds = _activeProcessSeconds,
                Brightness = _activeProcessLastBrightness,
                Kelvin = _activeProcessLastKelvin,
                Category = _activeProcessCategory,
                ProcessName = _activeProcessName,
                Note = $"{start:HH:mm}-{end:HH:mm}"
            };

            string monthKey = end.ToString("yyyy-MM");
            string jsonlPath = Path.Combine(_logsDir, $"events-{monthKey}.jsonl");
            string line = JsonSerializer.Serialize(ev, _jsonlOptions);
            File.AppendAllText(jsonlPath, line + Environment.NewLine, Encoding.UTF8);
        }

        _activeProcessName = null;
        _activeProcessStart = null;
        _activeProcessSeconds = 0;
    }

    private DailySummary GetOrCreateDay(DateTime localTime)
    {
        string monthKey = localTime.ToString("yyyy-MM");
        if (_loadedMonthKey != monthKey)
        {
            FlushLocked();
            _monthSummaries = ReadMonthFile(monthKey);
            _loadedMonthKey = monthKey;
        }

        string dateKey = localTime.ToString("yyyy-MM-dd");
        if (!_monthSummaries.TryGetValue(dateKey, out var summary))
        {
            summary = new DailySummary { Date = dateKey };
            _monthSummaries[dateKey] = summary;
            _dirty = true;
        }

        if (summary.HourlyActiveSeconds.Length != 24)
        {
            var fixedArr = new int[24];
            Array.Copy(summary.HourlyActiveSeconds, fixedArr, Math.Min(24, summary.HourlyActiveSeconds.Length));
            summary.HourlyActiveSeconds = fixedArr;
        }

        return summary;
    }

    private Dictionary<string, DailySummary> ReadMonthFile(string monthKey)
    {
        string path = Path.Combine(_logsDir, $"daily-{monthKey}.json");
        if (!File.Exists(path))
        {
            return new Dictionary<string, DailySummary>();
        }

        try
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<Dictionary<string, DailySummary>>(json, _summaryOptions)
                   ?? new Dictionary<string, DailySummary>();
        }
        catch
        {
            return new Dictionary<string, DailySummary>();
        }
    }

    private void FlushLocked()
    {
        if (!_dirty || string.IsNullOrEmpty(_loadedMonthKey))
        {
            return;
        }

        string path = Path.Combine(_logsDir, $"daily-{_loadedMonthKey}.json");
        string tmp = path + ".tmp";
        string json = JsonSerializer.Serialize(_monthSummaries, _summaryOptions);
        File.WriteAllText(tmp, json, Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);

        _dirty = false;
        _lastFlushUtc = DateTime.UtcNow;
    }

    private static DailySummary CloneSummary(DailySummary s)
    {
        string json = JsonSerializer.Serialize(s);
        return JsonSerializer.Deserialize<DailySummary>(json) ?? new DailySummary { Date = s.Date };
    }
}
