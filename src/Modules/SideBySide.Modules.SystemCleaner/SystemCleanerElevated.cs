using System.Text.Json;
using SideBySide.Core.FileSystem;

namespace SideBySide.Modules.SystemCleaner;

/// <summary>관리자 권한으로 지울 흔적: 모든 사용자 범위의 Uninstall 키와 Program Files·ProgramData 안의 폴더.</summary>
public sealed class LeftoverRequest
{
    public List<LeftoverKey> Keys { get; set; } = [];

    public List<string> Folders { get; set; } = [];
}

public sealed class LeftoverKey
{
    public ProgramScope Scope { get; set; }

    public string KeyName { get; set; } = string.Empty;
}

public sealed class LeftoverResponse
{
    public List<string> Removed { get; set; } = [];

    public List<string> Failed { get; set; } = [];

    public List<string> Rejected { get; set; } = [];
}

/// <summary>
/// 관리자 권한 프로세스에서 실행되는 흔적 삭제. 요청을 그대로 믿지 않고 다시 검사한다:
/// 키는 HKLM Uninstall 바로 아래 이름만(HKCU는 승격 프로세스에서는 다른 사용자일 수 있어 받지 않는다),
/// 폴더는 <see cref="LeftoverPolicy.CanDeleteElevated"/>를 통과한 것만 지운다.
/// </summary>
public static class SystemCleanerElevated
{
    public const string Operation = "cleaner.leftovers";

    public static string RemoveLeftovers(string payload) => RemoveLeftovers(payload, LeftoverPolicy.Default);

    /// <summary>테스트용: 시스템 폴더 대신 가짜 폴더 배치로 규칙을 확인한다.</summary>
    internal static string RemoveLeftovers(string payload, LeftoverPolicy policy)
    {
        var request = JsonSerializer.Deserialize<LeftoverRequest>(payload) ?? new LeftoverRequest();
        var response = new LeftoverResponse();

        foreach (var folder in request.Folders.Distinct(StringComparer.OrdinalIgnoreCase).Take(32))
        {
            if (!policy.CanDeleteElevated(folder))
            {
                response.Rejected.Add(folder);
                continue;
            }

            TreeDeleter.Delete(folder);
            (Directory.Exists(folder) ? response.Failed : response.Removed).Add(folder);
        }

        foreach (var key in request.Keys.Take(32))
        {
            var label = key.Scope + "\\" + key.KeyName;
            if (key.Scope == ProgramScope.User || !ProgramRegistry.IsValidKeyName(key.KeyName))
            {
                response.Rejected.Add(label);
                continue;
            }

            (ProgramRegistry.Delete(key.Scope, key.KeyName) ? response.Removed : response.Failed).Add(label);
        }

        return JsonSerializer.Serialize(response);
    }
}
