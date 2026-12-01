using System.Text.Json;
using SideBySide.Core.Compare;
using SideBySide.Core.Diff;
using SideBySide.Core.Filtering;
using SideBySide.Core.Localization;
using SideBySide.Core.Settings;

namespace SideBySide.Core.Spaces;

/// <summary>Space의 창 구성: 한 창, 두 창, 두 창 비교.</summary>
public enum SpaceLayout
{
    Single,
    Dual,
    Compare,
}

/// <summary>
/// 작업 공간 하나: 창 구성, 좌/우 탭, 필터, 비교 조건을 함께 묶어 둔다.
/// 항상 하나의 Space가 활성이고, 전환·종료할 때 현재 상태가 활성 Space에 기록된다.
/// </summary>
public sealed class Space
{
    public string Id { get; set; } = NewId();

    public string Name { get; set; } = string.Empty;

    /// <summary>Segoe 글리프. 비우면 창 구성에 맞는 기본 아이콘.</summary>
    public string Icon { get; set; } = string.Empty;

    public SpaceLayout Layout { get; set; }

    public PaneState Left { get; set; } = new();

    public PaneState Right { get; set; } = new();

    public FilterSettings Filter { get; set; } = FilterSettings.None;

    public CompareOptions Compare { get; set; } = new();

    public DiffOptions Diff { get; set; } = new();

    public bool ShowDifferencesOnly { get; set; }

    /// <summary>현재 상태로 처음 만든 "기본" Space의 Id. 여러 창·마이그레이션 반복에서 같은 Space로 알아보도록 고정한다.</summary>
    public const string DefaultId = "default";

    public static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>Id를 뺀 내용을 다른 Space에서 가져온다 (다른 창이 바꾼 내용 반영).</summary>
    public void CopyFrom(Space other)
    {
        Name = other.Name;
        Icon = other.Icon;
        Layout = other.Layout;
        Left = Copy(other.Left);
        Right = Copy(other.Right);
        Filter = other.Filter;
        Compare = other.Compare;
        Diff = other.Diff;
        ShowDifferencesOnly = other.ShowDifferencesOnly;
    }

    /// <summary>새 Id로 복제 (탭 목록은 깊은 복사).</summary>
    public Space Clone(string name) => new()
    {
        Name = name,
        Icon = Icon,
        Layout = Layout,
        Left = Copy(Left),
        Right = Copy(Right),
        Filter = Filter,
        Compare = Compare,
        Diff = Diff,
        ShowDifferencesOnly = ShowDifferencesOnly,
    };

    public static PaneState Copy(PaneState state) => new() { Tabs = state.Tabs.ToList(), ActiveTab = state.ActiveTab };

    public static SpaceLayout LayoutOf(bool dualPane, bool compareMode)
        => !dualPane ? SpaceLayout.Single : compareMode ? SpaceLayout.Compare : SpaceLayout.Dual;
}

/// <summary>설정의 Space 목록을 다루는 도우미.</summary>
public static class SpaceSettings
{
    /// <summary>
    /// Space가 하나도 없으면 현재 최상위 상태(탭·창 구성·필터·비교 조건)로 "기본" Space를 만들고,
    /// 활성 Space Id가 목록에 없으면 첫 Space를 활성으로 한다. 활성 Space를 돌려준다.
    /// </summary>
    public static Space EnsureActive(AppSettings settings)
    {
        Normalize(settings);
        if (settings.Spaces.Count == 0)
        {
            settings.Spaces.Add(new Space
            {
                Id = Space.DefaultId,
                Name = L.T("기본"),
                Layout = Space.LayoutOf(settings.DualPane, settings.CompareMode),
                Left = Space.Copy(settings.Left),
                Right = Space.Copy(settings.Right),
                Filter = settings.Filter,
                Compare = settings.Compare,
                Diff = settings.Diff,
                ShowDifferencesOnly = settings.ShowDifferencesOnly,
            });
        }

        var active = settings.Spaces.FirstOrDefault(s => s.Id == settings.ActiveSpaceId) ?? settings.Spaces[0];
        settings.ActiveSpaceId = active.Id;
        return active;
    }

    /// <summary>Space 상태를 최상위 설정(현재 화면 상태)에 옮긴다. 시작할 때와 전환할 때 쓴다.</summary>
    public static void CopyToCurrent(Space space, AppSettings settings)
    {
        settings.DualPane = space.Layout != SpaceLayout.Single;
        settings.CompareMode = space.Layout == SpaceLayout.Compare;
        settings.Left = Space.Copy(space.Left);
        settings.Right = Space.Copy(space.Right);
        settings.Filter = space.Filter;
        settings.Compare = space.Compare;
        settings.Diff = space.Diff;
        settings.ShowDifferencesOnly = space.ShowDifferencesOnly;
    }

