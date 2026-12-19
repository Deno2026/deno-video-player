using System.Diagnostics;
using System.IO;
using DenoVideoPlayer.Models;
using Microsoft.Win32;

namespace DenoVideoPlayer.Services;

/// <summary>
/// HKCU 기반 파일 연결 등록 (관리자 권한 불필요).
///
/// Windows 10/11에서 "기본 앱"으로 지정되려면 단순히 Applications\&lt;exe&gt; 등록만으로는
/// 부족하다 (그건 'Open With' 후보 용도). 다음 3종 세트가 필요:
///
///   1) ProgID                ─ HKCU\Software\Classes\DenoVideoPlayer.Video/Audio/Image
///                              shell\open\command, DefaultIcon
///   2) Application Key       ─ HKCU\Software\Classes\Applications\DenoVideoPlayer.exe
///                              FriendlyAppName + SupportedTypes (Open With 후보)
///   3) Capabilities          ─ HKCU\Software\DenoVideoPlayer\Capabilities
///                              ApplicationName / Description / FileAssociations
///      + RegisteredApplications "Deno Video Player" = "Software\DenoVideoPlayer\Capabilities"
///
/// 앱을 후보로 등록할 뿐 UserChoice는 변경하지 않는다.
/// 실제 기본 앱 선택과 그 검증은 Windows가 소유한다.
/// </summary>
public static class FileAssociationService
{
    public const string AppName        = "Deno Video Player";
    private const string LegacyAppName = "Deno Player";
    public const string AppKey         = @"Software\Classes\Applications\DenoVideoPlayer.exe";
    public const string VideoProgId    = "DenoVideoPlayer.Video";
    public const string AudioProgId    = "DenoVideoPlayer.Audio";
    public const string ImageProgId    = "DenoVideoPlayer.Image";
    public const string ProgId         = VideoProgId;                      // 기존 외부 참조 호환용
    public const string OpenWithProgId = "Applications\\DenoVideoPlayer.exe"; // Open With 호환용
    public const string CapabilitiesKey = @"Software\DenoVideoPlayer\Capabilities";
    private const string LegacyAppKey = @"Software\Classes\Applications\DenoPlayer.exe";
    private const string LegacyProgId = "DenoPlayer.Media";
    private const string LegacyOpenWithProgId = "Applications\\DenoPlayer.exe";
    private const string LegacyCapabilitiesKey = @"Software\DenoPlayer\Capabilities";
    private const string CompatibilityProgId = "DenoVideoPlayer.Media";

    public static void RegisterApplication(string exePath, string friendlyName = AppName)
    {
        using var hkcu = Registry.CurrentUser;
        RegisterApplicationCore(hkcu, exePath, friendlyName);
        NotifyAssociationChanged();
    }

    // The supplied root is owned by the caller; tests use an isolated HKCU subtree.
    internal static void RegisterApplicationCore(RegistryKey hkcu, string exePath, string friendlyName = AppName)
    {
        RemoveLegacyRegistrations(hkcu);

        // 1) Application key — "Open With" 메뉴용 (기존 호환)
        using (var appKey = hkcu.CreateSubKey(AppKey, writable: true))
        {
            appKey!.SetValue("FriendlyAppName", friendlyName, RegistryValueKind.String);
            SetOpenWithVisibility(appKey, visible: true);
        }
        using (var cmd = hkcu.CreateSubKey($@"{AppKey}\shell\open\command", writable: true))
        {
            cmd!.SetValue("", $"\"{exePath}\" \"%1\"", RegistryValueKind.String);
        }

        // Keep old defaults working without advertising the old executable as another app.
        using (var legacyApp = hkcu.CreateSubKey(LegacyAppKey, writable: true))
        {
            legacyApp!.SetValue("FriendlyAppName", friendlyName, RegistryValueKind.String);
            SetOpenWithVisibility(legacyApp, visible: false);
        }
        using (var legacyCmd = hkcu.CreateSubKey($@"{LegacyAppKey}\shell\open\command", writable: true))
            legacyCmd!.SetValue("", $"\"{exePath}\" \"%1\"", RegistryValueKind.String);

        // 2) ProgID — 실제 default 앱 지정용. 형식별로 나눠야 Explorer에서
        // 오디오/비디오/이미지의 fallback 아이콘이 구분된다.
        RegisterProgId(
            hkcu,
            VideoProgId,
            "Deno Video Player Video File",
            "Deno Video Player Video",
            IconReferenceForKind(exePath, MediaKind.Video),
            exePath);
        RegisterProgId(
            hkcu,
            AudioProgId,
            "Deno Video Player Audio File",
            "Deno Video Player Audio",
            IconReferenceForKind(exePath, MediaKind.Audio),
            exePath);
        RegisterProgId(
            hkcu,
            ImageProgId,
            "Deno Video Player Image File",
            "Deno Video Player Image",
            IconReferenceForKind(exePath, MediaKind.Image),
            exePath);

        // 기존 0.4.x 사용자 기본 앱(UserChoice)이 DenoVideoPlayer.Media를 가리켜도
        // 계속 열리게 유지한다. 새 등록에는 위 형식별 ProgID를 사용한다.
        RegisterProgId(
            hkcu,
            CompatibilityProgId,
            "Deno Video Player Media File",
            "Deno Video Player Media",
            $"\"{exePath}\",0",
            exePath,
            offerInOpenWith: false);
        RegisterProgId(
            hkcu,
            LegacyProgId,
            "Deno Video Player Media File",
            "Deno Video Player Media",
            $"\"{exePath}\",0",
            exePath,
            offerInOpenWith: false);

        // 3) Capabilities — Windows 10/11 "기본 앱" UI 등록
        using (var caps = hkcu.CreateSubKey(CapabilitiesKey, writable: true))
        {
            caps!.SetValue("ApplicationName", friendlyName, RegistryValueKind.String);
            caps.SetValue("ApplicationDescription",
                "A lightweight local media player powered by mpv",
                RegistryValueKind.String);
            caps.SetValue("ApplicationIcon", $"\"{exePath}\",0", RegistryValueKind.String);
        }

        // 4) RegisteredApplications — Capabilities를 시스템에 노출
        using (var regApps = hkcu.CreateSubKey(@"Software\RegisteredApplications", writable: true))
        {
            regApps!.DeleteValue(LegacyAppName, throwOnMissingValue: false);
            regApps.SetValue(AppName, CapabilitiesKey, RegistryValueKind.String);
        }

    }

