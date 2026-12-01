using System.Text.Json;
using SideBySide.Core.Settings;
using SideBySide.Core.Spaces;

namespace SideBySide.Core.Tests;

public class SpaceSettingsTests
{
    [Fact]
    public void Damaged_spaces_are_repaired_on_load()
    {
        using var d = new TempDir();
        var path = Path.Combine(d.Path, "settings.json");
        File.WriteAllText(path, """
            {
              "Version": 3,
              "Left": null,
              "Filter": null,
              "ActiveSpaceId": "a",
              "Spaces": [
                null,
                { "Id": "a", "Name": null, "Icon": null, "Left": null, "Right": { "Tabs": null }, "Filter": null, "Compare": null, "Diff": null },
                { "Id": "a", "Name": "dup", "Layout": 42, "Left": { "Tabs": ["C:\\x", null] } },
                { "Id": "", "Name": "empty" }
              ]
            }
            """);

        var s = new JsonSettingsStore(path).Load();
        var active = SpaceSettings.EnsureActive(s);

        Assert.Equal(3, s.Spaces.Count);
        Assert.Equal("a", active.Id);
        Assert.Equal(string.Empty, active.Name);
        Assert.Equal(string.Empty, active.Icon);
        Assert.Empty(active.Left.Tabs);
        Assert.Empty(active.Right.Tabs);
        Assert.True(active.Filter.IsEmpty);
        Assert.NotNull(active.Compare);
        Assert.NotNull(active.Diff);
        Assert.NotNull(s.Left);
        Assert.NotNull(s.Filter);

        var dup = s.Spaces[1];
        Assert.Equal("dup", dup.Name);
        Assert.NotEqual("a", dup.Id);
        Assert.Equal(SpaceLayout.Single, dup.Layout);
        Assert.Equal(@"C:\x", Assert.Single(dup.Left.Tabs));
        Assert.False(string.IsNullOrWhiteSpace(s.Spaces[2].Id));
        Assert.Equal(s.Spaces.Count, s.Spaces.Select(x => x.Id).Distinct().Count());

        // 같은 파일을 다시 읽어도 같은 Id (다른 창이 같은 Space로 알아본다)
        var again = new JsonSettingsStore(path).Load();
        SpaceSettings.Normalize(again);
        Assert.Equal(s.Spaces.Select(x => x.Id), again.Spaces.Select(x => x.Id));
    }

    [Fact]
    public void Default_space_has_fixed_id()
    {
        var s = new AppSettings();
        Assert.Equal(Space.DefaultId, SpaceSettings.EnsureActive(s).Id);
    }

    [Fact]
    public void Merge_keeps_spaces_added_by_another_window()
    {
        var a = Make("a");
        var baseline = SpaceSettings.Snapshots([a]);
        var other = Make("b");

        var merge = SpaceSettings.Merge([a], baseline, [Copy(a), other], activeId: "a");

        Assert.Equal(new[] { "a", "b" }, merge.Result.Select(s => s.Id));
        Assert.Equal("b", Assert.Single(merge.Added).Id);
    }

    [Fact]
    public void Merge_does_not_bring_back_space_deleted_here()
    {
        var a = Make("a");
        var b = Make("b");
        var baseline = SpaceSettings.Snapshots([a, b]);

        var merge = SpaceSettings.Merge([a], baseline, [Copy(a), Copy(b)], activeId: "a");

        Assert.Equal(new[] { "a" }, merge.Result.Select(s => s.Id));
        Assert.False(merge.HasChanges);
    }

    [Fact]
    public void Merge_drops_unchanged_space_deleted_elsewhere_but_keeps_changed_or_active()
    {
        var a = Make("a");
        var b = Make("b");
        var c = Make("c");
        var baseline = SpaceSettings.Snapshots([a, b, c]);
        c.Name = "changed here";

        var merge = SpaceSettings.Merge([a, b, c], baseline, [Make("other")], activeId: "a");

        Assert.Equal(new[] { "a", "c", "other" }, merge.Result.Select(s => s.Id));
        Assert.Equal("b", Assert.Single(merge.Removed).Id);
    }

    [Fact]
    public void Merge_takes_their_edit_only_when_unchanged_here()
    {
        var a = Make("a");
        var b = Make("b");
        var c = Make("c");
        var baseline = SpaceSettings.Snapshots([a, b, c]);
        var theirsB = Copy(b);
        theirsB.Name = "renamed elsewhere";
        var theirsC = Copy(c);
        theirsC.Name = "renamed elsewhere";
        c.Name = "renamed here";
        var theirsA = Copy(a);
        theirsA.Name = "renamed elsewhere";

        var merge = SpaceSettings.Merge([a, b, c], baseline, [theirsA, theirsB, theirsC], activeId: "a");

        var (mine, theirs) = Assert.Single(merge.Updated);
        Assert.Same(b, mine);
        Assert.Same(theirsB, theirs);
    }

    [Fact]
    public void Merge_without_spaces_on_disk_keeps_mine()
    {
        var a = Make("a");
        var merge = SpaceSettings.Merge([a], new Dictionary<string, string> { ["a"] = "old" }, [], activeId: "x");
        Assert.Same(a, Assert.Single(merge.Result));
        Assert.False(merge.HasChanges);
    }

    private static Space Make(string id) => new() { Id = id, Name = id, Left = new PaneState { Tabs = [@"C:\" + id] } };

    private static Space Copy(Space space)
        => JsonSerializer.Deserialize<Space>(SpaceSettings.Snapshot(space), JsonSettingsStore.JsonOptions)!;
}
