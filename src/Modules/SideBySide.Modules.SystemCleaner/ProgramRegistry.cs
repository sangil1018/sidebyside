using System.Security;
using Microsoft.Win32;

namespace SideBySide.Modules.SystemCleaner;

/// <summary>레지스트리의 프로그램 제거 목록 읽기·항목 지우기.</summary>
public static class ProgramRegistry
{
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    /// <summary>범위별 Uninstall 키 경로 (32비트 보기는 레지스트리 보기로 고르므로 경로는 같다).</summary>
    public static string UninstallPath(ProgramScope scope) => scope == ProgramScope.Machine32 ? @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" : Uninstall;

    /// <summary>모든 범위의 설치된 프로그램. 같은 이름·버전이 여러 곳에 있으면 하나만.</summary>
    public static List<InstalledProgram> ReadAll()
    {
        var result = new List<InstalledProgram>();
        foreach (var scope in Enum.GetValues<ProgramScope>())
        {
            if (scope == ProgramScope.Machine32 && !Environment.Is64BitOperatingSystem) continue;
            using var key = OpenUninstall(scope, writable: false);
            if (key is null) continue;
            foreach (var name in key.GetSubKeyNames())
            {
                try
                {
                    using var sub = key.OpenSubKey(name);
                    if (sub is not null && ProgramParser.Parse(scope, name, v => sub.GetValue(v)) is { } program) result.Add(program);
                }
                catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
                {
                }
            }
        }

        return result
            .GroupBy(p => (p.Name.ToUpperInvariant(), p.Version))
            .Select(g => g.First())
            .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>항목이 아직 등록돼 있는지 (제거 프로그램이 끝났는지 보는 데 쓴다).</summary>
    public static bool Exists(ProgramScope scope, string keyName)
    {
        try
        {
            using var key = OpenUninstall(scope, writable: false);
            using var sub = key?.OpenSubKey(keyName);
            return sub is not null;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return true; // 확인할 수 없으면 남아 있는 것으로
        }
    }

    /// <summary>항목 키를 지운다 (하위 키 포함). 이미 없으면 true. 권한이 없으면 false.</summary>
    public static bool Delete(ProgramScope scope, string keyName)
    {
        if (!IsValidKeyName(keyName)) return false;
        try
        {
            using var key = OpenUninstall(scope, writable: true);
            if (key is null) return false;
            key.DeleteSubKeyTree(keyName, throwOnMissingSubKey: false);
            return true;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// <summary>Uninstall 바로 아래 키 이름만 (경로 이동 금지).</summary>
    public static bool IsValidKeyName(string keyName)
        => !string.IsNullOrWhiteSpace(keyName) && keyName.Length <= 255 && keyName.IndexOfAny(['\\', '/']) < 0 && keyName is not ("." or "..");

    private static RegistryKey? OpenUninstall(ProgramScope scope, bool writable)
    {
        var (hive, view) = scope switch
        {
            ProgramScope.Machine => (RegistryHive.LocalMachine, RegistryView.Registry64),
            ProgramScope.Machine32 => (RegistryHive.LocalMachine, RegistryView.Registry32),
            _ => (RegistryHive.CurrentUser, RegistryView.Default),
        };
        if (!Environment.Is64BitOperatingSystem && view == RegistryView.Registry64) view = RegistryView.Default;
        using var root = RegistryKey.OpenBaseKey(hive, view);
        return root.OpenSubKey(Uninstall, writable);
    }
}