    public static string CurrentExePath => Path.Combine(AppContext.BaseDirectory, "DenoVideoPlayer.exe");

    /// <summary>
    /// 이 앱이 만든 등록만 제거한다. 다른 앱의 값/키, UserChoice, Explorer MRU는 건드리지 않는다.
    /// 공용 키는 포터블 복사본처럼 다른 실행 파일이 덮어썼다면 그대로 둔다.
    /// </summary>
    public static void UnregisterApplication()
    {
        using var hkcu = Registry.CurrentUser;
        UnregisterApplicationCore(hkcu, CurrentExePath);
        NotifyAssociationChanged();
    }

    internal static void UnregisterApplicationCore(RegistryKey hkcu, string exePath)
    {
        var ownedProgIds = new[]
        {
            VideoProgId, AudioProgId, ImageProgId, CompatibilityProgId, LegacyProgId
        }.Where(progId => IsOwnedBy(hkcu, $@"Software\Classes\{progId}\shell\open\command", "", exePath)).ToArray();
        var ownsApp = IsOwnedBy(hkcu, $@"{AppKey}\shell\open\command", "", exePath);
        var ownsLegacyApp = IsOwnedBy(hkcu, $@"{LegacyAppKey}\shell\open\command", "", exePath);
        var ownsCapabilities = IsOwnedBy(hkcu, CapabilitiesKey, "ApplicationIcon", exePath);
        var ownsLegacyCapabilities = IsOwnedBy(hkcu, LegacyCapabilitiesKey, "ApplicationIcon", exePath);

        var ownedOpenWithNames = ownedProgIds.AsEnumerable();
        if (ownsApp) ownedOpenWithNames = ownedOpenWithNames.Append(OpenWithProgId);
        if (ownsLegacyApp) ownedOpenWithNames = ownedOpenWithNames.Append(LegacyOpenWithProgId);
        var openWithNames = ownedOpenWithNames.ToArray();

        try
        {
            using var classes = hkcu.OpenSubKey(@"Software\Classes", writable: false);
            foreach (var name in classes?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                if (!name.StartsWith('.')) continue;
                try
                {
                    using var candidates = hkcu.OpenSubKey($@"Software\Classes\{name}\OpenWithProgids", writable: true);
                    if (candidates is null) continue;
                    foreach (var owned in openWithNames)
                        candidates.DeleteValue(owned, throwOnMissingValue: false);
                }
                catch (Exception ex) { AppLog.Warn($"Unregister {name} OpenWithProgids failed: {ex.Message}"); }
            }
        }
        catch (Exception ex) { AppLog.Warn($"Unregister extension scan failed: {ex.Message}"); }

        if (ownsCapabilities) RemoveRegisteredApplication(hkcu, AppName, CapabilitiesKey);
        if (ownsLegacyCapabilities) RemoveRegisteredApplication(hkcu, LegacyAppName, LegacyCapabilitiesKey);

        foreach (var progId in ownedProgIds) DeleteTree(hkcu, $@"Software\Classes\{progId}");
        if (ownsApp) DeleteTree(hkcu, AppKey);
        if (ownsLegacyApp) DeleteTree(hkcu, LegacyAppKey);
        if (ownsCapabilities) DeleteTree(hkcu, CapabilitiesKey);
        if (ownsLegacyCapabilities) DeleteTree(hkcu, LegacyCapabilitiesKey);
        DeleteIfEmpty(hkcu, @"Software\DenoVideoPlayer");
        DeleteIfEmpty(hkcu, @"Software\DenoPlayer");
    }

