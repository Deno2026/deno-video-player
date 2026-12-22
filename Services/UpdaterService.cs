using System.IO;
using System.Net.Http;
using System.Text.Json;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;

namespace DenoVideoPlayer.Services;

public sealed record UpdateCheckResult(
    bool Available,
    string? NewVersion,
    UpdateInfo? Info,
    bool ReadyToApply,
    bool Portable,
    bool Failed = false);

public enum UpdateApplyResult
{
    Failed,
    ReleasePageOpened,
    RestartScheduled
}

/// <summary>
/// GitHub Releases + Velopack 기반 업데이트.
/// 설치판은 새 버전을 확인해 먼저 안내하고, 사용자가 동의하면 다운로드 후 재시작 적용한다.
/// Portable/dev 실행은 자동 적용이 불가능하므로 최신 릴리스 페이지를 연다.
/// </summary>
public static class UpdaterService
{
    public const string DefaultChannelUrl = "https://github.com/Deno2026/deno-video-player";
    private static readonly HttpClient Http = CreateHttpClient();

    public static async Task<(bool available, string? newVersion, UpdateInfo? info)> CheckAsync()
    {
        var result = await CheckAndPrepareAsync(autoDownload: false).ConfigureAwait(false);
        return (result.Available, result.NewVersion, result.Info);
    }

    public static Task<UpdateCheckResult> CheckAndPrepareAsync(
        CancellationToken ct = default,
        bool autoDownload = true)
        => CheckAndPrepareAsync(ct, autoDownload, Http, locator: null);

    internal static async Task<UpdateCheckResult> CheckAndPrepareAsync(
        CancellationToken ct, bool autoDownload, HttpClient portableHttp, IVelopackLocator? locator)
    {
        try
        {
            var (url, mgr) = CreateManager(locator);
            if (!mgr.IsInstalled)
            {
                return await CheckPortableGitHubAsync(portableHttp, url, ct).ConfigureAwait(false);
            }

            var pending = mgr.UpdatePendingRestart;
            if (pending is not null)
            {
                AppLog.Info($"Updater: prepared update {pending.Version} pending restart");
                return new UpdateCheckResult(true, pending.Version.ToString(), null, true, false);
            }

            AppLog.Info($"Updater: checking {url}");
            var info = await mgr.CheckForUpdatesAsync().ConfigureAwait(false);
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            if (info is null)
            {
                AppLog.Info("Updater: no updates");
                return new UpdateCheckResult(false, null, null, false, false);
            }

            var ver = info.TargetFullRelease.Version.ToString();
            if (!autoDownload)
            {
                AppLog.Info($"Updater: new version {ver} available");
                return new UpdateCheckResult(true, ver, info, false, false);
            }

            try
            {
                AppLog.Info($"Updater: background download {ver}...");
                var lastProgress = -1;
                await mgr.DownloadUpdatesAsync(info, progress =>
                {
                    if (progress / 10 == lastProgress / 10) return;
                    lastProgress = progress;
                    AppLog.Info($"Updater: download {progress}%");
                }, ct).ConfigureAwait(false);

                pending = mgr.UpdatePendingRestart ?? info.TargetFullRelease;
                AppLog.Info($"Updater: update {pending.Version} ready to apply");
                return new UpdateCheckResult(true, pending.Version.ToString(), info, true, false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Updater: background download failed: {ex.Message}");
                return new UpdateCheckResult(true, ver, info, false, false);
            }
        }
        // HttpClient의 자체 timeout도 OperationCanceledException이다. 요청한 취소가 아니면 실패한 확인이다.
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            AppLog.Info("Updater: cancelled");
            return new UpdateCheckResult(false, null, null, false, false);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Updater: check failed: {ex.Message}");
            return new UpdateCheckResult(false, null, null, false, false, Failed: true);
        }
    }

