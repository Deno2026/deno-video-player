using System.IO;
using System.Text.Json;
using DenoVideoPlayer.Models;
using DenoVideoPlayer.Services;

namespace DenoVideoPlayer.Tests;

public sealed class SettingsServiceReadFailureTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "DenoSettingsRead_" + Guid.NewGuid().ToString("N"));
    private string SettingsFile => Path.Combine(_dir, "settings.json");

    public SettingsServiceReadFailureTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private void WriteSettings(int volume)
        => File.WriteAllText(SettingsFile, JsonSerializer.Serialize(new { volume }));

    [Fact]
    public void UnreadableFileIsNotTreatedAsCorruptAndIsNeverOverwritten()
    {
        WriteSettings(33);
        AppSettings loaded;
        using (new FileStream(SettingsFile, FileMode.Open, FileAccess.Read, FileShare.None))
            loaded = new SettingsService(_dir).Load();

        Assert.Equal(AppSettings.Defaults().Volume, loaded.Volume);
        Assert.False(new SettingsService(_dir).TrySave(loaded, out var error));
        Assert.NotNull(error);
        Assert.Equal(33, JsonDocument.Parse(File.ReadAllText(SettingsFile)).RootElement.GetProperty("volume").GetInt32());
        Assert.Empty(Directory.GetFiles(_dir, "settings.corrupt-*"));
    }

    [Fact]
    public async Task ReadSucceedsWhenAnotherProcessReleasesTheFileDuringTheRetries()
    {
        WriteSettings(41);
        var holder = new FileStream(SettingsFile, FileMode.Open, FileAccess.Read, FileShare.None);
        var release = Task.Run(async () =>
        {
            await Task.Delay(50);
            holder.Dispose();
        }, TestContext.Current.CancellationToken);

        var loaded = new SettingsService(_dir).Load();
        await release;

        Assert.Equal(41, loaded.Volume);
        Assert.True(new SettingsService(_dir).TrySave(loaded, out _));
    }

    [Fact]
    public void MalformedJsonIsPreservedAndReplacedByDefaults()
    {
        File.WriteAllText(SettingsFile, "{ \"volume\": ");

        var loaded = new SettingsService(_dir).Load();

        Assert.Equal(AppSettings.Defaults().Volume, loaded.Volume);
        Assert.Single(Directory.GetFiles(_dir, "settings.corrupt-*"));
        Assert.True(new SettingsService(_dir).TrySave(loaded, out _));
        Assert.Equal(AppSettings.Defaults().Volume, new SettingsService(_dir).Load().Volume);
    }

    [Fact]
    public void MissingFileLoadsDefaultsAndSavesNormally()
    {
        var service = new SettingsService(_dir);
        var settings = service.Load();
        settings.Volume = 12;

        Assert.True(service.TrySave(settings, out _));

        Assert.Equal(12, new SettingsService(_dir).Load().Volume);
    }
}
