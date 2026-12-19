using System.IO;
using DenoVideoPlayer.Services;

namespace DenoVideoPlayer.Tests;

public sealed class TrimPathSearchTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "DenoTrimPath_" + Guid.NewGuid().ToString("N"));

    public TrimPathSearchTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void EmptyAndRelativePathEntriesAreNeverSearched()
    {
        var bin = Directory.CreateDirectory(Path.Combine(_root, "bin")).FullName;
        var missing = Path.Combine(_root, "missing");
        var pathEnvironment = string.Join(
            Path.PathSeparator,
            new[] { "", ".", "bin", @"\bin", "  ", bin, missing, "\"" + bin + "\"" });

        Assert.Equal(new[] { bin, bin }, TrimService.PathSearchDirectories(pathEnvironment));
    }

    [Fact]
    public void TrailingSeparatorNeverProbesAnExecutableInTheCurrentDirectory()
    {
        var bin = Directory.CreateDirectory(Path.Combine(_root, "bin")).FullName;
        var probed = new List<string>();

        var found = TrimService.FindOnPath("ffmpeg.exe", bin + Path.PathSeparator, candidate =>
        {
            probed.Add(candidate);
            return false;
        });

        Assert.Null(found);
        Assert.Equal(new[] { Path.Combine(bin, "ffmpeg.exe") }, probed);
    }

    [Fact]
    public void FirstUsableCandidateInPathOrderIsReturned()
    {
        var first = Directory.CreateDirectory(Path.Combine(_root, "first")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(_root, "second")).FullName;
        var third = Directory.CreateDirectory(Path.Combine(_root, "third")).FullName;
        var pathEnvironment = string.Join(Path.PathSeparator, new[] { first, second, third });

        var found = TrimService.FindOnPath(
            "ffprobe.exe",
            pathEnvironment,
            candidate => !candidate.StartsWith(first, StringComparison.OrdinalIgnoreCase));

        Assert.Equal(Path.Combine(second, "ffprobe.exe"), found);
    }
}
