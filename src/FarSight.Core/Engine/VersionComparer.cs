namespace FarSight.Core.Engine;

/// <summary>
/// Pure semantic-version comparison, daily auto-check throttling, and downloaded binary validation
/// for FarSight's lightweight GitHub Releases updater.
/// </summary>
public static class VersionComparer
{
    public const long MinimumValidExeBytes = 200_000;

    /// <summary>
    /// Parses version strings such as "v0.0.6", "0.0.6.0", or "v1.2.3-beta1" into a normalized 3-part Version.
    /// </summary>
    public static bool TryParseNormalized(string? raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string s = raw.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            s = s[1..];
        }

        int dash = s.IndexOfAny(new[] { '-', '+' });
        if (dash >= 0)
        {
            s = s[..dash];
        }

        string[] parts = s.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts.Length > 4) return false;

        if (!int.TryParse(parts[0], out int major) || major < 0) return false;
        if (!int.TryParse(parts[1], out int minor) || minor < 0) return false;
        int patch = 0;
        if (parts.Length >= 3 && (!int.TryParse(parts[2], out patch) || patch < 0)) return false;

        version = new Version(major, minor, patch);
        return true;
    }

    public static bool IsNewerVersion(string? currentRaw, string? candidateRaw)
    {
        if (!TryParseNormalized(currentRaw, out var current)) return false;
        if (!TryParseNormalized(candidateRaw, out var candidate)) return false;
        return candidate > current;
    }

    public static bool ShouldRunDailyAutoCheck(
        bool autoCheckEnabled,
        DateTimeOffset? lastCheckUtc,
        DateTimeOffset nowUtc,
        TimeSpan? minInterval = null)
    {
        if (!autoCheckEnabled) return false;
        if (lastCheckUtc == null) return true;
        var interval = minInterval ?? TimeSpan.FromHours(24);
        return (nowUtc - lastCheckUtc.Value) >= interval;
    }

    /// <summary>
    /// Guards against truncated downloads or HTML error pages before replacing FarSight.exe.
    /// Checks minimum size (>= 200 KB), optional expected byte size, and Windows PE "MZ" magic bytes.
    /// </summary>
    public static bool IsValidWindowsExecutable(ReadOnlySpan<byte> headerBytes, long totalBytes, long expectedBytes = 0)
    {
        if (totalBytes < MinimumValidExeBytes) return false;
        if (expectedBytes > 0 && Math.Abs(totalBytes - expectedBytes) > 4096) return false;
        return headerBytes.Length >= 2 && headerBytes[0] == (byte)'M' && headerBytes[1] == (byte)'Z';
    }

    /// <summary>
    /// Extracts a concise plain-text summary (first 3 meaningful lines) from Markdown release notes.
    /// </summary>
    public static string SummarizeReleaseNotes(string? markdown, int maxLines = 3, int maxChars = 160)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "包含性能优化与体验改进";

        var lines = new List<string>();
        foreach (string rawLine in markdown.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.StartsWith("#") || line.StartsWith("---") || line.Contains("SHA256", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            line = line.TrimStart('-', '*', '•', ' ');
            line = line.Replace("**", "").Replace("`", "");
            if (string.IsNullOrWhiteSpace(line)) continue;
            lines.Add(line);
            if (lines.Count >= maxLines) break;
        }

        if (lines.Count == 0) return "包含性能优化与体验改进";
        string joined = string.Join("；", lines);
        return joined.Length > maxChars ? joined[..maxChars] + "…" : joined;
    }
}
