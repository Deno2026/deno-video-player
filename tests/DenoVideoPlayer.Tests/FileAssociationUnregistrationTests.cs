using DenoVideoPlayer.Services;
using Microsoft.Win32;
using System.Text.Json;

namespace DenoVideoPlayer.Tests;

// Runs against an isolated HKCU subtree; the real registry and Windows handlers are never touched.
public sealed class FileAssociationUnregistrationTests : IDisposable
{
    private const string TestPrefix = @"Software\DenoVideoPlayer.Tests\FileAssociations\";
    private const string ExePath = @"C:\Users\someone\AppData\Local\DenoVideoPlayer\current\DenoVideoPlayer.exe";
    private const string PortableExePath = @"D:\Portable Apps\Deno Video Player\DenoVideoPlayer.exe";
    private readonly string _path = TestPrefix + Guid.NewGuid().ToString("N");
    private readonly RegistryKey _root;

    public FileAssociationUnregistrationTests() => _root = Registry.CurrentUser.CreateSubKey(_path, writable: true)!;

    [Fact]
    public void RemovesEveryOwnEntryAndLeavesOtherApplicationsUntouched()
    {
        FileAssociationService.RegisterApplicationCore(_root, ExePath);
        FileAssociationService.SyncExtensionsCore(
            _root, new[] { ".mp3", ".mp4" }, new[] { ".mp3", ".mp4", ".png" });
        using (var legacyCapabilities = _root.CreateSubKey(@"Software\DenoPlayer\Capabilities", writable: true))
            legacyCapabilities.SetValue("ApplicationName", "Deno Player");
        using (var registered = _root.CreateSubKey(@"Software\RegisteredApplications", writable: true))
        {
            registered.SetValue("Other Player", @"Software\OtherPlayer\Capabilities");
            registered.SetValue("Deno Player", @"Software\DenoPlayer\Capabilities");
        }
        using (var other = _root.CreateSubKey(@"Software\Classes\OtherPlayer.Audio\shell\open\command", writable: true))
            other.SetValue("", @"""C:\Other\player.exe"" ""%1""");
        using (var otherCapabilities = _root.CreateSubKey(@"Software\OtherPlayer\Capabilities", writable: true))
            otherCapabilities.SetValue("ApplicationName", "Other Player");
        using (var ours = _root.CreateSubKey(@"Software\DenoVideoPlayer\Unrelated", writable: true))
            ours.SetValue("kept", "yes");
        using (var candidates = _root.CreateSubKey(@"Software\Classes\.mp3\OpenWithProgids", writable: true))
            candidates.SetValue("OtherPlayer.Audio", Array.Empty<byte>(), RegistryValueKind.None);
        const string userChoice = @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.mp3\UserChoice";
        using (var choice = _root.CreateSubKey(userChoice, writable: true))
            choice.SetValue("ProgId", FileAssociationService.AudioProgId);
        var untouched = Snapshot(_root, @"Software\OtherPlayer", @"Software\Classes\OtherPlayer.Audio",
            @"Software\Microsoft", @"Software\DenoVideoPlayer\Unrelated");

        FileAssociationService.UnregisterApplicationCore(_root, ExePath);

        foreach (var removed in new[]
        {
            @"Software\Classes\Applications\DenoVideoPlayer.exe",
            @"Software\Classes\Applications\DenoPlayer.exe",
            @"Software\Classes\DenoVideoPlayer.Video",
            @"Software\Classes\DenoVideoPlayer.Audio",
            @"Software\Classes\DenoVideoPlayer.Image",
            @"Software\Classes\DenoVideoPlayer.Media",
            @"Software\Classes\DenoPlayer.Media",
            @"Software\DenoVideoPlayer\Capabilities",
            @"Software\DenoPlayer",
        })
            Assert.Null(_root.OpenSubKey(removed));

        using (var registered = _root.OpenSubKey(@"Software\RegisteredApplications")!)
            Assert.Equal(new[] { "Other Player" }, registered.GetValueNames());
        foreach (var extension in new[] { ".mp3", ".mp4", ".png" })
        {
            using var key = _root.OpenSubKey($@"Software\Classes\{extension}\OpenWithProgids");
            var remaining = key?.GetValueNames() ?? Array.Empty<string>();
            Assert.DoesNotContain(remaining, name => name.StartsWith("DenoVideoPlayer.", StringComparison.Ordinal)
                || name.StartsWith("DenoPlayer.", StringComparison.Ordinal)
                || name.StartsWith("Applications\\Deno", StringComparison.Ordinal));
        }
        using (var mp3 = _root.OpenSubKey(@"Software\Classes\.mp3\OpenWithProgids")!)
            Assert.Contains("OtherPlayer.Audio", mp3.GetValueNames());
        Assert.Equal(untouched, Snapshot(_root, @"Software\OtherPlayer", @"Software\Classes\OtherPlayer.Audio",
            @"Software\Microsoft", @"Software\DenoVideoPlayer\Unrelated"));
    }

