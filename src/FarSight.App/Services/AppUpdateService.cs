using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using FarSight.Core.Engine;

namespace FarSight.App.Services;

public sealed record UpdateReleaseInfo(
    string TagName,
    string Title,
    string Summary,
    string HtmlUrl,
    string? AssetDownloadUrl,
    long AssetSizeBytes);

public enum UpdateCheckStatus
{
    Idle,
    Checking,
    UpToDate,
    UpdateAvailable,
    Downloading,
    ReadyToRestart,
    Error
}

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    string Message,
    UpdateReleaseInfo? Release = null);

/// <summary>
/// Lightweight zero-dependency GitHub Releases checker &amp; atomic single-file self-updater.
/// Never polls in a loop: runs at most once every 24h after startup (when enabled) or on explicit user click.
/// </summary>
public sealed class AppUpdateService
{
    public const string RepoOwner = "lkangle";
    public const string RepoName = "FarSight";
    public const string RepoUrl = "https://github.com/lkangle/FarSight";
    public const string ReleasesUrl = "https://github.com/lkangle/FarSight/releases/latest";
    private const string LatestReleaseApiUrl = "https://api.github.com/repos/lkangle/FarSight/releases/latest";

    private static readonly HttpClient SharedHttp = CreateHttpClient();

    private readonly object _sync = new();
    private UpdateCheckResult _latestResult;

    public AppUpdateService()
    {
        _latestResult = new UpdateCheckResult(UpdateCheckStatus.Idle, $"当前版本 {CurrentVersionLabel}");
    }

