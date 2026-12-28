using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using FarSight.Core.Abstractions;
using FarSight.Core.Engine;
using FarSight.Core.Models;
using Microsoft.Win32;

namespace FarSight.App.Services;

/// <summary>
/// Ultra-lightweight Windows activity sensor (zero Process[] allocations, zero handle leaks, cached hWnd lookup):
/// - Keyboard/mouse idle seconds via GetLastInputInfo
/// - Session lock state via SystemEvents.SessionSwitch
/// - Throttled Core Audio playback check (only when idle or every 5s)
/// - Cached fullscreen/meeting detection via single-pass Toolhelp32 snapshot (at most every 10s)
/// </summary>
public sealed class WindowsActivitySensor : IActivitySensor, IDisposable
{
    private static readonly HashSet<string> CodingProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Code", "Code - Insiders", "devenv", "rider64", "idea64", "pycharm64", "webstorm64",
        "goland64", "clion64", "datagrip64", "Cursor", "Windsurf", "Antigravity",
        "WindowsTerminal", "wt", "pwsh", "powershell", "cmd", "mintty", "git-bash",
        "sublime_text", "notepad++", "zed", "nvim", "Postman", "Docker Desktop"
    };

    private static readonly HashSet<string> BrowserAndDocsProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "Arc", "ego", "Zen", "Floorp", "Waterfox",
        "AcroRd32", "Acrobat", "SumatraPDF", "Obsidian", "Notion", "Typora",
        "WINWORD", "EXCEL", "POWERPNT", "ONENOTE", "wps", "et", "wpp"
    };

    private static readonly HashSet<string> MeetingAndMediaProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "wemeetapp", "TencentMeeting", "Feishu", "Lark", "Zoom", "Teams", "ms-teams",
        "DingTalk", "obs64", "PotPlayerMini64", "PotPlayerMini", "vlc", "mpv",
        "bilibili", "iqiyi", "YouTube", "Spotify", "cloudmusic"
    };

    private static readonly HashSet<string> CommunicationProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "WeChat", "Weixin", "QQ", "TIM", "Telegram", "Slack", "Discord", "OUTLOOK", "Thunderbird"
    };

    private static readonly HashSet<string> VideoPlayerProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "PotPlayerMini64", "PotPlayerMini", "vlc", "mpv", "bilibili", "iqiyi", "YouTube", "mpc-hc64", "mpc-be64"
    };

    private static readonly HashSet<string> ShellExcludedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "SearchHost", "ShellExperienceHost", "StartMenuExperienceHost",
        "LockApp", "FarSight", "ApplicationFrameHost", "TextInputHost", "SystemSettings",
        "Snipaste", "PixPin", "ScreenClippingHost", "SnippingTool", "ShareX", "Flameshot",
        "FSCapture", "TrafficMonitor", "PowerToys"
    };

    private static readonly HashSet<string> AlwaysRunningImApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "Feishu", "Lark", "DingTalk"
    };

    private readonly uint _selfProcessId = (uint)Environment.ProcessId;
    private readonly StringBuilder _pathBuffer = new(512);
    private HashSet<string> _meetingProcessSet;
    private HashSet<string> _ignoredMusicProcessSet;
    private volatile bool _isSessionLocked;
    private volatile bool _isDisplayOff;
    private bool _disposed;

    // Lightweight caches so normal 1Hz ticks do near-zero OS work
    private IntPtr _lastFgHwnd;
    private uint _lastFgPid;
    private string? _lastFgProcName;
    private DateTime _lastAudioCheckUtc = DateTime.MinValue;
    private DateTime _lastVisualAudioDetectedUtc = DateTime.MinValue;
    private bool _cachedAudioPlaying;
    private DateTime _lastBgMeetingCheckUtc = DateTime.MinValue;
    private bool _cachedBgMeetingRunning;

    public WindowsActivitySensor(IEnumerable<string> meetingProcessNames, IEnumerable<string>? ignoredMusicProcessNames = null)
    {
        _meetingProcessSet = new HashSet<string>(meetingProcessNames, StringComparer.OrdinalIgnoreCase);
        _ignoredMusicProcessSet = new HashSet<string>(
            ignoredMusicProcessNames ?? AppSettings.CreateDefaultMusicProcesses(),
            StringComparer.OrdinalIgnoreCase);
        SystemEvents.SessionSwitch += OnSessionSwitch;
    }

    public void SetDisplayOff(bool isOff) => _isDisplayOff = isOff;

    public void UpdateProcessRules(IEnumerable<string> meetingProcessNames, IEnumerable<string> ignoredMusicProcessNames)
    {
        _meetingProcessSet = new HashSet<string>(meetingProcessNames, StringComparer.OrdinalIgnoreCase);
        _ignoredMusicProcessSet = new HashSet<string>(ignoredMusicProcessNames, StringComparer.OrdinalIgnoreCase);
        _lastBgMeetingCheckUtc = DateTime.MinValue;
        _lastAudioCheckUtc = DateTime.MinValue;
    }

    public void UpdateMeetingProcesses(IEnumerable<string> meetingProcessNames)
    {
        _meetingProcessSet = new HashSet<string>(meetingProcessNames, StringComparer.OrdinalIgnoreCase);
        _lastBgMeetingCheckUtc = DateTime.MinValue;
    }

    public IReadOnlyList<string> GetRunningDesktopProcesses()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var buf = new StringBuilder(512);
        try
        {
            Win32Native.EnumWindows((hWnd, _) =>
            {
                if (!Win32Native.IsWindowVisible(hWnd)) return true;
                Win32Native.GetWindowThreadProcessId(hWnd, out uint pid);
                if (pid == 0 || pid == _selfProcessId) return true;
                string? name = QueryProcessNameByPid(pid, buf);
                if (!string.IsNullOrWhiteSpace(name) && !ShellExcludedProcesses.Contains(name))
                {
                    names.Add(name);
                }
                return true;
            }, IntPtr.Zero);
        }
        catch { }

        return names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public ActivitySnapshot Capture()
    {
        double idleSec = GetIdleSeconds();
        var nowUtc = DateTime.UtcNow;

        IntPtr fg = Win32Native.GetForegroundWindow();
        if (fg != _lastFgHwnd)
        {
            _lastFgHwnd = fg;
            _lastFgProcName = QueryForegroundProcessName(fg, out _lastFgPid);
        }

        // ZERO COM/AudioDevProps2 calls while user is actively typing/mousing (<5s idle)!
        // Once idle >= 5s, inspect per-process Core Audio sessions across ALL active output devices (every 5s),
        // matching foreground by PID OR process name (fixes Chromium/Electron multi-process AudioService!),
        // while still ignoring configured pure music players and background non-foreground browser tabs.
        bool audioPlaying = false;
        if (idleSec >= 5.0)
        {
            if ((nowUtc - _lastAudioCheckUtc).TotalSeconds >= 5.0)
            {
                _cachedAudioPlaying = HasActiveVisualAudio(_lastFgPid, _lastFgProcName, nowUtc);
                _lastAudioCheckUtc = nowUtc;
            }
            audioPlaying = _cachedAudioPlaying;
        }
        else
        {
            _cachedAudioPlaying = false;
            _lastAudioCheckUtc = DateTime.MinValue;
            _lastVisualAudioDetectedUtc = DateTime.MinValue;
        }

        string? fgProcName = _lastFgProcName;
        bool isSelf = _lastFgPid == _selfProcessId;
        bool isFullscreen = !isSelf && IsWindowFullscreen(fg, fgProcName);
        bool isMeeting = IsMeetingInProgress(fgProcName, audioPlaying, nowUtc);
        var category = ClassifyProcess(fgProcName);

        string? dndReason = null;
        if (isMeeting)
        {
            dndReason = $"会议中 ({fgProcName ?? "会议应用"})";
        }
        else if (isFullscreen)
        {
            dndReason = $"全屏模式 ({fgProcName ?? "应用"})";
        }

        return new ActivitySnapshot(
            IdleSeconds: idleSec,
            IsSessionLocked: _isSessionLocked || _isDisplayOff,
            IsAudioPlaying: audioPlaying,
            IsFullscreenApp: isFullscreen,
            IsMeetingActive: isMeeting,
            ForegroundCategory: category,
            DndReason: dndReason,
            ForegroundProcessName: fgProcName);
    }

    public static double GetIdleSeconds()
    {
        var lii = new Win32Native.LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<Win32Native.LASTINPUTINFO>() };
        if (!Win32Native.GetLastInputInfo(ref lii))
        {
            return 0;
        }
        uint nowTick = Win32Native.GetTickCount();
        uint elapsedMs = unchecked(nowTick - lii.dwTime);
        return elapsedMs / 1000.0;
    }

    /// <summary>
    /// Per-process Core Audio session check across ALL active render endpoints via IAudioSessionManager2:
    /// - Ignores pure music players (cloudmusic, QQMusic, Spotify, etc.) so listening to music while away still resets rest!
    /// - Matches foreground audio by PID OR process name, so Chromium/Electron multi-process browsers
    ///   (e.g. ego.exe / chrome.exe / msedge.exe where AudioService runs in a child PID) are reliably detected!
    /// - Holds active audio across brief (&lt;=15s) dialogue silence pauses while session state remains Active.
    /// </summary>
    public bool HasActiveVisualAudio(uint foregroundPid, string? foregroundProcName = null, DateTime? utcNow = null)
    {
        var nowUtc = utcNow ?? DateTime.UtcNow;
        Win32Native.IMMDeviceEnumerator? enumerator = null;
        Win32Native.IMMDeviceCollection? collection = null;
        try
        {
            enumerator = (Win32Native.IMMDeviceEnumerator)new Win32Native.MMDeviceEnumeratorComObject();
            int hr = enumerator.EnumAudioEndpoints(0 /* eRender */, 1 /* DEVICE_STATE_ACTIVE */, out collection);
            if (hr == 0 && collection != null && collection.GetCount(out uint devCount) == 0 && devCount > 0)
            {
                bool sawActiveMatchingSession = false;
                for (uint d = 0; d < devCount; d++)
                {
                    Win32Native.IMMDevice? device = null;
                    try
                    {
                        if (collection.Item(d, out device) != 0 || device == null) continue;
                        var result = CheckDeviceAudioSessions(device, foregroundPid, foregroundProcName);
                        if (result == AudioMatchResult.AudibleNow)
                        {
                            _lastVisualAudioDetectedUtc = nowUtc;
                            return true;
                        }
                        if (result == AudioMatchResult.ActiveSilent)
                        {
                            sawActiveMatchingSession = true;
                        }
                    }
                    finally
                    {
                        if (device != null) Marshal.FinalReleaseComObject(device);
                    }
                }

                // Bridge short dialogue pauses (<=20s) while video session remains Active (state == 1)
                if (sawActiveMatchingSession && (nowUtc - _lastVisualAudioDetectedUtc).TotalSeconds <= 20.0)
                {
                    return true;
                }
                return false;
            }

            // Fallback to single default endpoint if enumeration fails
            Win32Native.IMMDevice? fallbackDev = null;
            try
            {
                if (enumerator.GetDefaultAudioEndpoint(0, 1, out fallbackDev) == 0 && fallbackDev != null)
                {
                    var result = CheckDeviceAudioSessions(fallbackDev, foregroundPid, foregroundProcName);
                    if (result == AudioMatchResult.AudibleNow)
                    {
                        _lastVisualAudioDetectedUtc = nowUtc;
                        return true;
                    }
                    if (result == AudioMatchResult.ActiveSilent && (nowUtc - _lastVisualAudioDetectedUtc).TotalSeconds <= 20.0)
                    {
                        return true;
                    }
                }
            }
            finally
            {
                if (fallbackDev != null) Marshal.FinalReleaseComObject(fallbackDev);
            }

            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (collection != null) Marshal.FinalReleaseComObject(collection);
            if (enumerator != null) Marshal.FinalReleaseComObject(enumerator);
        }
    }

    private enum AudioMatchResult { None, ActiveSilent, AudibleNow }

    private AudioMatchResult CheckDeviceAudioSessions(Win32Native.IMMDevice device, uint foregroundPid, string? foregroundProcName)
    {
        object? managerObj = null;
        Win32Native.IAudioSessionEnumerator? sessionEnum = null;
        bool sawActiveSilent = false;
        try
        {
            Guid iidManager2 = typeof(Win32Native.IAudioSessionManager2).GUID;
            int hr = device.Activate(ref iidManager2, 23 /* CLSCTX_ALL */, IntPtr.Zero, out managerObj);
            if (hr != 0 || managerObj is not Win32Native.IAudioSessionManager2 manager) return AudioMatchResult.None;

            hr = manager.GetSessionEnumerator(out sessionEnum);
            if (hr != 0 || sessionEnum == null) return AudioMatchResult.None;

            if (sessionEnum.GetCount(out int count) != 0 || count <= 0) return AudioMatchResult.None;

            for (int i = 0; i < count; i++)
            {
                Win32Native.IAudioSessionControl2? ctrl = null;
                try
                {
                    if (sessionEnum.GetSession(i, out ctrl) != 0 || ctrl == null) continue;
                    if (ctrl.GetState(out int state) != 0 || state != 1 /* Active */) continue;
                    if (ctrl.IsSystemSoundsSession() == 0 /* S_OK = system sounds */) continue;

                    if (ctrl.GetProcessId(out uint pid) != 0 || pid == 0) continue;
                    string? procName = QueryProcessNameByPid(pid, _pathBuffer);

                    if (!AudioSessionPolicy.ShouldTreatAsWatching(pid, procName, foregroundPid, foregroundProcName, _ignoredMusicProcessSet, _meetingProcessSet, VideoPlayerProcesses))
                    {
                        continue;
                    }

                    bool hasPeak = true;
                    if (ctrl is Win32Native.IAudioMeterInformation meter)
                    {
                        if (meter.GetPeakValue(out float peak) == 0 && peak <= 0.00005f)
                        {
                            hasPeak = false;
                        }
                    }

                    if (hasPeak)
                    {
                        return AudioMatchResult.AudibleNow;
                    }
                    sawActiveSilent = true;
                }
                finally
                {
                    if (ctrl != null) Marshal.FinalReleaseComObject(ctrl);
                }
            }

            return sawActiveSilent ? AudioMatchResult.ActiveSilent : AudioMatchResult.None;
        }
        finally
        {
            if (sessionEnum != null) Marshal.FinalReleaseComObject(sessionEnum);
            if (managerObj != null) Marshal.FinalReleaseComObject(managerObj);
        }
    }

    /// <summary>
    /// Diagnostic helper enumerating non-system Core Audio sessions across active render endpoints
    /// to verify PreserveSig COM interop and per-process matching during --diag-dir runs.
    /// </summary>
    public string DescribeAudioSessionsForDiag()
    {
        var entries = new List<string>();
        Win32Native.IMMDeviceEnumerator? enumerator = null;
        Win32Native.IMMDeviceCollection? collection = null;
        try
        {
            enumerator = (Win32Native.IMMDeviceEnumerator)new Win32Native.MMDeviceEnumeratorComObject();
            if (enumerator.EnumAudioEndpoints(0, 1, out collection) == 0 && collection != null &&
                collection.GetCount(out uint devCount) == 0)
            {
                for (uint d = 0; d < devCount; d++)
                {
                    Win32Native.IMMDevice? dev = null;
                    object? mgrObj = null;
                    Win32Native.IAudioSessionEnumerator? sEnum = null;
                    try
                    {
                        if (collection.Item(d, out dev) != 0 || dev == null) continue;
                        Guid iidMgr = typeof(Win32Native.IAudioSessionManager2).GUID;
                        if (dev.Activate(ref iidMgr, 23, IntPtr.Zero, out mgrObj) != 0 || mgrObj is not Win32Native.IAudioSessionManager2 mgr) continue;
                        if (mgr.GetSessionEnumerator(out sEnum) != 0 || sEnum == null) continue;
                        if (sEnum.GetCount(out int cnt) != 0) continue;
                        for (int i = 0; i < cnt; i++)
                        {
                            Win32Native.IAudioSessionControl2? ctrl = null;
                            try
                            {
                                if (sEnum.GetSession(i, out ctrl) != 0 || ctrl == null) continue;
                                int isSys = ctrl.IsSystemSoundsSession();
                                if (isSys == 0) continue;
                                ctrl.GetState(out int st);
                                ctrl.GetProcessId(out uint pid);
                                string proc = QueryProcessNameByPid(pid, _pathBuffer) ?? "?";
                                float peak = -1f;
                                if (ctrl is Win32Native.IAudioMeterInformation meter) meter.GetPeakValue(out peak);
                                entries.Add($"{proc}(pid={pid},st={st},sys={isSys},pk={peak:0.0000})");
                            }
                            finally
                            {
                                if (ctrl != null) Marshal.FinalReleaseComObject(ctrl);
                            }
                        }
                    }
                    finally
                    {
                        if (sEnum != null) Marshal.FinalReleaseComObject(sEnum);
                        if (mgrObj != null) Marshal.FinalReleaseComObject(mgrObj);
                        if (dev != null) Marshal.FinalReleaseComObject(dev);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            return $"ERR:{ex.Message}";
        }
        finally
        {
            if (collection != null) Marshal.FinalReleaseComObject(collection);
            if (enumerator != null) Marshal.FinalReleaseComObject(enumerator);
        }

        return entries.Count == 0 ? "none" : string.Join(", ", entries);
    }

    public static bool ShouldTreatAudioSessionAsWatching(
        uint sessionPid,
        string? sessionProcName,
        uint foregroundPid,
        string? foregroundProcName,
        IReadOnlySet<string> ignoredMusicProcesses,
        IReadOnlySet<string> meetingProcesses)
        => AudioSessionPolicy.ShouldTreatAsWatching(
            sessionPid, sessionProcName, foregroundPid, foregroundProcName,
            ignoredMusicProcesses, meetingProcesses, VideoPlayerProcesses);

    private bool IsMeetingInProgress(string? fgProcName, bool audioPlaying, DateTime nowUtc)
    {
        if (!string.IsNullOrEmpty(fgProcName) && _meetingProcessSet.Contains(fgProcName))
        {
            return true;
        }

        if (!audioPlaying)
        {
            return false;
        }

        // Single-pass Toolhelp32 snapshot at most once every 30 seconds when idle + audio playing
        if ((nowUtc - _lastBgMeetingCheckUtc).TotalSeconds >= 30.0)
        {
            _cachedBgMeetingRunning = HasBackgroundMeetingProcess();
            _lastBgMeetingCheckUtc = nowUtc;
        }

        return _cachedBgMeetingRunning;
    }

    private bool HasBackgroundMeetingProcess()
    {
        IntPtr snap = Win32Native.CreateToolhelp32Snapshot(Win32Native.TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1))
        {
            return false;
        }
        try
        {
            var entry = new Win32Native.PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<Win32Native.PROCESSENTRY32W>() };
            if (!Win32Native.Process32FirstW(snap, ref entry)) return false;

            do
            {
                string exe = entry.szExeFile;
                if (string.IsNullOrEmpty(exe)) continue;
                string name = exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? exe[..^4]
                    : exe;
                if (_meetingProcessSet.Contains(name) && !AlwaysRunningImApps.Contains(name))
                {
                    return true;
                }
            } while (Win32Native.Process32NextW(snap, ref entry));
        }
        catch
        {
            // Ignore transient snapshot errors
        }
        finally
        {
            Win32Native.CloseHandle(snap);
        }
        return false;
    }

    private string? QueryForegroundProcessName(IntPtr hWnd, out uint pid)
    {
        pid = 0;
        if (hWnd == IntPtr.Zero) return null;
        Win32Native.GetWindowThreadProcessId(hWnd, out pid);
        return QueryProcessNameByPid(pid, _pathBuffer);
    }

    private static string? QueryProcessNameByPid(uint pid, StringBuilder buffer)
    {
        if (pid == 0) return null;
        IntPtr hProc = Win32Native.OpenProcess(Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero) return null;
        try
        {
            buffer.Clear();
            int len = buffer.Capacity;
            if (Win32Native.QueryFullProcessImageName(hProc, 0, buffer, ref len) && len > 0)
            {
                return Path.GetFileNameWithoutExtension(buffer.ToString(0, len));
            }
            return null;
        }
        finally
        {
            Win32Native.CloseHandle(hProc);
        }
    }

    private static bool IsWindowFullscreen(IntPtr hWnd, string? procName)
    {
        if (hWnd == IntPtr.Zero || hWnd == Win32Native.GetDesktopWindow() || hWnd == Win32Native.GetShellWindow())
        {
            return false;
        }
        if (!string.IsNullOrEmpty(procName) && ShellExcludedProcesses.Contains(procName))
        {
            return false;
        }

        if (!Win32Native.GetWindowRect(hWnd, out var wndRect))
        {
            return false;
        }

        IntPtr hMon = Win32Native.MonitorFromWindow(hWnd, Win32Native.MONITOR_DEFAULTTONEAREST);
        var mi = new Win32Native.MONITORINFO { cbSize = Marshal.SizeOf<Win32Native.MONITORINFO>() };
        if (!Win32Native.GetMonitorInfo(hMon, ref mi))
        {
            return false;
        }

        return wndRect.Left <= mi.rcMonitor.Left &&
               wndRect.Top <= mi.rcMonitor.Top &&
               wndRect.Right >= mi.rcMonitor.Right &&
               wndRect.Bottom >= mi.rcMonitor.Bottom;
    }

    private static ActivityCategory ClassifyProcess(string? procName)
    {
        if (string.IsNullOrWhiteSpace(procName)) return ActivityCategory.Unknown;
        if (CodingProcesses.Contains(procName)) return ActivityCategory.Coding;
        if (BrowserAndDocsProcesses.Contains(procName)) return ActivityCategory.BrowserAndDocs;
        if (MeetingAndMediaProcesses.Contains(procName)) return ActivityCategory.MeetingAndMedia;
        if (CommunicationProcesses.Contains(procName)) return ActivityCategory.Communication;
        return ActivityCategory.Other;
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock || e.Reason == SessionSwitchReason.ConsoleDisconnect)
        {
            _isSessionLocked = true;
        }
        else if (e.Reason == SessionSwitchReason.SessionUnlock || e.Reason == SessionSwitchReason.ConsoleConnect)
        {
            _isSessionLocked = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
    }
}
