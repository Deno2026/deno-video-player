using DenoVideoPlayer.Services;
using Microsoft.Win32;
using System.Text.Json;

namespace DenoVideoPlayer.Tests;

public class FileAssociationServiceTests
{
    [Theory]
    [InlineData(".mp4", FileAssociationService.VideoProgId)]
    [InlineData("mkv", FileAssociationService.VideoProgId)]
    [InlineData(".mp3", FileAssociationService.AudioProgId)]
    [InlineData("flac", FileAssociationService.AudioProgId)]
    [InlineData(".mka", FileAssociationService.AudioProgId)]
    [InlineData(".png", FileAssociationService.ImageProgId)]
    [InlineData("webp", FileAssociationService.ImageProgId)]
    public void ProgIdForExtensionUsesMediaKindSpecificProgIds(string extension, string expected)
    {
        Assert.Equal(expected, FileAssociationService.ProgIdForExtension(extension));
    }
}

// These tests never register real Windows handlers or send association notifications.
public sealed class FileAssociationRegistrationTests : IDisposable
{
    private const string TestPrefix = @"Software\DenoVideoPlayer.Tests\FileAssociations\";
    private const string ExePath = @"C:\User Files\한글 폴더\DenoVideoPlayer.exe";
    private readonly string _path = TestPrefix + Guid.NewGuid().ToString("N");
    private readonly RegistryKey _root;

    public FileAssociationRegistrationTests() => _root = Registry.CurrentUser.CreateSubKey(_path, writable: true)!;

    [Theory]
    [InlineData(".mp3", "DenoVideoPlayer.Audio")]
    [InlineData(".mka", "DenoVideoPlayer.Audio")]
    [InlineData(".mp4", "DenoVideoPlayer.Video")]
    [InlineData(".png", "DenoVideoPlayer.Image")]
    public void SelectedExtensionAdvertisesOnlyCanonicalIdentity(string extension, string expected)
    {
        var keyPath = $@"Software\Classes\{extension}\OpenWithProgids";
        using (var key = _root.CreateSubKey(keyPath, writable: true))
            foreach (var name in new[] { "DenoPlayer.Media", "DenoVideoPlayer.Media", "DenoVideoPlayer.Video",
                "DenoVideoPlayer.Audio", "DenoVideoPlayer.Image", @"Applications\DenoPlayer.exe", FileAssociationService.OpenWithProgId })
                key.SetValue(name, Array.Empty<byte>(), RegistryValueKind.None);

        FileAssociationService.SyncExtensionsCore(_root, new[] { extension }, new[] { extension });

        using var updated = _root.OpenSubKey(keyPath)!;
        Assert.Equal(new[] { expected }, updated.GetValueNames());
        Assert.Equal(RegistryValueKind.None, updated.GetValueKind(expected));
        using var capabilities = _root.OpenSubKey(FileAssociationService.CapabilitiesKey + @"\FileAssociations")!;
        Assert.Equal(expected, capabilities.GetValue(extension));
        using var supported = _root.OpenSubKey(FileAssociationService.AppKey + @"\SupportedTypes")!;
        Assert.Equal(new[] { extension }, supported.GetValueNames());
    }

    [Fact]
    public void DeselectionPreservesOtherApplicationsAndExtensionDefault()
    {
        using (var extension = _root.CreateSubKey(@"Software\Classes\.mp3", writable: true))
            extension.SetValue("", "OtherPlayer.Audio");
        using (var candidates = _root.CreateSubKey(@"Software\Classes\.mp3\OpenWithProgids", writable: true))
        {
            candidates.SetValue("OtherPlayer.Audio", "preserved", RegistryValueKind.String);
            candidates.SetValue(FileAssociationService.AudioProgId, Array.Empty<byte>(), RegistryValueKind.None);
            candidates.SetValue(FileAssociationService.OpenWithProgId, Array.Empty<byte>(), RegistryValueKind.None);
        }
        FileAssociationService.SyncExtensionsCore(_root, Array.Empty<string>(), new[] { ".mp3" });
        using var updated = _root.OpenSubKey(@"Software\Classes\.mp3\OpenWithProgids")!;
        Assert.Equal(new[] { "OtherPlayer.Audio" }, updated.GetValueNames());
        Assert.Equal("preserved", updated.GetValue("OtherPlayer.Audio"));
        using var ext = _root.OpenSubKey(@"Software\Classes\.mp3")!;
        Assert.Equal("OtherPlayer.Audio", ext.GetValue(""));
    }

