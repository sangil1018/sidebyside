using System.Globalization;
using System.Text.RegularExpressions;

namespace SideBySide.Modules.SystemCleaner;

/// <summary>프로그램 제거 항목이 등록된 곳.</summary>
public enum ProgramScope
{
    /// <summary>HKLM 64비트 보기 (모든 사용자).</summary>
    Machine,

    /// <summary>HKLM 32비트 보기 (WOW6432Node, 모든 사용자).</summary>
    Machine32,

    /// <summary>HKCU (현재 사용자만).</summary>
    User,
}

/// <summary>설치된 프로그램 하나 (레지스트리 Uninstall 키 하나).</summary>
public sealed record InstalledProgram
{
    public required ProgramScope Scope { get; init; }

    /// <summary>Uninstall 아래 하위 키 이름 (MSI면 제품 코드).</summary>
    public required string KeyName { get; init; }

    public required string Name { get; init; }

    public string? Publisher { get; init; }

    public string? Version { get; init; }

    public DateTime? InstallDate { get; init; }

    public long? SizeBytes { get; init; }

    /// <summary>설치 폴더 (끝 구분자 없음).</summary>
    public string? InstallLocation { get; init; }

    public string? UninstallString { get; init; }

    public string? DisplayIcon { get; init; }

    public bool IsWindowsInstaller { get; init; }

    public string Id => Scope + "\\" + KeyName;

    public bool IsPerUser => Scope == ProgramScope.User;

    /// <summary>레지스트리 편집기에서 보이는 위치.</summary>
    public string RegistryPath => (IsPerUser ? @"HKEY_CURRENT_USER\" : @"HKEY_LOCAL_MACHINE\") + ProgramRegistry.UninstallPath(Scope) + "\\" + KeyName;
}

/// <summary>Uninstall 키 값 → <see cref="InstalledProgram"/>. 제어판 "프로그램 제거"에 보이지 않는 항목은 거른다.</summary>
public static partial class ProgramParser
{
    [GeneratedRegex(@"^\{[0-9A-Fa-f\-]{36}\}$")]
    private static partial Regex ProductCode();

    public static bool IsProductCode(string text) => ProductCode().IsMatch(text);

    /// <param name="get">값 이름 → 값 (없으면 null).</param>
    public static InstalledProgram? Parse(ProgramScope scope, string keyName, Func<string, object?> get)
    {
        var name = Text(get("DisplayName"));
        if (name is null) return null;
        if (Number(get("SystemComponent")) == 1) return null;            // 다른 프로그램의 구성 요소
        if (Text(get("ParentKeyName")) is not null) return null;         // 업데이트·하위 항목
        if (Text(get("ReleaseType")) is { } release
            && (release.Contains("Update", StringComparison.OrdinalIgnoreCase) || release.Contains("Hotfix", StringComparison.OrdinalIgnoreCase)))
            return null;

        var msi = Number(get("WindowsInstaller")) == 1;
        var uninstall = Text(get("UninstallString"));
        if (uninstall is null && !(msi && IsProductCode(keyName))) return null; // 지울 방법이 없음

        var size = Number(get("EstimatedSize"));
        return new InstalledProgram
        {
            Scope = scope,
            KeyName = keyName,
            Name = name,
            Publisher = Text(get("Publisher")),
            Version = Text(get("DisplayVersion")),
            InstallDate = DateTime.TryParseExact(Text(get("InstallDate")), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null,
            SizeBytes = size is > 0 ? size * 1024 : null,
            InstallLocation = Text(get("InstallLocation"))?.Trim('"').TrimEnd('\\', '/') is { Length: > 0 } loc ? loc : null,
            UninstallString = uninstall,
            DisplayIcon = Text(get("DisplayIcon")),
            IsWindowsInstaller = msi,
        };
    }

    private static string? Text(object? value) => value is string s && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    private static long? Number(object? value) => value switch
    {
        int i => i,
        long l => l,
        string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
        _ => null,
    };
}