    /// <summary>
    /// 설치판은 업데이터를 "이 프로세스가 정상 종료할 때까지 기다렸다가 적용 후 재시작"으로 예약만 한다.
    /// 호출자가 RestartScheduled를 받으면 창을 정상적으로 닫아 상태 저장과 mpv 정리를 거쳐야 한다.
    /// </summary>
    public static async Task<UpdateApplyResult> ApplyAsync(UpdateInfo? info, Func<string[]?>? restartArguments = null)
    {
        try
        {
            var (url, mgr) = CreateManager();
            if (!mgr.IsInstalled)
            {
                OpenLatestRelease(url);
                return UpdateApplyResult.ReleasePageOpened;
            }

            var pending = mgr.UpdatePendingRestart;
            if (pending is null)
            {
                info ??= await mgr.CheckForUpdatesAsync().ConfigureAwait(false);
                if (info is null)
                {
                    AppLog.Info("Updater: no update to apply");
                    return UpdateApplyResult.Failed;
                }

                AppLog.Info($"Updater: downloading {info.TargetFullRelease.Version}...");
                var lastProgress = -1;
                await mgr.DownloadUpdatesAsync(info, progress =>
                {
                    if (progress / 10 == lastProgress / 10) return;
                    lastProgress = progress;
                    AppLog.Info($"Updater: manual download {progress}%");
                }, CancellationToken.None)
                    .ConfigureAwait(false);

                pending = mgr.UpdatePendingRestart ?? info.TargetFullRelease;
            }

            await Task.Run(RuntimeDependencyService.PreserveExistingRuntimeCache).ConfigureAwait(false);
            // 다운로드가 끝난 뒤, 창이 닫히기 직전에 열려 있는 파일을 다시 연다.
            var restartArgs = restartArguments?.Invoke();
            AppLog.Info($"Updater: applying {pending.Version} after exit, restart args={restartArgs?.Length ?? 0}");
            mgr.WaitExitThenApplyUpdates(pending, silent: false, restart: true, restartArgs);
            return UpdateApplyResult.RestartScheduled;
        }
        catch (Exception ex)
        {
            AppLog.Error("Updater.ApplyAsync", ex);
            return UpdateApplyResult.Failed;
        }
    }

    internal static string[]? RestartArguments(string? currentFile)
        => !string.IsNullOrWhiteSpace(currentFile) && File.Exists(currentFile)
            ? new[] { currentFile }
            : null;

    private static (string Url, UpdateManager Manager) CreateManager(IVelopackLocator? locator = null)
    {
        var url = Environment.GetEnvironmentVariable("DENO_PLAYER_UPDATE_URL")
                  ?? DefaultChannelUrl;
        var source = CreateUpdateSource(url);
        return (url, new UpdateManager(source, null, locator));
    }

    private static IUpdateSource CreateUpdateSource(string url)
    {
        if (TryCreateLocalFileSource(url, out var source))
        {
            return source;
        }

        return new GithubSource(url, null, prerelease: false);
    }

    private static bool TryCreateLocalFileSource(string url, out IUpdateSource source)
    {
        source = null!;
        var trimmed = Environment.ExpandEnvironmentVariables(url.Trim().Trim('"'));
        if (Directory.Exists(trimmed))
        {
            AppLog.Info($"Updater: using local feed {trimmed}");
            source = new SimpleFileSource(new DirectoryInfo(trimmed));
            return true;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && uri.IsFile
            && Directory.Exists(uri.LocalPath))
        {
            AppLog.Info($"Updater: using local feed {uri.LocalPath}");
            source = new SimpleFileSource(new DirectoryInfo(uri.LocalPath));
            return true;
        }

        return false;
    }

    private static void OpenLatestRelease(string url)
    {
        AppLog.Info("Updater: portable mode - opening release page in browser");
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = $"{url}/releases/latest",
            UseShellExecute = true
        });
    }

    private static async Task<UpdateCheckResult> CheckPortableGitHubAsync(
        HttpClient http,
        string url,
        CancellationToken ct)
    {
        if (!TryGetGitHubRepository(url, out var owner, out var repository))
        {
            AppLog.Info("Updater: portable/dev mode with non-GitHub feed - check skipped");
            return new UpdateCheckResult(false, null, null, false, true);
        }

        var apiUrl = $"https://api.github.com/repos/{owner}/{repository}/releases/latest";
        AppLog.Info($"Updater: portable check {apiUrl}");
        using var response = await http.GetAsync(apiUrl, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);
        var tag = document.RootElement.TryGetProperty("tag_name", out var tagValue)
            ? tagValue.GetString()
            : null;
        if (!TryParseReleaseVersion(tag, out var latest))
            return new UpdateCheckResult(false, null, null, false, true);

        var current = typeof(UpdaterService).Assembly.GetName().Version ?? new Version(0, 0, 0);
        if (latest <= current)
        {
            AppLog.Info($"Updater: portable is current ({current})");
            return new UpdateCheckResult(false, null, null, false, true);
        }

        AppLog.Info($"Updater: portable update {latest} available");
        return new UpdateCheckResult(true, latest.ToString(3), null, false, true);
    }

    private static bool TryGetGitHubRepository(string url, out string owner, out string repository)
    {
        owner = "";
        repository = "";
        if (!Uri.TryCreate(url.Trim().TrimEnd('/'), UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            return false;

        var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 2) return false;
        owner = segments[0];
        repository = segments[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            ? segments[1][..^4]
            : segments[1];
        return owner.Length > 0 && repository.Length > 0;
    }

    private static bool TryParseReleaseVersion(string? tag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag)) return false;
        var value = tag.Trim();
        if (value.StartsWith('v') || value.StartsWith('V')) value = value[1..];
        return Version.TryParse(value, out version!);
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DenoVideoPlayer-Updater/1.0");
        return client;
    }
}
