using System.IO;
using System.Text.Json;
using DenoVideoPlayer.Models;
using DenoVideoPlayer.Services;
using Microsoft.Win32;

namespace DenoVideoPlayer.Tests;

// Runs tools\install.ps1 against an isolated HKCU subtree and temporary Desktop, Start Menu and
// AppData folders; the real registrations and shortcuts are never touched.
public sealed class InstallScriptTests : IDisposable
{
    private const string TestPrefix = @"Software\DenoVideoPlayer.Tests\Install\";
    private readonly string _registryPath = TestPrefix + Guid.NewGuid().ToString("N");
    private readonly RegistryKey _root;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "DenoInstall_" + Guid.NewGuid().ToString("N"));
    private readonly string _folders;

    public InstallScriptTests()
    {
        _root = Registry.CurrentUser.CreateSubKey(_registryPath, writable: true)!;
        _folders = Path.Combine(_dir, "user");
        Directory.CreateDirectory(Path.Combine(_folders, "Desktop"));
        Directory.CreateDirectory(Path.Combine(_folders, "Programs"));
    }

    private string DesktopShortcut => Path.Combine(_folders, "Desktop", "Deno Video Player.lnk");

    private string StartMenuShortcut => Path.Combine(_folders, "Programs", "Deno Video Player.lnk");

    private string SettingsDirectory => Path.Combine(_folders, "AppData", "DenoVideoPlayer");

    // A portable copy as it is unpacked, in a folder whose name looks like a wildcard pattern.
    private string NewCopy(string name)
    {
        var copy = Path.Combine(_dir, name);
        WindowsPowerShell.CopyShippedTool(copy, "install.ps1");
        File.WriteAllText(Path.Combine(copy, "DenoVideoPlayer.exe"), "stand-in");
        return copy;
    }

    private async Task RunSetupAsync(string copy, params string[] extra)
    {
        var result = await WindowsPowerShell.RunAsync(
            Path.Combine(copy, "tools", "install.ps1"),
            new[] { "-RegistryRoot", _registryPath, "-FolderRoot", _folders }.Concat(extra));
        Assert.True(result.ExitCode == 0, result.Output);
    }

    private string? OpenCommand(string key)
    {
        using var command = _root.OpenSubKey($@"Software\Classes\{key}\shell\open\command");
        return command?.GetValue("") as string;
    }

    private string[] ValueNames(string path)
    {
        using var key = _root.OpenSubKey(path);
        return key?.GetValueNames().Order(StringComparer.Ordinal).ToArray() ?? [];
    }

    [Fact]
    public async Task UninstallingOneCopyKeepsWhatNowBelongsToAnotherInstallation()
    {
        var first = NewCopy("Portable [1]");
        var second = NewCopy("Portable [2]");
        await RunSetupAsync(first);
        await RunSetupAsync(second);
        var registration = Snapshot(_root);
        var desktop = File.ReadAllBytes(DesktopShortcut);
        var startMenu = File.ReadAllBytes(StartMenuShortcut);

        await RunSetupAsync(first, "-Uninstall");

        Assert.Equal(registration, Snapshot(_root));
        Assert.Equal(desktop, File.ReadAllBytes(DesktopShortcut));
        Assert.Equal(startMenu, File.ReadAllBytes(StartMenuShortcut));
        Assert.EndsWith(@"\Portable [2]\DenoVideoPlayer.exe"" ""%1""", OpenCommand(FileAssociationService.VideoProgId));
    }

    [Fact]
    public async Task UninstallingACopyRemovesItsOwnRegistrationAndShortcutsOnly()
    {
        var copy = NewCopy("Portable [1]");
        using (var candidates = _root.CreateSubKey(@"Software\Classes\.mp3\OpenWithProgids", writable: true))
            candidates.SetValue("OtherPlayer.Audio", Array.Empty<byte>(), RegistryValueKind.None);
        using (var registered = _root.CreateSubKey(@"Software\RegisteredApplications", writable: true))
            registered.SetValue("Other Player", @"Software\OtherPlayer\Capabilities");
        await RunSetupAsync(copy);
        // Left by a version of this same copy from before the player was renamed.
        using (var former = _root.CreateSubKey(@"Software\Classes\Applications\DenoPlayer.exe\shell\open\command", writable: true))
            former.SetValue("", $"\"{Path.Combine(copy, "DenoPlayer.exe")}\" \"%1\"");
        Assert.NotNull(OpenCommand(FileAssociationService.VideoProgId));
        Assert.True(File.Exists(DesktopShortcut));

        await RunSetupAsync(copy, "-Uninstall");

        foreach (var removed in new[]
        {
            @"Software\Classes\Applications\DenoVideoPlayer.exe",
            @"Software\Classes\Applications\DenoPlayer.exe",
            @"Software\Classes\DenoVideoPlayer.Video",
            @"Software\Classes\DenoVideoPlayer.Audio",
            @"Software\Classes\DenoVideoPlayer.Image",
            @"Software\Classes\DenoVideoPlayer.Media",
            @"Software\Classes\DenoPlayer.Media",
            @"Software\DenoVideoPlayer",
        })
            Assert.Null(_root.OpenSubKey(removed));
        Assert.Equal(new[] { "Other Player" }, ValueNames(@"Software\RegisteredApplications"));
        Assert.Equal(new[] { "OtherPlayer.Audio" }, ValueNames(@"Software\Classes\.mp3\OpenWithProgids"));
        Assert.Empty(ValueNames(@"Software\Classes\.mp4\OpenWithProgids"));
        Assert.False(File.Exists(DesktopShortcut));
        Assert.False(File.Exists(StartMenuShortcut));
    }

    public static TheoryData<string[]> ChosenFileTypes => new()
    {
        new[] { ".mp4", ".png" },
        Array.Empty<string>(),
    };

    [Theory]
    [MemberData(nameof(ChosenFileTypes))]
    public async Task RunningSetupAgainKeepsTheFileTypesChosenInSettings(string[] chosen)
    {
        var copy = NewCopy("Portable [1]");
        await RunSetupAsync(copy);
        Assert.True(new SettingsService(SettingsDirectory)
            .TrySave(new AppSettings { RegisteredExtensions = [.. chosen] }, out var error), error);

        await RunSetupAsync(copy);

        Assert.Equal(chosen, ValueNames(FileAssociationService.CapabilitiesKey + @"\FileAssociations"));
        Assert.Equal(chosen, ValueNames(FileAssociationService.AppKey + @"\SupportedTypes"));
        foreach (var extension in new[] { ".mp3", ".mp4", ".png" })
            Assert.Equal(
                chosen.Contains(extension) ? new[] { FileAssociationService.ProgIdForExtension(extension) } : [],
                ValueNames($@"Software\Classes\{extension}\OpenWithProgids"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{ not json")]
    [InlineData("{\"registeredExtensions\":false}")]
    public async Task SetupWithoutReadableSettingsRegistersVideoAndAudio(string? settings)
    {
        var copy = NewCopy("Portable [1]");
        if (settings is not null)
        {
            Directory.CreateDirectory(SettingsDirectory);
            File.WriteAllText(Path.Combine(SettingsDirectory, "settings.json"), settings);
        }

        await RunSetupAsync(copy);

        var registered = ValueNames(FileAssociationService.CapabilitiesKey + @"\FileAssociations");
        Assert.Contains(".mp4", registered);
        Assert.Contains(".mp3", registered);
        Assert.DoesNotContain(".png", registered);
    }

    private static string Snapshot(RegistryKey root)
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
        Read(root, "");
        return JsonSerializer.Serialize(entries);
    }

    public void Dispose()
    {
        _root.Dispose();
        if (!_registryPath.StartsWith(TestPrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(_registryPath[TestPrefix.Length..], "N", out _))
            throw new InvalidOperationException("Refusing cleanup outside the unique test registry root.");
        Registry.CurrentUser.DeleteSubKeyTree(_registryPath, throwOnMissingSubKey: false);
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }
}
