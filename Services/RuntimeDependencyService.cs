using System.Diagnostics;
using System.IO;
using System.Text;

namespace DenoVideoPlayer.Services;

/// <summary>
/// First-run preparation for external runtime tools that are intentionally not
/// redistributed in the public installer package.
/// </summary>
public static class RuntimeDependencyService
{
    public sealed record EnsureResult(
        bool Success,
        string? Error = null,
        LocalizedText? LocalizedError = null)
    {
        public object? ErrorDetail =>
            LocalizedError is not null ? LocalizedError : Error;
    }

    public static Task<EnsureResult> EnsureMpvAsync(CancellationToken ct = default)
        => EnsureMpvAsync(null, ct);

    public static async Task<EnsureResult> EnsureMpvAsync(Action<string>? outputLine, CancellationToken ct = default)
    {
        await Task.Run(PreserveExistingMpvCache).ConfigureAwait(false);
        return await RunFetcherAsync(
            "mpv",
            Path.Combine(AppContext.BaseDirectory, "tools", "fetch-mpv.ps1"),
            RuntimePaths.MpvDirectory,
            RuntimePaths.MpvExe,
            "--version",
            // DENO 빌드 다운로드(최대 5분)가 실패해도 일반 빌드로 대신 받을 시간이 남게 한다.
            TimeSpan.FromMinutes(15),
            ct,
            outputLine).ConfigureAwait(false);
    }

    /// <summary>
    /// 지금 쓰는 mpv에 탐색 페이드가 없을 때 Deno mpv 빌드를 staging 폴더에 받아 둔다.
    /// 다른 빌드로 대신 받으면 다음 실행에도 또 받게 되므로 Deno 빌드만 받는다.
    /// </summary>
    public static Task<EnsureResult> StageMpvUpgradeAsync(CancellationToken ct = default)
        => StageMpvUpgradeAsync(
            Path.Combine(AppContext.BaseDirectory, "tools", "fetch-mpv.ps1"),
            RuntimePaths.MpvStagingDirectory,
            ct);

    internal static Task<EnsureResult> StageMpvUpgradeAsync(string scriptPath, string stagingDir, CancellationToken ct)
    {
        var stagedExe = Path.Combine(stagingDir, "mpv.exe");
        // fetch 스크립트는 SHA-256과 version 확인을 마친 뒤에만 mpv.exe를 둔다. 이미 있으면 다음 시작 때 옮길 것이다.
        if (RuntimeExecutableValidator.HasPlausiblePortableExecutableHeader(stagedExe))
            return Task.FromResult(new EnsureResult(true));
        return RunFetcherAsync(
            "mpv-upgrade",
            scriptPath,
            stagingDir,
            stagedExe,
            "--version",
            TimeSpan.FromMinutes(15),
            ct,
            extraArguments: ["-DenoBuildOnly"]);
    }

    /// <summary>
    /// mpv를 시작하기 전에, 받는 중인 staging이 없을 때 호출한다. 받아 둔 mpv가 있으면 runtime으로 옮기고,
    /// 앱이 닫히며 중간에 끊긴 받기의 작업 파일을 지운다.
    /// </summary>
    public static bool ApplyStagedMpv()
        => ApplyStagedMpv(RuntimePaths.MpvStagingDirectory, RuntimePaths.MpvDirectory);

    internal static bool ApplyStagedMpv(string stagingDir, string mpvDir)
    {
        TryDeleteDirectory(Path.Combine(mpvDir, ".fetch-work"));
        if (!File.Exists(Path.Combine(stagingDir, "mpv.exe")))
        {
            TryDeleteDirectory(stagingDir);
            return false;
        }
        return ApplyStagedRuntime(stagingDir, mpvDir, "mpv.exe", "--version");
    }

    internal static bool ApplyStagedRuntime(
        string stagingDir, string destinationDir, string exeName, string versionArgument,
        int versionTimeoutMs = RuntimeExecutableValidator.DefaultTimeoutMs)
    {
        var stagedExe = Path.Combine(stagingDir, exeName);
        if (!File.Exists(stagedExe)) return false;

        if (!RuntimeExecutableValidator.IsUsable(stagedExe, versionArgument, out var timedOut, versionTimeoutMs))
        {
            // 첫 실행이 바이러스 검사로 늦어진 것뿐일 수 있다. 확인이 끝나지 않았으면 지우지 않고 다음 시작 때 다시 본다.
            if (timedOut)
            {
                AppLog.Warn($"Staged runtime version check timed out, kept for the next start: {stagedExe}");
                return false;
            }
            AppLog.Warn($"Staged runtime is not usable and was discarded: {stagedExe}");
            TryDeleteDirectory(stagingDir);
            return false;
        }

        try
        {
            InstallRuntimeFiles(stagingDir, destinationDir, exeName);
            var destinationExe = Path.Combine(destinationDir, exeName);
            RuntimeExecutableValidator.Invalidate(destinationExe);
            AppLog.Info($"Staged runtime applied: {stagingDir} -> {destinationDir}");
        }
        catch (Exception ex)
        {
            // 남은 mpv가 파일을 쥐고 있으면 실패한다. 받아 둔 빌드는 다음 시작 때 다시 옮긴다.
            AppLog.Warn($"Staged runtime apply failed, kept for the next start: {ex.Message}");
            return false;
        }

        TryDeleteDirectory(stagingDir);
        return true;
    }