    [Theory]
    [InlineData(@"Applications\DenoPlayer.exe")]
    [InlineData("DenoPlayer.Media")]
    [InlineData("DenoVideoPlayer.Media")]
    public void LegacyAliasesRemainExecutableButAreNotAdvertised(string identity)
    {
        var path = @"Software\Classes\" + identity;
        using (var alias = _root.CreateSubKey(path, writable: true)) alias.SetValue("PreservedMarker", "old value");
        FileAssociationService.RegisterApplicationCore(_root, ExePath);
        using var key = _root.OpenSubKey(path)!;
        Assert.Equal("old value", key.GetValue("PreservedMarker"));
        Assert.Equal("", key.GetValue("NoOpenWith"));
        Assert.Equal(RegistryValueKind.String, key.GetValueKind("NoOpenWith"));
        using var command = key.OpenSubKey(@"shell\open\command")!;
        Assert.Equal($"\"{ExePath}\" \"%1\"", command.GetValue(""));
    }

    [Theory]
    [InlineData(@"Applications\DenoVideoPlayer.exe")]
    [InlineData("DenoVideoPlayer.Video")]
    [InlineData("DenoVideoPlayer.Audio")]
    [InlineData("DenoVideoPlayer.Image")]
    public void CurrentIdentitiesClearOnlyTheirStaleHideFlag(string identity)
    {
        var path = @"Software\Classes\" + identity;
        using (var key = _root.CreateSubKey(path, writable: true))
        {
            key.SetValue("NoOpenWith", "");
            key.SetValue("PreservedMarker", "keep");
        }
        FileAssociationService.RegisterApplicationCore(_root, ExePath);
        using var updated = _root.OpenSubKey(path)!;
        Assert.DoesNotContain("NoOpenWith", updated.GetValueNames());
        Assert.Equal("keep", updated.GetValue("PreservedMarker"));
        using var command = updated.OpenSubKey(@"shell\open\command")!;
        Assert.Equal($"\"{ExePath}\" \"%1\"", command.GetValue(""));
    }

    [Fact]
    public void RegistrationPreservesUserChoiceLatestMruAndThirdPartyRegistration()
    {
        const string explorer = @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.mp3";
        foreach (var child in new[] { "UserChoice", @"UserChoiceLatest\ProgId", "OpenWithList", "OpenWithProgids" })
        {
            using var key = _root.CreateSubKey(explorer + @"\" + child, writable: true);
            key.SetValue("ProgId", "OtherPlayer.Audio");
            key.SetValue("Hash", "untouched hash");
            key.SetValue("MRUList", "ba");
        }
        using (var registered = _root.CreateSubKey(@"Software\RegisteredApplications", writable: true))
            registered.SetValue("Other Player", @"Software\OtherPlayer\Capabilities");
        using var guarded = _root.OpenSubKey(explorer)!;
        var before = Snapshot(guarded);
        FileAssociationService.RegisterApplicationCore(_root, ExePath);
        FileAssociationService.SyncExtensionsCore(_root, new[] { ".mp3" }, new[] { ".mp3", ".mp4" });
        Assert.Equal(before, Snapshot(guarded));
        using var other = _root.OpenSubKey(@"Software\RegisteredApplications")!;
        Assert.Equal(@"Software\OtherPlayer\Capabilities", other.GetValue("Other Player"));
    }

    [Fact]
    public void RepeatedRegistrationHasIdenticalResult()
    {
        void Register()
        {
            FileAssociationService.RegisterApplicationCore(_root, ExePath);
            FileAssociationService.SyncExtensionsCore(_root, new[] { ".mp3", ".mp4" }, new[] { ".mp3", ".mp4", ".png" });
        }
        Register();
        var before = Snapshot(_root);
        Register();
        Assert.Equal(before, Snapshot(_root));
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
        if (!_path.StartsWith(TestPrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(_path[TestPrefix.Length..], "N", out _))
            throw new InvalidOperationException("Refusing cleanup outside the unique test registry root.");
        Registry.CurrentUser.DeleteSubKeyTree(_path, throwOnMissingSubKey: false);
    }
}
