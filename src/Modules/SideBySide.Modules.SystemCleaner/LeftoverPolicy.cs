namespace SideBySide.Modules.SystemCleaner;

/// <summary>지우면 안 되는 위치를 판단하는 데 쓰는 시스템 폴더 (테스트에서 바꿔 끼울 수 있게).</summary>
public sealed record KnownFolders(
    string Windows,
    string ProgramFiles,
    string ProgramFilesX86,
    string ProgramData,
    string Users,
    string UserProfile,
    string LocalAppData,
    string RoamingAppData)
{
    public static KnownFolders Current { get; } = new(
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) ?? @"C:\Users",
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
}

/// <summary>
/// 프로그램을 제거한 뒤 남은 폴더 중 무엇을 지워도 되는지. 시스템 폴더, 여러 프로그램이 함께 쓰는 폴더,
/// 그 상위 폴더는 절대 지우지 않는다. 관리자 권한 삭제는 Program Files·ProgramData 아래로만 한정한다.
/// </summary>
public sealed class LeftoverPolicy(KnownFolders folders)
{
    /// <summary>Program Files·ProgramData 바로 아래에 있는 공용 폴더 (그 자체는 지우지 않는다. 안의 특정 프로그램 폴더는 된다).</summary>
    private static readonly string[] SharedNames =
    [
        "Common Files", "Microsoft", "Microsoft Office", "Microsoft Update Health Tools", "Windows Defender", "Windows Defender Advanced Threat Protection",
        "Windows Mail", "Windows Media Player", "Windows NT", "Windows Photo Viewer", "Windows Portable Devices", "Windows Security",
        "Windows Sidebar", "WindowsApps", "WindowsPowerShell", "ModifiableWindowsApps", "Internet Explorer", "Reference Assemblies",
        "MSBuild", "dotnet", "Package Cache", "Packages", "regid.1991-06.com.microsoft", "ssh", "USOPrivate", "USOShared", "Intel", "NVIDIA Corporation",
        "Uninstall Information", "InstallShield Installation Information",
    ];

    private static readonly string[] ProfileFolders = ["Desktop", "Documents", "Downloads", "Pictures", "Music", "Videos", "OneDrive", "AppData", "Favorites", "Links", "Saved Games", "Contacts", "Searches"];

    public static LeftoverPolicy Default { get; } = new(KnownFolders.Current);

    /// <summary>지우면 안 되는 위치면 true (판단할 수 없는 경로 포함).</summary>
    public bool IsProtected(string path)
    {
        if (Normalize(path) is not { } full) return true;
        if (full.Length <= 3) return true; // 드라이브 루트

        if (IsSameOrInside(full, folders.Windows)) return true;

        var programRoots = new[] { folders.ProgramFiles, folders.ProgramFilesX86, folders.ProgramData };
        var protectedRoots = programRoots
            .Concat([folders.Users, folders.UserProfile, folders.LocalAppData, folders.RoamingAppData, ProgramsFolder,
                     Path.Combine(folders.LocalAppData, "Temp"), Path.Combine(folders.UserProfile, "AppData", "LocalLow")])
            .Concat(ProfileFolders.Select(f => Path.Combine(folders.UserProfile, f)))
            .Concat(programRoots.SelectMany(root => SharedNames.Select(n => Path.Combine(root, n))))
            .Where(p => p.Length > 0);

        // 보호 폴더 자신 또는 그 상위 폴더
        return protectedRoots.Any(root => Normalize(root) is { } r && IsSameOrInside(r, full));
    }

    /// <summary>관리자 권한으로 지워도 되는 폴더: 보호 대상이 아니고 Program Files·ProgramData 안.</summary>
    public bool CanDeleteElevated(string path)
        => !IsProtected(path) && Normalize(path) is { } full
           && new[] { folders.ProgramFiles, folders.ProgramFilesX86, folders.ProgramData }.Any(root => root.Length > 0 && IsStrictlyInside(full, root));

    /// <summary>
    /// 이 프로그램이 남겼을 폴더 후보: 설치 폴더, 그리고 설치 폴더를 모를 때를 대비해 제거 프로그램·아이콘이 있는 폴더
    /// (프로그램 폴더 안일 때만). 보호 폴더와 다른 후보 안에 든 폴더는 뺀다. 존재 여부는 보지 않는다.
    /// </summary>
    public IReadOnlyList<string> CandidateFolders(InstalledProgram program)
    {
        var candidates = new List<string>();
        if (program.InstallLocation is { } location) candidates.Add(location);

        foreach (var exe in new[] { UninstallCommand.For(program)?.FileName, IconFile(program.DisplayIcon) })
        {
            if (exe is null || Normalize(exe) is not { } full || Path.GetDirectoryName(full) is not { } dir) continue;
            var inProgramFolder = new[] { folders.ProgramFiles, folders.ProgramFilesX86, ProgramsFolder }
                .Any(root => root.Length > 0 && IsStrictlyInside(dir, root));
            if (inProgramFolder) candidates.Add(dir);
        }

        var result = new List<string>();
        foreach (var c in candidates.Select(Normalize).OfType<string>().Where(c => !IsProtected(c)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (result.Any(r => IsSameOrInside(c, r))) continue;
            result.RemoveAll(r => IsSameOrInside(r, c));
            result.Add(c);
        }

        return result;
    }

    private string ProgramsFolder => Path.Combine(folders.LocalAppData, "Programs");

    /// <summary>DisplayIcon 값(<c>"C:\a\b.exe",0</c>)에서 파일 경로.</summary>
    private static string? IconFile(string? icon)
    {
        if (string.IsNullOrWhiteSpace(icon)) return null;
        var text = icon.Trim();
        if (text.StartsWith('"')) return text.IndexOf('"', 1) is > 1 and var close ? text[1..close] : null;
        var comma = text.LastIndexOf(',');
        return comma > 0 ? text[..comma] : text;
    }

    /// <summary>절대 로컬 경로로 정규화 (끝 구분자 제거). 네트워크·상대 경로·잘못된 경로는 null.</summary>
    private static string? Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        try
        {
            var full = Path.GetFullPath(path);
            return full.Length > 3 ? full.TrimEnd('\\', '/') : full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsSameOrInside(string path, string root)
        => string.Equals(path.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) || IsStrictlyInside(path, root);

    private static bool IsStrictlyInside(string path, string root)
    {
        var prefix = root.TrimEnd('\\') + "\\";
        return path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}
