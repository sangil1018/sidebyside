using System.Text.Json;
using SideBySide.Modules.SystemCleaner;

namespace SideBySide.Modules.Tests;

public class InstalledProgramParserTests
{
    private static InstalledProgram? Parse(string key, Dictionary<string, object?> values, ProgramScope scope = ProgramScope.Machine)
        => ProgramParser.Parse(scope, key, name => values.TryGetValue(name, out var v) ? v : null);

    [Fact]
    public void Reads_display_values()
    {
        var p = Parse("Foo", new()
        {
            ["DisplayName"] = "Foo App",
            ["Publisher"] = "Foo Inc.",
            ["DisplayVersion"] = "1.2.3",
            ["InstallDate"] = "20240315",
            ["EstimatedSize"] = 2048, // KB
            ["InstallLocation"] = @"C:\Program Files\Foo\",
            ["UninstallString"] = @"""C:\Program Files\Foo\uninstall.exe"" /x",
        });

        Assert.NotNull(p);
        Assert.Equal("Foo App", p.Name);
        Assert.Equal("Foo Inc.", p.Publisher);
        Assert.Equal("1.2.3", p.Version);
        Assert.Equal(new DateTime(2024, 3, 15), p.InstallDate);
        Assert.Equal(2048L * 1024, p.SizeBytes);
        Assert.Equal(@"C:\Program Files\Foo", p.InstallLocation);
        Assert.Equal(@"Machine\Foo", p.Id);
    }

    [Theory]
    [InlineData("SystemComponent", 1)]
    [InlineData("ParentKeyName", "Office")]
    [InlineData("ReleaseType", "Security Update")]
    public void Skips_components_and_updates(string name, object value)
    {
        Assert.Null(Parse("X", new() { ["DisplayName"] = "X", ["UninstallString"] = "x.exe", [name] = value }));
    }

    [Fact]
    public void Skips_entries_without_name_or_way_to_uninstall()
    {
        Assert.Null(Parse("X", new() { ["UninstallString"] = "x.exe" }));
        Assert.Null(Parse("X", new() { ["DisplayName"] = "X" }));
        // MSI 항목은 제거 명령이 없어도 제품 코드(키 이름)로 지울 수 있다
        Assert.NotNull(Parse("{11111111-2222-3333-4444-555555555555}", new() { ["DisplayName"] = "M", ["WindowsInstaller"] = 1 }));
    }

    [Fact]
    public void Tolerates_bad_values()
    {
        var p = Parse("X", new() { ["DisplayName"] = "X", ["UninstallString"] = "x.exe", ["InstallDate"] = "soon", ["EstimatedSize"] = "big" });
        Assert.NotNull(p);
        Assert.Null(p.InstallDate);
        Assert.Null(p.SizeBytes);
    }
}

public class UninstallCommandTests
{
    private static InstalledProgram Program(string? uninstall, string key = "Foo", bool msi = false) => new()
    {
        Scope = ProgramScope.Machine,
        KeyName = key,
        Name = "Foo",
        UninstallString = uninstall,
        IsWindowsInstaller = msi,
    };

    [Theory]
    [InlineData(@"""C:\Program Files\Foo\unins000.exe"" /SILENT", @"C:\Program Files\Foo\unins000.exe", "/SILENT")]
    [InlineData(@"C:\Program Files\Foo\uninstall.exe --remove now", @"C:\Program Files\Foo\uninstall.exe", "--remove now")]
    [InlineData(@"C:\Tools\x.EXE", @"C:\Tools\x.EXE", "")]
    [InlineData(@"""C:\a b\u.exe""", @"C:\a b\u.exe", "")]
    public void Splits_executable_and_arguments(string text, string file, string args)
    {
        Assert.Equal(new UninstallCommand(file, args), UninstallCommand.For(Program(text)));
    }

    [Fact]
    public void Windows_installer_uses_remove_switch()
    {
        const string code = "{11111111-2222-3333-4444-555555555555}";
        Assert.Equal(new UninstallCommand("msiexec.exe", "/X" + code), UninstallCommand.For(Program("MsiExec.exe /I" + code)));
        Assert.Equal(new UninstallCommand("msiexec.exe", "/X" + code), UninstallCommand.For(Program(null, code, msi: true)));
    }

    [Fact]
    public void Nothing_to_run()
    {
        Assert.Null(UninstallCommand.For(Program(null)));
        Assert.Null(UninstallCommand.For(Program("   ")));
    }
}

public class LeftoverPolicyTests
{
    private static readonly KnownFolders Folders = new(
        Windows: @"C:\Windows",
        ProgramFiles: @"C:\Program Files",
        ProgramFilesX86: @"C:\Program Files (x86)",
        ProgramData: @"C:\ProgramData",
        Users: @"C:\Users",
        UserProfile: @"C:\Users\me",
        LocalAppData: @"C:\Users\me\AppData\Local",
        RoamingAppData: @"C:\Users\me\AppData\Roaming");

    private static LeftoverPolicy Policy => new(Folders);

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Windows\System32\drivers")]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"C:\Program Files\Common Files")]
    [InlineData(@"C:\Program Files (x86)\Microsoft")]
    [InlineData(@"C:\ProgramData")]
    [InlineData(@"C:\Users")]
    [InlineData(@"C:\Users\me")]
    [InlineData(@"C:\Users\me\AppData")]
    [InlineData(@"C:\Users\me\AppData\Local")]
    [InlineData(@"C:\Users\me\AppData\Local\Programs")]
    [InlineData(@"C:\Users\me\Documents")]
    [InlineData(@"\\server\share\app")]
    [InlineData(@"relative\app")]
    [InlineData(@"C:\Program Files\..\Windows")]
    public void Protects_system_and_shared_folders(string path) => Assert.True(Policy.IsProtected(path), path);

    [Theory]
    [InlineData(@"C:\Program Files\Foo")]
    [InlineData(@"C:\Program Files (x86)\Foo\bin")]
    [InlineData(@"C:\Program Files\Common Files\Foo")]
    [InlineData(@"C:\Users\me\AppData\Local\Programs\Foo")]
    [InlineData(@"D:\Games\Foo")]
    public void Allows_program_folders(string path) => Assert.False(Policy.IsProtected(path), path);

    [Theory]
    [InlineData(@"C:\Program Files\Foo", true)]
    [InlineData(@"C:\ProgramData\Foo", true)]
    [InlineData(@"C:\Users\me\AppData\Local\Programs\Foo", false)] // 사용자 폴더는 관리자 권한 없이 지운다
    [InlineData(@"D:\Games\Foo", false)]
    [InlineData(@"C:\Program Files", false)]
    public void Elevated_deletion_is_limited_to_program_roots(string path, bool allowed)
        => Assert.Equal(allowed, Policy.CanDeleteElevated(path));

    [Fact]
    public void Suggests_install_folder_and_uninstaller_folder_but_not_system_ones()
    {
        var program = new InstalledProgram
        {
            Scope = ProgramScope.Machine,
            KeyName = "Foo",
            Name = "Foo",
            InstallLocation = @"C:\Program Files\Foo",
            UninstallString = @"""C:\Program Files\Foo\uninst\u.exe""",
            DisplayIcon = @"""C:\Program Files (x86)\FooHelper\foo.exe"",0",
        };
        Assert.Equal([@"C:\Program Files\Foo", @"C:\Program Files (x86)\FooHelper"], Policy.CandidateFolders(program));

        var msi = new InstalledProgram
        {
            Scope = ProgramScope.Machine,
            KeyName = "{X}",
            Name = "M",
            UninstallString = @"MsiExec.exe /X{X}",
            DisplayIcon = @"C:\Windows\Installer\{X}\icon.ico",
        };
        Assert.Empty(Policy.CandidateFolders(msi));
    }
}

public class SystemCleanerElevatedTests
{
    /// <summary>
    /// 승격 작업은 요청을 다시 검사한다: 사용자 범위 키·경로가 든 키 이름은 거부하고, 폴더는 프로그램 폴더 안의 것만 지운다.
    /// 실제 시스템 폴더 대신 임시 폴더 안에 같은 배치를 만들어 확인한다.
    /// </summary>
    [Fact]
    public void Rejects_unsafe_keys_and_folders_and_deletes_only_program_folders()
    {
        using var d = new TempDir();
        string Dir(string name) => Directory.CreateDirectory(Path.Combine(d.Path, name)).FullName;
        var folders = new KnownFolders(
            Windows: Dir("Windows"),
            ProgramFiles: Dir("Program Files"),
            ProgramFilesX86: Dir("Program Files (x86)"),
            ProgramData: Dir("ProgramData"),
            Users: Dir("Users"),
            UserProfile: Dir(@"Users\me"),
            LocalAppData: Dir(@"Users\me\AppData\Local"),
            RoamingAppData: Dir(@"Users\me\AppData\Roaming"));
        var leftover = Dir(@"Program Files\Foo");
        File.WriteAllText(Path.Combine(leftover, "a.dll"), "x");
        var shared = Dir(@"Program Files\Common Files");
        var outside = Dir("Games");

        var request = new LeftoverRequest
        {
            Keys =
            [
                new LeftoverKey { Scope = ProgramScope.User, KeyName = "Foo" },
                new LeftoverKey { Scope = ProgramScope.Machine, KeyName = @"..\..\Run" },
                new LeftoverKey { Scope = ProgramScope.Machine32, KeyName = "" },
            ],
            Folders = [leftover, folders.Windows, folders.ProgramFiles, shared, folders.UserProfile, outside],
        };

        var json = SystemCleanerElevated.RemoveLeftovers(JsonSerializer.Serialize(request), new LeftoverPolicy(folders));
        var response = JsonSerializer.Deserialize<LeftoverResponse>(json)!;

        Assert.Equal([leftover], response.Removed);
        Assert.Empty(response.Failed);
        Assert.Equal(8, response.Rejected.Count);
        Assert.False(Directory.Exists(leftover));
        Assert.True(Directory.Exists(shared) && Directory.Exists(outside) && Directory.Exists(folders.UserProfile));
    }
}
