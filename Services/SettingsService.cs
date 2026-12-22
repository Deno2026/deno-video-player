using System.IO;
using System.Text.Json;
using DenoVideoPlayer.Models;

namespace DenoVideoPlayer.Services;

/// <summary>
/// %APPDATA%\DenoVideoPlayer\settings.json. 손상(JSON 형식 오류) 파일은 보존하고 기본값으로 복구한다.
/// 읽기만 실패한 파일(다른 프로세스의 잠금 등)은 손상으로 보지 않고, 덮어쓰지 않는다.
/// </summary>
public sealed class SettingsService
{
    // 다른 인스턴스의 저장(File.Replace)이나 검사기가 파일을 잠깐 잡고 있을 수 있다.
    private const int ReadAttempts = 5;
    private static readonly TimeSpan ReadRetryDelay = TimeSpan.FromMilliseconds(100);

    // 시작 시 읽는 인스턴스와 저장하는 인스턴스가 다르므로 프로세스 전체가 공유한다.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> UnreadableFiles =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string Dir;
    private readonly string FilePath;
    private readonly string? LegacyFilePath;
    private readonly Action _waitBeforeRetry;

    public SettingsService()
        : this(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DenoVideoPlayer"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DenoPlayer", "settings.json"))
    {
    }

    internal SettingsService(string directory, string? legacyFilePath = null, Action? waitBeforeRetry = null)
    {
        Dir = directory;
        FilePath = Path.Combine(directory, "settings.json");
        LegacyFilePath = legacyFilePath;
        _waitBeforeRetry = waitBeforeRetry ?? (() => Thread.Sleep(ReadRetryDelay));
    }

    public AppSettings Load()
    {
        try
        {
            MigrateLegacySettings();
            if (!File.Exists(FilePath)) return AppSettings.Defaults();
            var s = ReadSettingsWithRetry();
            return (s ?? AppSettings.Defaults()).Normalize();
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            // 파일은 멀쩡할 수 있고 읽기만 실패했다. 이번 실행은 기본값으로 시작하므로 저장하면 실제 설정을 덮어쓴다.
            UnreadableFiles[FilePath] = 0;
            AppLog.Error("Settings could not be read; using defaults and leaving the file unchanged.", ex);
            return AppSettings.Defaults();
        }
        catch (Exception ex)
        {
            AppLog.Error("Settings load failed; using defaults.", ex);
            PreserveCorruptSettings();
            return AppSettings.Defaults();
        }
    }

    private static bool IsReadFailure(Exception ex)
        => ex is (IOException or UnauthorizedAccessException)
            and not (FileNotFoundException or DirectoryNotFoundException);

    private AppSettings? ReadSettingsWithRetry()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return JsonSerializer.Deserialize<AppSettings>(fs, JsonOpts);
            }
            catch (Exception ex) when (IsReadFailure(ex) && attempt < ReadAttempts)
            {
                _waitBeforeRetry();
            }
        }
    }

    public bool TrySave(AppSettings settings, out string? error)
    {
        var tmp = FilePath + ".tmp";
        error = null;
        if (UnreadableFiles.ContainsKey(FilePath))
        {
            error = "Settings file could not be read at startup; it was left unchanged.";
            AppLog.Warn($"Settings save skipped: {error}");
            return false;
        }
        try
        {
            settings.Normalize();
            Directory.CreateDirectory(Dir);
            using (var fs = File.Create(tmp))
            {
                JsonSerializer.Serialize(fs, settings, JsonOpts);
                fs.Flush(flushToDisk: true);
            }
            if (File.Exists(FilePath))
                File.Replace(tmp, FilePath, destinationBackupFileName: null, ignoreMetadataErrors: true);
            else
                File.Move(tmp, FilePath);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Error("Settings save failed.", ex);
            error = ex.Message;
            return false;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    private void MigrateLegacySettings()
    {
        try
        {
            if (LegacyFilePath is null || File.Exists(FilePath) || !File.Exists(LegacyFilePath)) return;
            Directory.CreateDirectory(Dir);
            File.Copy(LegacyFilePath, FilePath, overwrite: false);
        }
        catch
        {
            // 이전 설정 복사 실패도 앱 시작을 막지 않는다.
        }
    }

    private void PreserveCorruptSettings()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            var stamp = File.GetLastWriteTimeUtc(FilePath).ToString("yyyyMMddTHHmmssfffZ");
            var backup = Path.Combine(Dir, $"settings.corrupt-{stamp}.json");
            if (!File.Exists(backup)) File.Copy(FilePath, backup, overwrite: false);
            AppLog.Warn($"Corrupt settings preserved: {backup}");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not preserve corrupt settings: {ex.Message}");
        }
    }
}