    public static Task<EnsureResult> EnsureFfmpegAsync(CancellationToken ct = default)
        => EnsureFfmpegAsync(null, ct);

    public static async Task<EnsureResult> EnsureFfmpegAsync(
        Action<string>? outputLine,
        CancellationToken ct = default)
    {
        await Task.Run(PreserveExistingFfmpegCache).ConfigureAwait(false);
        return await RunFetcherAsync(
            "ffmpeg",
            Path.Combine(AppContext.BaseDirectory, "tools", "fetch-ffmpeg.ps1"),
            RuntimePaths.FfmpegDirectory,
            RuntimePaths.FfmpegExe,
            "-version",
            TimeSpan.FromMinutes(8),
            ct,
            outputLine).ConfigureAwait(false);
    }

    public static void PreserveExistingRuntimeCache()
    {
        PreserveExistingMpvCache();
        PreserveExistingFfmpegCache();
    }

    public static void PreserveExistingMpvCache()
        => PromoteRuntimeDirectory("mpv", "mpv.exe", RuntimePaths.MpvDirectory);

    public static void PreserveExistingFfmpegCache()
        => PromoteRuntimeDirectory("ffmpeg", "ffmpeg.exe", RuntimePaths.FfmpegDirectory);

    internal static async Task<EnsureResult> RunFetcherAsync(
        string name, string scriptPath, string destinationDir,
        string expectedExecutable, string versionArgument,
        TimeSpan timeout, CancellationToken ct,
        Action<string>? outputLine = null,
        IReadOnlyList<string>? extraArguments = null)
    {
        if (!File.Exists(scriptPath))
            return LocalizedFailure("RuntimeScriptMissing", name, scriptPath);

        var psi = new ProcessStartInfo
        {
            FileName = ResolvePowerShell(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        // PowerShell 7에서 켠 앱은 PowerShell 7 모듈 경로를 물려받는다. Windows PowerShell이 그 경로의
        // Microsoft.PowerShell.Utility를 먼저 고르면 Get-FileHash를 쓸 수 없으므로 자기 기본 경로를 쓰게 한다.
        psi.Environment.Remove("PSModulePath");
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);
        psi.ArgumentList.Add("-Dest");
        psi.ArgumentList.Add(destinationDir);
        foreach (var argument in extraArguments ?? [])
            psi.ArgumentList.Add(argument);
        if (await Task.Run(() => RuntimeExecutableValidator.IsUsable(expectedExecutable, versionArgument))
                .ConfigureAwait(false))
            psi.ArgumentList.Add("-SkipIfExists");

        AppLog.Info($"Runtime prepare: {name} via {scriptPath} -> {destinationDir}");

        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var output = new StringBuilder();
        var error = new StringBuilder();
        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            output.AppendLine(e.Data);
            try { outputLine?.Invoke(e.Data); }
            catch (Exception ex) { AppLog.Warn($"Runtime status callback failed: {ex.Message}"); }
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            error.AppendLine(e.Data);
            try { outputLine?.Invoke(e.Data); }
            catch (Exception ex) { AppLog.Warn($"Runtime status callback failed: {ex.Message}"); }
        };

        try
        {
            if (!proc.Start())
                return LocalizedFailure("RuntimePrepareProcessStartFailed", name);

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            // 비동기 stdout/stderr 이벤트가 모두 전달될 때까지 한 번 더 동기화한다.
            proc.WaitForExit();

            if (proc.ExitCode == 0)
            {
                RuntimeExecutableValidator.Invalidate(expectedExecutable);
                if (!RuntimeExecutableValidator.IsUsable(expectedExecutable, versionArgument))
                {
                    AppLog.Warn($"Runtime prepare produced invalid executable: {expectedExecutable}");
                    return LocalizedFailure("RuntimeExecutableValidationFailed", name);
                }
                AppLog.Info($"Runtime prepare ok: {name}");
                return new EnsureResult(true);
            }

            var details = TailLines(error.Length > 0 ? error.ToString() : output.ToString(), 8);
            AppLog.Warn($"Runtime prepare failed: {name} exit={proc.ExitCode}\n{details}");
            return LocalizedFailure("RuntimePrepareDetailFailed", name, details);
        }
        catch (OperationCanceledException)
        {
            TryKill(proc);
            // 강제로 끝낸 스크립트는 받던 압축 파일을 스스로 지우지 못한다.
            TryDeleteDirectory(Path.Combine(destinationDir, ".fetch-work"));
            if (ct.IsCancellationRequested)
            {
                AppLog.Info($"Runtime prepare canceled: {name}");
                return LocalizedFailure("RuntimePrepareCanceled", name);
            }

            AppLog.Warn($"Runtime prepare timeout: {name}");
            return LocalizedFailure("RuntimePrepareTimeout", name);
        }
        catch (Exception ex)
        {
            TryKill(proc);
            AppLog.Error($"Runtime prepare crashed: {name}", ex);
            return new EnsureResult(false, ex.Message);
        }
    }