    // 값이 다른 실행 파일을 가리키면 그 등록은 건드리지 않는다. 가리키는 값이 없는 키는 이 앱의 잔여물로 본다.
    private static bool IsOwnedBy(RegistryKey hkcu, string path, string valueName, string exePath)
    {
        try
        {
            using var key = hkcu.OpenSubKey(path);
            if (key?.GetValue(valueName) is not string reference) return true;

            var executable = reference.Trim();
            if (executable.StartsWith('"'))
            {
                var end = executable.IndexOf('"', 1);
                executable = end < 0 ? executable[1..] : executable[1..end];
            }
            return string.Equals(
                Path.GetFullPath(executable), Path.GetFullPath(exePath), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Unregister ownership check of {path} failed: {ex.Message}");
            return false;
        }
    }

    private static void RemoveRegisteredApplication(RegistryKey hkcu, string valueName, string ownedCapabilitiesKey)
    {
        try
        {
            using var registered = hkcu.OpenSubKey(@"Software\RegisteredApplications", writable: true);
            if (registered?.GetValue(valueName) is string target &&
                string.Equals(target, ownedCapabilitiesKey, StringComparison.OrdinalIgnoreCase))
                registered.DeleteValue(valueName, throwOnMissingValue: false);
        }
        catch (Exception ex) { AppLog.Warn($"Unregister RegisteredApplications '{valueName}' failed: {ex.Message}"); }
    }

    private static void DeleteTree(RegistryKey hkcu, string path)
    {
        try { hkcu.DeleteSubKeyTree(path, throwOnMissingSubKey: false); }
        catch (Exception ex) { AppLog.Warn($"Unregister {path} failed: {ex.Message}"); }
    }

    private static void DeleteIfEmpty(RegistryKey hkcu, string path)
    {
        try
        {
            using (var key = hkcu.OpenSubKey(path))
            {
                if (key is null || key.SubKeyCount > 0 || key.ValueCount > 0) return;
            }
            hkcu.DeleteSubKey(path, throwOnMissingSubKey: false);
        }
        catch (Exception ex) { AppLog.Warn($"Unregister {path} failed: {ex.Message}"); }
    }

    /// <summary>
    /// 선택된 확장자에 대해 ProgID 매핑 + OpenWithProgids 등록.
    /// 비선택된 확장자는 우리 ProgID/AppKey 값을 제거.
    /// </summary>
    public static void SyncExtensions(IEnumerable<string> selected, IEnumerable<string> allKnown)
    {
        using var hkcu = Registry.CurrentUser;
        SyncExtensionsCore(hkcu, selected, allKnown);
        NotifyAssociationChanged();
    }

    internal static void SyncExtensionsCore(RegistryKey hkcu, IEnumerable<string> selected, IEnumerable<string> allKnown)
    {
        var selectedSet = new HashSet<string>(selected, StringComparer.OrdinalIgnoreCase);
        var all = allKnown.ToList();

        // SupportedTypes: 선택된 확장자만 (Open With 후보 노출용)
        using (var supported = hkcu.CreateSubKey($@"{AppKey}\SupportedTypes", writable: true))
        {
            foreach (var v in supported!.GetValueNames()) supported.DeleteValue(v, throwOnMissingValue: false);
            foreach (var e in selectedSet) supported.SetValue(e, "", RegistryValueKind.String);
        }

        // Capabilities\FileAssociations: 선택된 확장자 → ProgID 매핑
        // (이 키가 있어야 Windows '기본 앱'이 우리를 그 확장자의 후보로 인식)
        using (var fa = hkcu.CreateSubKey($@"{CapabilitiesKey}\FileAssociations", writable: true))
        {
            foreach (var v in fa!.GetValueNames()) fa.DeleteValue(v, throwOnMissingValue: false);
            foreach (var e in selectedSet) fa.SetValue(e, ProgIdForExtension(e), RegistryValueKind.String);
        }

        // Advertise one canonical media ProgID per extension. The Applications key
        // remains registered, but must not be advertised here as a second identity.
        foreach (var e in all)
        {
            using var owp = hkcu.CreateSubKey($@"Software\Classes\{e}\OpenWithProgids", writable: true);
            if (owp is null) continue;
            try { owp.DeleteValue(LegacyProgId); } catch { }
            try { owp.DeleteValue(LegacyOpenWithProgId); } catch { }
            foreach (var progId in AllCurrentProgIds())
            {
                try { owp.DeleteValue(progId); } catch { }
            }
            try { owp.DeleteValue(CompatibilityProgId); } catch { }
            owp.DeleteValue(OpenWithProgId, throwOnMissingValue: false);

            if (selectedSet.Contains(e))
            {
                owp.SetValue(ProgIdForExtension(e), Array.Empty<byte>(), RegistryValueKind.None);
            }
        }
    }

    public static string ProgIdForExtension(string extension)
    {
        var ext = NormalizeExtension(extension);
        return MediaKindExtensions.FromPath("file" + ext) switch
        {
            MediaKind.Audio => AudioProgId,
            MediaKind.Image => ImageProgId,
            MediaKind.Video => VideoProgId,
            _ => CompatibilityProgId
        };
    }

    private static string NormalizeExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return "";
        extension = extension.Trim();
        return extension.StartsWith(".", StringComparison.Ordinal) ? extension : "." + extension;
    }

