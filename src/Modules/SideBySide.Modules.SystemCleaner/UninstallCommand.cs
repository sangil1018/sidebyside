using System.Text.RegularExpressions;

namespace SideBySide.Modules.SystemCleaner;

/// <summary>제거 프로그램 실행 명령 (실행 파일 + 인수).</summary>
public sealed partial record UninstallCommand(string FileName, string Arguments)
{
    [GeneratedRegex(@"\{[0-9A-Fa-f\-]{36}\}")]
    private static partial Regex ProductCodeIn();

    /// <summary>
    /// 등록된 제거 명령을 실행 파일과 인수로 나눈다. Windows Installer 항목은 설치(/I)가 아니라 제거(/X)로 바꾼다.
    /// 실행할 것이 없으면 null.
    /// </summary>
    public static UninstallCommand? For(InstalledProgram program)
    {
        var text = program.UninstallString?.Trim() ?? string.Empty;
        var isMsiexec = text.Contains("msiexec", StringComparison.OrdinalIgnoreCase);
        if (isMsiexec || (text.Length == 0 && program.IsWindowsInstaller))
        {
            var code = ProductCodeIn().Match(text) is { Success: true } m ? m.Value
                : ProgramParser.IsProductCode(program.KeyName) ? program.KeyName
                : null;
            return code is null ? null : new UninstallCommand("msiexec.exe", "/X" + code);
        }

        if (text.Length == 0) return null;

        if (text[0] == '"')
        {
            var close = text.IndexOf('"', 1);
            if (close < 0) return new UninstallCommand(text.Trim('"'), string.Empty);
            return new UninstallCommand(text[1..close], text[(close + 1)..].Trim());
        }

        // 따옴표 없이 공백 든 경로: 첫 ".exe"까지를 실행 파일로 본다
        var exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exe > 0) return new UninstallCommand(text[..(exe + 4)], text[(exe + 4)..].Trim());

        var space = text.IndexOf(' ');
        return space < 0 ? new UninstallCommand(text, string.Empty) : new UninstallCommand(text[..space], text[(space + 1)..].Trim());
    }
}
