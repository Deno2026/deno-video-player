using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;

namespace DenoVideoPlayer.Services;

/// <summary>
/// 외부 runtime의 단순 존재 여부가 아니라 최소 PE 형식과 실제 version 실행을 확인한다.
/// 파일 메타데이터가 같을 때만 결과를 재사용해 정상 실행마다 프로세스를 반복 생성하지 않는다.
/// </summary>
public static class RuntimeExecutableValidator
{
    private sealed record CacheEntry(long Length, DateTime LastWriteUtc, bool Usable);

    private enum Probe { Usable, Unusable, TimedOut }

    // 내려받은 직후나 부팅 직후 큰 실행 파일의 첫 실행은 바이러스 검사로 수 초 걸릴 수 있다.
    internal const int DefaultTimeoutMs = 15000;

    private static readonly ConcurrentDictionary<string, CacheEntry> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    public static bool IsUsable(string path, string versionArgument, int timeoutMs = DefaultTimeoutMs)
        => IsUsable(path, versionArgument, out _, timeoutMs);

    /// <param name="timedOut">false를 돌려줄 때, 망가진 파일이 아니라 version 실행이 시간 안에 끝나지 않았는지.</param>
    public static bool IsUsable(string path, string versionArgument, out bool timedOut, int timeoutMs = DefaultTimeoutMs)
    {
        timedOut = false;
        if (!HasPlausiblePortableExecutableHeader(path, out var info)) return false;

        var fullPath = Path.GetFullPath(path);
        if (Cache.TryGetValue(fullPath, out var cached) &&
            cached.Length == info.Length && cached.LastWriteUtc == info.LastWriteTimeUtc)
            return cached.Usable;

        var probe = TryRunVersion(fullPath, versionArgument, timeoutMs);
        timedOut = probe == Probe.TimedOut;
        // 시간 초과는 파일 상태를 말해 주지 않는다. 기억하면 이번 실행 내내 runtime이 막힌다.
        if (probe != Probe.TimedOut)
            Cache[fullPath] = new CacheEntry(info.Length, info.LastWriteTimeUtc, probe == Probe.Usable);
        return probe == Probe.Usable;
    }

    public static bool HasPlausiblePortableExecutableHeader(string path)
        => HasPlausiblePortableExecutableHeader(path, out _);

    public static void Invalidate(string path)
    {
        try { Cache.TryRemove(Path.GetFullPath(path), out _); }
        catch { }
    }

    private static bool HasPlausiblePortableExecutableHeader(string path, out FileInfo info)
    {
        info = null!;
        try
        {
            info = new FileInfo(path);
            if (!info.Exists || info.Length < 4096) return false;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return stream.ReadByte() == 'M' && stream.ReadByte() == 'Z';
        }
        catch
        {
            return false;
        }
    }

    private static Probe TryRunVersion(string path, string versionArgument, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add(versionArgument);

            using var process = Process.Start(psi);
            if (process is null) return Probe.Unusable;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMs))
            {
                TryKillAndWait(process);
                return Probe.TimedOut;
            }

            Task.WaitAll(new Task[] { stdout, stderr }, Math.Min(1000, timeoutMs));
            return process.ExitCode == 0 ? Probe.Usable : Probe.Unusable;
        }
        catch
        {
            return Probe.Unusable;
        }
    }

    private static void TryKillAndWait(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(1000);
        }
        catch { }
    }
}