    [Fact]
    public void UninstallingTheInstalledAppKeepsTheRegistrationOfAPortableCopyRegisteredAfterIt()
    {
        FileAssociationService.RegisterApplicationCore(_root, ExePath);
        FileAssociationService.RegisterApplicationCore(_root, PortableExePath);
        FileAssociationService.SyncExtensionsCore(
            _root, new[] { ".mp3", ".mp4" }, new[] { ".mp3", ".mp4", ".png" });
        var registration = Snapshot(_root, @"Software\Classes", @"Software\DenoVideoPlayer",
            @"Software\RegisteredApplications");

        FileAssociationService.UnregisterApplicationCore(_root, ExePath);

        Assert.Equal(registration, Snapshot(_root, @"Software\Classes", @"Software\DenoVideoPlayer",
            @"Software\RegisteredApplications"));
        using var command = _root.OpenSubKey(@"Software\Classes\DenoVideoPlayer.Video\shell\open\command")!;
        Assert.Equal($"\"{PortableExePath}\" \"%1\"", command.GetValue(""));
        using var registered = _root.OpenSubKey(@"Software\RegisteredApplications")!;
        Assert.Equal(FileAssociationService.CapabilitiesKey, registered.GetValue(FileAssociationService.AppName));
    }

    [Fact]
    public void ExecutablePathIsMatchedIgnoringCase()
    {
        FileAssociationService.RegisterApplicationCore(_root, ExePath);

        FileAssociationService.UnregisterApplicationCore(_root, ExePath.ToUpperInvariant());

        Assert.Null(_root.OpenSubKey(@"Software\Classes\DenoVideoPlayer.Video"));
        Assert.Null(_root.OpenSubKey(@"Software\Classes\Applications\DenoVideoPlayer.exe"));
        Assert.Null(_root.OpenSubKey(@"Software\DenoVideoPlayer"));
    }

    [Fact]
    public void EmptyApplicationKeyIsRemovedAfterItsCapabilities()
    {
        FileAssociationService.RegisterApplicationCore(_root, ExePath);

        FileAssociationService.UnregisterApplicationCore(_root, ExePath);

        Assert.Null(_root.OpenSubKey(@"Software\DenoVideoPlayer"));
    }

    [Fact]
    public void RegisteredApplicationsValueOwnedByAnotherCapabilitiesKeyIsKept()
    {
        using (var registered = _root.CreateSubKey(@"Software\RegisteredApplications", writable: true))
            registered.SetValue(FileAssociationService.AppName, @"Software\SomeoneElse\Capabilities");

        FileAssociationService.UnregisterApplicationCore(_root, ExePath);

        using var after = _root.OpenSubKey(@"Software\RegisteredApplications")!;
        Assert.Equal(@"Software\SomeoneElse\Capabilities", after.GetValue(FileAssociationService.AppName));
    }

    [Fact]
    public void UnregisteringWhenNothingIsRegisteredIsHarmless()
    {
        using (var other = _root.CreateSubKey(@"Software\OtherPlayer", writable: true))
            other.SetValue("kept", "yes");

        FileAssociationService.UnregisterApplicationCore(_root, ExePath);
        FileAssociationService.UnregisterApplicationCore(_root, ExePath);

        using var after = _root.OpenSubKey(@"Software\OtherPlayer")!;
        Assert.Equal("yes", after.GetValue("kept"));
    }

    private string Snapshot(RegistryKey root, params string[] subKeys)
    {
        var entries = new SortedDictionary<string, string>(StringComparer.Ordinal);
        void Read(RegistryKey key, string path)
        {
            foreach (var name in key.GetValueNames())
            {
                var value = key.GetValue(name);
                entries[path + "|" + name] = key.GetValueKind(name) + ":" +
                    (value is byte[] bytes ? Convert.ToHexString(bytes) : JsonSerializer.Serialize(value));
            }
            foreach (var child in key.GetSubKeyNames())
            {
                using var sub = key.OpenSubKey(child)!;
                Read(sub, path + @"\" + child);
            }
        }
        foreach (var subKey in subKeys)
        {
            using var key = root.OpenSubKey(subKey);
            if (key is not null) Read(key, subKey);
        }
        return JsonSerializer.Serialize(entries);
    }

    public void Dispose()
    {
        _root.Dispose();
        if (!_path.StartsWith(TestPrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(_path[TestPrefix.Length..], "N", out _))
            throw new InvalidOperationException("Refusing cleanup outside the unique test registry root.");
        Registry.CurrentUser.DeleteSubKeyTree(_path, throwOnMissingSubKey: false);
    }
}
