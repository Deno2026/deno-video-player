using System.Diagnostics;
using System.IO;

namespace DenoVideoPlayer.Tests;

// The shipped scripts run in Windows PowerShell 5.1, started the way the app and the batch files start them.
internal static class WindowsPowerShell
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(2);

    public sealed record Result(int ExitCode, string Output);

    public static Process Start(string script, IEnumerable<string> arguments,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(script)!,
        };
        // A PowerShell 7 parent hands down module paths that Windows PowerShell cannot load.
        psi.Environment.Remove("PSModulePath");
        foreach (var pair in environment ?? new Dictionary<string, string>())
            psi.Environment[pair.Key] = pair.Value;
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script }
                     .Concat(arguments))
            psi.ArgumentList.Add(argument);
        return Process.Start(psi)!;
    }

    public static async Task<Result> FinishAsync(Process process)
    {
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(Limit);
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        return new Result(process.ExitCode, await output + await error);
    }

    public static async Task<Result> RunAsync(string script, IEnumerable<string> arguments,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        using var process = Start(script, arguments, environment);
        return await FinishAsync(process);
    }

    /// <summary>A copy of a script the build ships next to the app, placed under <paramref name="root"/>\tools.</summary>
    public static string CopyShippedTool(string root, string name)
    {
        var destination = Path.Combine(root, "tools", name);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "tools", name), destination);
        return destination;
    }
}
