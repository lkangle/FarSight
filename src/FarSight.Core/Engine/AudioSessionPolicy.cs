namespace FarSight.Core.Engine;

/// <summary>
/// Pure process-level policy for deciding whether an active Core Audio session indicates
/// the user is actively watching/in a meeting vs listening to background music while away.
/// </summary>
public static class AudioSessionPolicy
{
    public static bool ShouldTreatAsWatching(
        uint sessionPid,
        string? sessionProcName,
        uint foregroundPid,
        string? foregroundProcName,
        IReadOnlySet<string> ignoredMusicProcesses,
        IReadOnlySet<string> meetingProcesses,
        IReadOnlySet<string> videoPlayerProcesses)
    {
        if (!string.IsNullOrEmpty(sessionProcName) && ignoredMusicProcesses.Contains(sessionProcName))
        {
            return false;
        }

        // Foreground match by PID OR process name (handles Chromium/Electron multi-process AudioService
        // such as ego.exe / chrome.exe / msedge.exe where audio runs in a utility subprocess PID)
        bool isForeground = (foregroundPid != 0 && sessionPid == foregroundPid) ||
                            (!string.IsNullOrEmpty(sessionProcName) &&
                             !string.IsNullOrEmpty(foregroundProcName) &&
                             sessionProcName.Equals(foregroundProcName, StringComparison.OrdinalIgnoreCase));

        bool isMeetingOrVideo = !string.IsNullOrEmpty(sessionProcName) &&
                                (meetingProcesses.Contains(sessionProcName) || videoPlayerProcesses.Contains(sessionProcName));

        return isForeground || isMeetingOrVideo;
    }
}