    private static EnsureResult LocalizedFailure(
        string key,
        params object?[] args)
    {
        var detail = new LocalizedText(key, args);
        return new EnsureResult(
            Success: false,
            Error: detail.ToString(),
            LocalizedError: detail);
    }

    private static string ResolvePowerShell()
    {
        var systemRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var ps = Path.Combine(systemRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        return File.Exists(ps) ? ps : "powershell.exe";
    }

    private static void PromoteRuntimeDirectory(string name, string exeName, string destinationDir)
    {
        var versionArgument = string.Equals(name, "mpv", StringComparison.OrdinalIgnoreCase)
            ? "--version"
            : "-version";
        var destinationExe = Path.Combine(destinationDir, exeName);
        // 정상 실행 hot path에서는 별도 --version process를 만들지 않는다. staged download와
        // legacy source promotion은 아래/RunFetcherAsync에서 계속 정밀 실행 검증한다.
        if (RuntimeExecutableValidator.HasPlausiblePortableExecutableHeader(destinationExe)) return;

        foreach (var sourceDir in RuntimeDirectoryCandidates(name))
        {
            if (!Directory.Exists(sourceDir)) continue;
            var sourceExe = Path.Combine(sourceDir, exeName);
            if (!RuntimeExecutableValidator.IsUsable(sourceExe, versionArgument)) continue;

            try
            {
                InstallRuntimeFiles(sourceDir, destinationDir, exeName);
                RuntimeExecutableValidator.Invalidate(destinationExe);
                if (!RuntimeExecutableValidator.IsUsable(destinationExe, versionArgument))
                    throw new InvalidDataException($"Promoted {name} executable failed validation.");

                AppLog.Info($"Runtime cache promoted: {name} {sourceDir} -> {destinationDir}");
                return;
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Runtime cache promote failed: {name} {sourceDir} -> {destinationDir}: {ex.Message}");
            }
        }
    }

    private static void InstallRuntimeFiles(string sourceDir, string destinationDir, string exeName)
    {
        Directory.CreateDirectory(destinationDir);
        var files = Directory.EnumerateFiles(sourceDir, "*", SearchOption.TopDirectoryOnly).ToList();
        // "."으로 시작하는 파일은 중간에 끊긴 복사의 임시 파일이다(fetch 스크립트와 AtomicCopy가 쓰는 이름).
        foreach (var file in files.Where(file =>
                     !Path.GetFileName(file).StartsWith('.') &&
                     !string.Equals(Path.GetFileName(file), exeName, StringComparison.OrdinalIgnoreCase)))
        {
            AtomicCopy(file, Path.Combine(destinationDir, Path.GetFileName(file)));
        }
        // exe를 마지막에 교체한다. exe 존재가 runtime ready marker 역할을 하기 때문.
        AtomicCopy(Path.Combine(sourceDir, exeName), Path.Combine(destinationDir, exeName));
    }

    private static void TryDeleteDirectory(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
        catch (Exception ex) { AppLog.Warn($"Could not remove {directory}: {ex.Message}"); }
    }

    private static void AtomicCopy(string source, string destination)
    {
        var directory = Path.GetDirectoryName(destination)
            ?? throw new InvalidOperationException("Runtime destination directory is missing.");
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".{Path.GetFileName(destination)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(source, temp, overwrite: false);
            if (File.Exists(destination))
                File.Replace(temp, destination, destinationBackupFileName: null, ignoreMetadataErrors: true);
            else
                File.Move(temp, destination);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private static IEnumerable<string> RuntimeDirectoryCandidates(string name)
    {
        // Legacy promotion is intentionally limited to the currently running app body.
        // Ancestor probing can cross the app trust boundary and execute an unrelated PE.
        var bundled = Path.GetFullPath(
            string.Equals(name, "mpv", StringComparison.OrdinalIgnoreCase)
                ? RuntimePaths.LegacyBundledMpvDirectory
                : RuntimePaths.LegacyBundledFfmpegDirectory);
        var destination = Path.GetFullPath(Path.Combine(RuntimePaths.RuntimeRoot, name));
        if (!string.Equals(bundled, destination, StringComparison.OrdinalIgnoreCase))
            yield return bundled;
    }

    private static void TryKill(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(1500);
            }
        }
        catch { }
    }

    private static string TailLines(string value, int count)
    {
        var lines = value.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var start = Math.Max(0, lines.Length - count);
        return string.Join('\n', lines[start..]).Trim();
    }
}