    public static string CurrentVersionRaw
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            if (v == null) return "0.0.6";
            return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
        }
    }

    public static string CurrentVersionLabel => $"v{CurrentVersionRaw}";

    public UpdateCheckResult LatestResult
    {
        get { lock (_sync) return _latestResult; }
        private set
        {
            lock (_sync) _latestResult = value;
            StateChanged?.Invoke(value);
        }
    }

    public bool HasAvailableUpdate => LatestResult.Status == UpdateCheckStatus.UpdateAvailable && LatestResult.Release != null;

    public event Action<UpdateCheckResult>? StateChanged;

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"FarSight/{CurrentVersionRaw}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    /// <summary>
    /// Cleans up leftover .bak / .new / temp updater scripts from a previous successful self-update.
    /// </summary>
    public static void CleanupPreviousUpdateArtifacts()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                TryDeleteFile(exePath + ".bak");
                TryDeleteFile(exePath + ".new");
            }

            string tempDir = Path.GetTempPath();
            foreach (string script in Directory.GetFiles(tempDir, "FarSight_update_*.cmd"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(script) < DateTime.UtcNow.AddMinutes(-2))
                    {
                        File.Delete(script);
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        LatestResult = new UpdateCheckResult(UpdateCheckStatus.Checking, "正在连接 GitHub 检查最新版本…");

        try
        {
            UpdateReleaseInfo? release = null;
            int? apiStatusCode = null;

            // Primary: GitHub Releases JSON API (gives rich release notes & exact asset byte size)
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
                using var resp = await SharedHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                apiStatusCode = (int)resp.StatusCode;
                if (resp.IsSuccessStatusCode)
                {
                    await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                    var root = doc.RootElement;

                    string tag = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? "") : "";
                    string title = root.TryGetProperty("name", out var nameEl) ? (nameEl.GetString() ?? tag) : tag;
                    string body = root.TryGetProperty("body", out var bodyEl) ? (bodyEl.GetString() ?? "") : "";
                    string htmlUrl = root.TryGetProperty("html_url", out var urlEl) ? (urlEl.GetString() ?? ReleasesUrl) : ReleasesUrl;

                    string? assetUrl = null;
                    long assetSize = 0;
                    if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var asset in assetsEl.EnumerateArray())
                        {
                            string assetName = asset.TryGetProperty("name", out var an) ? (an.GetString() ?? "") : "";
                            if (assetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                            {
                                assetUrl = asset.TryGetProperty("browser_download_url", out var du) ? du.GetString() : null;
                                assetSize = asset.TryGetProperty("size", out var sz) && sz.TryGetInt64(out long s) ? s : 0;
                                break;
                            }
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(tag))
                    {
                        release = new UpdateReleaseInfo(
                            TagName: tag,
                            Title: string.IsNullOrWhiteSpace(title) ? tag : title,
                            Summary: VersionComparer.SummarizeReleaseNotes(body),
                            HtmlUrl: htmlUrl,
                            AssetDownloadUrl: assetUrl ?? $"https://github.com/{RepoOwner}/{RepoName}/releases/download/{tag}/FarSight.exe",
                            AssetSizeBytes: assetSize);
                    }
                }
            }
            catch when (!ct.IsCancellationRequested)
            {
                // Fall through to zero-rate-limit web redirect check
            }

            // Fallback (zero API rate limit on shared VPN/NAT IPs): resolve HTTP 302 redirect on /releases/latest
            if (release == null)
            {
                release = await ResolveLatestViaWebRedirectAsync(ct).ConfigureAwait(false);
            }

            if (release == null)
            {
                string detail = apiStatusCode.HasValue ? $"HTTP {apiStatusCode.Value}" : "网络受限";
                var err = new UpdateCheckResult(UpdateCheckStatus.Error, $"检查失败（{detail}），可点击「前往 Releases」查看");
                LatestResult = err;
                return err;
            }

            if (VersionComparer.IsNewerVersion(CurrentVersionRaw, release.TagName))
            {
                var found = new UpdateCheckResult(
                    UpdateCheckStatus.UpdateAvailable,
                    $"发现新版本 {release.TagName}（当前 {CurrentVersionLabel}）",
                    release);
                LatestResult = found;
                return found;
            }

            var upToDate = new UpdateCheckResult(
                UpdateCheckStatus.UpToDate,
                $"已是最新版本（{CurrentVersionLabel}）",
                release);
            LatestResult = upToDate;
            return upToDate;
        }
        catch (TaskCanceledException)
        {
            var timeout = new UpdateCheckResult(UpdateCheckStatus.Error, "连接 GitHub 超时，可点击「前往 Releases」手动查看");
            LatestResult = timeout;
            return timeout;
        }
        catch
        {
            var fail = new UpdateCheckResult(UpdateCheckStatus.Error, "无法连接 GitHub，请检查网络或点击「前往 Releases」");
            LatestResult = fail;
            return fail;
        }
    }

    private static async Task<UpdateReleaseInfo?> ResolveLatestViaWebRedirectAsync(CancellationToken ct)
    {
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"FarSight/{CurrentVersionRaw}");

            using var req = new HttpRequestMessage(HttpMethod.Head, ReleasesUrl);
            using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
            Uri? loc = resp.Headers.Location;
            if (loc == null) return null;

            string locStr = loc.IsAbsoluteUri ? loc.AbsoluteUri : new Uri(new Uri("https://github.com"), loc).AbsoluteUri;
            const string marker = "/releases/tag/";
            int idx = locStr.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return null;

            string tag = locStr[(idx + marker.Length)..].TrimEnd('/');
            int qIdx = tag.IndexOfAny(new[] { '?', '#' });
            if (qIdx >= 0) tag = tag[..qIdx];
            if (!VersionComparer.TryParseNormalized(tag, out _)) return null;

            return new UpdateReleaseInfo(
                TagName: tag,
                Title: tag,
                Summary: $"已检测到 GitHub Releases 最新版本 {tag}，支持一键下载并原地替换重启。",
                HtmlUrl: locStr,
                AssetDownloadUrl: $"https://github.com/{RepoOwner}/{RepoName}/releases/download/{tag}/FarSight.exe",
                AssetSizeBytes: 0);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Streams the new portable single-file FarSight.exe to a sibling .new file, validates size &amp; PE header,
    /// and returns the staged file path ready for atomic swap + restart.
    /// </summary>
    public async Task<(bool Ok, string? StagedPath, string ErrorMessage)> DownloadUpdateAsync(
        UpdateReleaseInfo release,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(release.AssetDownloadUrl))
        {
            return (false, null, "该版本未附带可执行文件，请前往 Releases 页面查看");
        }

        string? currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !currentExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return (false, null, "无法定位当前程序路径，请前往 Releases 手动更新");
        }

        string exeDir = Path.GetDirectoryName(currentExe) ?? AppContext.BaseDirectory;
        string stagedPath = currentExe + ".new";

        // Verify directory is writable before starting network download
        try
        {
            string probe = Path.Combine(exeDir, ".farsight_update_probe");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
        }
        catch
        {
            return (false, null, "当前安装目录无写入权限，请前往 Releases 手动替换");
        }

        LatestResult = new UpdateCheckResult(UpdateCheckStatus.Downloading, $"正在下载 {release.TagName}…", release);

        try
        {
            using var dlClient = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            dlClient.DefaultRequestHeaders.UserAgent.ParseAdd($"FarSight/{CurrentVersionRaw}");

            using var resp = await dlClient.GetAsync(release.AssetDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (false, null, $"下载失败（HTTP {(int)resp.StatusCode}），可前往 Releases 手动下载");
            }

            long totalExpected = resp.Content.Headers.ContentLength ?? release.AssetSizeBytes;
            TryDeleteFile(stagedPath);

            byte[] headerBuf = new byte[2];
            int headerFilled = 0;
            long totalRead = 0;

            await using (var remote = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var local = new FileStream(stagedPath, FileMode.Create, FileAccess.Write, FileShare.None, 32768, useAsync: true))
            {
                byte[] buffer = new byte[32768];
                int read;
                while ((read = await remote.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    if (headerFilled < 2)
                    {
                        int need = Math.Min(2 - headerFilled, read);
                        Array.Copy(buffer, 0, headerBuf, headerFilled, need);
                        headerFilled += need;
                    }

                    await local.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    totalRead += read;

                    if (totalExpected > 0)
                    {
                        progress?.Report(Math.Clamp((double)totalRead / totalExpected, 0.0, 1.0));
                    }
                }
            }

            if (!VersionComparer.IsValidWindowsExecutable(headerBuf.AsSpan(0, headerFilled), totalRead, release.AssetSizeBytes))
            {
                TryDeleteFile(stagedPath);
                return (false, null, "下载文件校验未通过（可能被网络拦截），请前往 Releases 手动下载");
            }

            LatestResult = new UpdateCheckResult(UpdateCheckStatus.ReadyToRestart, $"已就绪，正在切换至 {release.TagName}…", release);
            return (true, stagedPath, string.Empty);
        }
        catch (TaskCanceledException)
        {
            TryDeleteFile(stagedPath);
            return (false, null, "下载超时，建议点击「前往 Releases」使用浏览器下载");
        }
        catch
        {
            TryDeleteFile(stagedPath);
            return (false, null, "下载中断，建议点击「前往 Releases」手动更新");
        }
    }

    /// <summary>
    /// Zero-script native Windows NTFS rename-in-place hot-swap:
    /// Windows NTFS permits renaming a running .exe directly to .bak, then atomically moving the
    /// validated .new binary into place and launching it with --wait-pid for clean mutex handoff.
    /// Avoids external .cmd/.bat scripts (zero console flash, zero antivirus script heuristics, instant rollback).
    /// </summary>
    public static bool LaunchAtomicSwapAndRestart(string stagedNewExePath)
    {
        string? currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(stagedNewExePath))
        {
            return false;
        }

        string bakExe = currentExe + ".bak";
        bool movedOriginal = false;
        try
        {
            TryDeleteFile(bakExe);
            File.Move(currentExe, bakExe, overwrite: true);
            movedOriginal = true;

            File.Move(stagedNewExePath, currentExe, overwrite: true);

            Process.Start(new ProcessStartInfo
            {
                FileName = currentExe,
                Arguments = $"--wait-pid={Environment.ProcessId}",
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            // Automatic rollback so FarSight.exe is never left missing
            if (movedOriginal && !File.Exists(currentExe) && File.Exists(bakExe))
            {
                try { File.Move(bakExe, currentExe, overwrite: true); } catch { }
            }
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }
}