    private static IEnumerable<string> AllCurrentProgIds()
    {
        yield return VideoProgId;
        yield return AudioProgId;
        yield return ImageProgId;
    }

    private static void RegisterProgId(
        RegistryKey hkcu,
        string progId,
        string typeName,
        string friendlyTypeName,
        string iconReference,
        string exePath,
        bool offerInOpenWith = true)
    {
        using (var prog = hkcu.CreateSubKey($@"Software\Classes\{progId}", writable: true))
        {
            prog!.SetValue("", typeName, RegistryValueKind.String);
            prog.SetValue("FriendlyTypeName", friendlyTypeName, RegistryValueKind.String);
            SetOpenWithVisibility(prog, offerInOpenWith);
        }
        using (var icon = hkcu.CreateSubKey($@"Software\Classes\{progId}\DefaultIcon", writable: true))
        {
            icon!.SetValue("", iconReference, RegistryValueKind.String);
        }
        using (var cmd = hkcu.CreateSubKey($@"Software\Classes\{progId}\shell\open\command", writable: true))
        {
            cmd!.SetValue("", $"\"{exePath}\" \"%1\"", RegistryValueKind.String);
        }
    }

    private static void SetOpenWithVisibility(RegistryKey key, bool visible)
    {
        if (visible) key.DeleteValue("NoOpenWith", throwOnMissingValue: false);
        else key.SetValue("NoOpenWith", "", RegistryValueKind.String);
    }

    private static string IconReferenceForKind(string exePath, MediaKind kind)
    {
        var relative = kind switch
        {
            MediaKind.Audio => @"Assets\Icons\file-audio.ico",
            MediaKind.Image => @"Assets\Icons\file-image.ico",
            _ => @"Assets\Icons\file-video.ico"
        };
        var appDir = Path.GetDirectoryName(exePath) ?? "";
        var iconPath = Path.Combine(appDir, relative);
        return File.Exists(iconPath) ? $"\"{iconPath}\",0" : $"\"{exePath}\",0";
    }

    private static void RemoveLegacyRegistrations(RegistryKey hkcu)
    {
        // Legacy commands remain valid throughout re-registration. Only their
        // obsolete discovery entry is retired; UserChoice and Explorer MRU are untouched.
        try { hkcu.DeleteSubKeyTree(LegacyCapabilitiesKey, throwOnMissingSubKey: false); } catch { }

        try
        {
            using var regApps = hkcu.OpenSubKey(@"Software\RegisteredApplications", writable: true);
            regApps?.DeleteValue(LegacyAppName, throwOnMissingValue: false);
        }
        catch { }
    }

    /// <summary>Windows 10/11 "기본 앱" 화면을 Deno Video Player 페이지로 바로 연다.</summary>
    public static void OpenDefaultAppsSettings()
    {
        try
        {
            // Windows 11: 우리 앱 페이지로 직접
            var uri = $"ms-settings:defaultapps?registeredAppUser={Uri.EscapeDataString(AppName)}";
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Error("OpenDefaultAppsSettings failed", ex);
            try { Process.Start(new ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true }); }
            catch { }
        }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern void SHChangeNotify(
        uint eventId,
        uint flags,
        IntPtr item1,
        IntPtr item2);

    private static void NotifyAssociationChanged()
    {
        const uint associationChanged = 0x08000000;
        const uint idList = 0x0000;
        try { SHChangeNotify(associationChanged, idList, IntPtr.Zero, IntPtr.Zero); }
        catch (Exception ex) { AppLog.Warn($"Association refresh failed: {ex.Message}"); }
    }
}