    /// <summary>
    /// 손으로 고쳤거나 일부가 깨진 설정에서도 시작할 수 있도록 Space 목록과 현재 화면 상태를 정리한다.
    /// null 항목은 빼고, 빠진 값은 기본값으로 채우고, 비었거나 겹치는 Id는 새로 붙인다.
    /// 새 Id는 목록 위치로 정해져 같은 파일을 다시 읽어도 같은 Id가 된다 (여러 창 병합이 같은 Space로 알아보게).
    /// </summary>
    public static void Normalize(AppSettings settings)
    {
        settings.Left = Clean(settings.Left);
        settings.Right = Clean(settings.Right);
        settings.Filter = Clean(settings.Filter);
        settings.Compare ??= new CompareOptions();
        settings.Diff ??= new DiffOptions();
        settings.ActiveSpaceId ??= string.Empty;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var spaces = new List<Space>();
        var index = 0;
        foreach (var space in settings.Spaces ?? [])
        {
            index++;
            if (space is null) continue;
            if (string.IsNullOrWhiteSpace(space.Id) || seen.Contains(space.Id))
            {
                var baseId = string.IsNullOrWhiteSpace(space.Id) ? "space" : space.Id;
                var n = index;
                while (seen.Contains($"{baseId}-{n}")) n++;
                space.Id = $"{baseId}-{n}";
            }

            seen.Add(space.Id);
            space.Name ??= string.Empty;
            space.Icon ??= string.Empty;
            if (!Enum.IsDefined(space.Layout)) space.Layout = SpaceLayout.Single;
            space.Left = Clean(space.Left);
            space.Right = Clean(space.Right);
            space.Filter = Clean(space.Filter);
            space.Compare ??= new CompareOptions();
            space.Diff ??= new DiffOptions();
            spaces.Add(space);
        }

        settings.Spaces = spaces;
    }

    /// <summary>병합 기준점: Space Id → 내용(JSON). 내용이 같으면 그 창에서 바꾸지 않은 것이다.</summary>
    public static Dictionary<string, string> Snapshots(IEnumerable<Space> spaces)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var space in spaces) result.TryAdd(space.Id, Snapshot(space));
        return result;
    }

    public static string Snapshot(Space space) => JsonSerializer.Serialize(space, JsonSettingsStore.JsonOptions);

    /// <summary>
    /// 여러 창이 같은 설정 파일을 쓸 때 저장 직전 3방향 병합.
    /// <paramref name="baseline"/>은 이 창이 마지막으로 파일과 맞춘 상태, <paramref name="theirs"/>는 지금 파일 내용이다.
    /// <list type="bullet">
    /// <item>양쪽에 있는 Space: 이 창이 바꾸지 않았고 활성이 아니면 파일 쪽 내용을 따른다 (그 외에는 이 창 내용).</item>
    /// <item>파일에만 있는 Space: 기준점에 없으면 다른 창이 만든 것이라 추가, 기준점에 있으면 이 창이 지운 것이라 버린다.</item>
    /// <item>이 창에만 있는 Space: 기준점에 있고 이 창이 바꾸지 않았고 활성이 아니면 다른 창이 지운 것이라 뺀다.</item>
    /// </list>
    /// 파일에 Space가 하나도 없으면(새 설치·읽기 실패) 병합하지 않는다.
    /// </summary>
    public static SpaceMerge Merge(IReadOnlyList<Space> mine, IReadOnlyDictionary<string, string> baseline, IReadOnlyList<Space> theirs, string activeId)
    {
        var merge = new SpaceMerge();
        if (theirs.Count == 0)
        {
            merge.Result.AddRange(mine);
            return merge;
        }

        var theirsById = new Dictionary<string, Space>(StringComparer.Ordinal);
        foreach (var space in theirs) theirsById.TryAdd(space.Id, space);
        var mineIds = new HashSet<string>(mine.Select(s => s.Id), StringComparer.Ordinal);

        foreach (var space in mine)
        {
            var known = baseline.TryGetValue(space.Id, out var before);
            var changedHere = !known || before != Snapshot(space);
            var isActive = space.Id == activeId;
            if (theirsById.TryGetValue(space.Id, out var other))
            {
                if (!changedHere && !isActive && Snapshot(other) != before) merge.Updated.Add((space, other));
                merge.Result.Add(space);
            }
            else if (known && !changedHere && !isActive)
            {
                merge.Removed.Add(space);
            }
            else
            {
                merge.Result.Add(space);
            }
        }

        foreach (var space in theirsById.Values)
        {
            if (mineIds.Contains(space.Id) || baseline.ContainsKey(space.Id)) continue;
            merge.Added.Add(space);
            merge.Result.Add(space);
        }

        return merge;
    }

    private static PaneState Clean(PaneState? pane)
    {
        pane ??= new PaneState();
        pane.Tabs = (pane.Tabs ?? []).Where(t => t is not null).ToList();
        return pane;
    }

    private static FilterSettings Clean(FilterSettings? filter)
        => filter is null ? FilterSettings.None : filter with
        {
            Name = filter.Name ?? string.Empty,
            Exclude = filter.Exclude ?? string.Empty,
            Include = filter.Include ?? string.Empty,
        };

    /// <summary>"Space 2"처럼 겹치지 않는 새 이름.</summary>
    public static string NextName(AppSettings settings)
    {
        for (var n = settings.Spaces.Count + 1; ; n++)
        {
            var name = L.F("Space {0}", n);
            if (!settings.Spaces.Any(s => s.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase))) return name;
        }
    }
}

/// <summary><see cref="SpaceSettings.Merge"/> 결과. <see cref="Updated"/>는 이 창 Space에 파일 쪽 내용을 덮어써야 하는 쌍이다.</summary>
public sealed class SpaceMerge
{
    public List<Space> Result { get; } = [];

    public List<Space> Added { get; } = [];

    public List<Space> Removed { get; } = [];

    public List<(Space Mine, Space Theirs)> Updated { get; } = [];

    public bool HasChanges => Added.Count > 0 || Removed.Count > 0 || Updated.Count > 0;
}
