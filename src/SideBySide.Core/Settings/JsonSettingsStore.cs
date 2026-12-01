using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SideBySide.Core.Settings;

public interface ISettingsStore
{
    AppSettings Load();

    void Save(AppSettings settings);
}

/// <summary>
/// JSON 파일 저장소. 손상된 파일은 .bak으로 옮기고 기본값으로 시작한다.
/// 저장은 임시 파일 → 교체 방식이라 쓰는 도중 종료되어도 기존 설정이 깨지지 않는다.
/// </summary>
public sealed class JsonSettingsStore(string path) : ISettingsStore
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    public string FilePath { get; } = path;

    /// <summary>평소 %APPDATA%\SideBySide\settings.json. <see cref="AppPaths.DataDirVariable"/>로 분리할 수 있다.</summary>
    public static string DefaultPath => AppPaths.SettingsFile;

    public AppSettings Load()
    {
        if (!File.Exists(FilePath)) return new AppSettings();

        try
        {
            var node = JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject ?? throw new JsonException("root is not an object");
            Migrate(node);
            return node.Deserialize<AppSettings>(JsonOptions) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException or InvalidOperationException)
        {
            TryBackupCorrupted();
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        settings.Version = AppSettings.CurrentVersion;
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(temp, FilePath, overwrite: true);
    }

    /// <summary>
    /// 버전별 단계적 마이그레이션. 새 버전 추가 예:
    /// <code>if (version &lt; 2) { node["NewName"] = node["OldName"]?.DeepClone(); node.Remove("OldName"); }</code>
    /// </summary>
    internal static void Migrate(JsonObject node)
    {
        var version = node["Version"]?.GetValue<int>() ?? 0;

        if (version < 1)
        {
            // v0(버전 필드 없음) → v1: 형식 동일, 버전만 기록
        }

        if (version < 2)
        {
            // v1 → v2: 모듈·포인트 색 추가. 새 필드는 기본값(모든 모듈 꺼짐, 기본 강조색)으로 채워진다
        }

        if (version < 3) MigrateSessionsToSpaces(node);

        // 모듈 데이터가 비정상적으로 크면 그 모듈 데이터만 버린다 (다른 설정은 유지)
        if (node["Modules"] is JsonObject modules)
        {
            foreach (var (_, module) in modules)
            {
                if (module is JsonObject m && m["Data"] is { } data && data.ToJsonString().Length > ModuleSettings.MaxDataLength)
                    m.Remove("Data");
            }
        }

        node["Version"] = AppSettings.CurrentVersion;
    }

    /// <summary>
    /// v2 → v3: 저장된 비교 세션을 Space로 바꾼다.
    /// 지금 화면 상태(최상위 탭·창 구성·필터·비교 조건)로 "기본" Space를 먼저 만들어 활성으로 두고,
    /// 각 세션은 좌/우 탭이 하나씩인 비교 Space가 된다.
    /// </summary>
    private static void MigrateSessionsToSpaces(JsonObject node)
    {
        if (node["Spaces"] is JsonArray { Count: > 0 })
        {
            node.Remove("Sessions");
            return;
        }

        var english = string.Equals(node["Language"]?.ToString(), nameof(AppLanguage.English), StringComparison.OrdinalIgnoreCase);
        var dual = node["DualPane"]?.GetValue<bool>() ?? false;
        var compare = dual && (node["CompareMode"]?.GetValue<bool>() ?? false);
        // Id는 고정값: 아직 v2인 파일을 다른 창이 다시 변환해도 같은 Space로 알아본다 (여러 창 병합)
        var defaultId = Spaces.Space.DefaultId;
        var spaces = new JsonArray
        {
            new JsonObject
            {
                ["Id"] = defaultId,
                ["Name"] = english ? "Default" : "기본",
                ["Icon"] = string.Empty,
                ["Layout"] = (compare ? Spaces.SpaceLayout.Compare : dual ? Spaces.SpaceLayout.Dual : Spaces.SpaceLayout.Single).ToString(),
                ["Left"] = node["Left"]?.DeepClone(),
                ["Right"] = node["Right"]?.DeepClone(),
                ["Filter"] = node["Filter"]?.DeepClone(),
                ["Compare"] = node["Compare"]?.DeepClone(),
                ["Diff"] = node["Diff"]?.DeepClone(),
                ["ShowDifferencesOnly"] = node["ShowDifferencesOnly"]?.DeepClone() ?? false,
            },
        };

        if (node["Sessions"] is JsonArray sessions)
        {
            var index = 0;
            foreach (var session in sessions.OfType<JsonObject>())
            {
                index++;
                spaces.Add(new JsonObject
                {
                    ["Id"] = $"session-{index}",
                    ["Name"] = session["Name"]?.DeepClone() ?? string.Empty,
                    ["Icon"] = string.Empty,
                    ["Layout"] = nameof(Spaces.SpaceLayout.Compare),
                    ["Left"] = new JsonObject { ["Tabs"] = new JsonArray(session["LeftPath"]?.DeepClone()), ["ActiveTab"] = 0 },
                    ["Right"] = new JsonObject { ["Tabs"] = new JsonArray(session["RightPath"]?.DeepClone()), ["ActiveTab"] = 0 },
                    ["Filter"] = session["Filter"]?.DeepClone(),
                    ["Compare"] = session["Compare"]?.DeepClone(),
                    ["Diff"] = session["Diff"]?.DeepClone(),
                    ["ShowDifferencesOnly"] = session["ShowDifferencesOnly"]?.DeepClone() ?? false,
                });
            }
        }

        // null 값(원본에 없던 항목)은 기본값으로 채워지도록 뺀다
        foreach (var space in spaces.OfType<JsonObject>())
        {
            foreach (var key in space.Where(kv => kv.Value is null).Select(kv => kv.Key).ToList()) space.Remove(key);
        }

        node["Spaces"] = spaces;
        node["ActiveSpaceId"] = defaultId;
        node.Remove("Sessions");
    }

    private void TryBackupCorrupted()
    {
        try { File.Copy(FilePath, FilePath + ".bak", overwrite: true); }
        catch (IOException) { /* 백업 실패는 무시 */ }
    }
}
