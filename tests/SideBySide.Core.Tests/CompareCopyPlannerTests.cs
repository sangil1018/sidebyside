using SideBySide.Core.Compare;
using SideBySide.Core.Filtering;

namespace SideBySide.Core.Tests;

public class CompareCopyPlannerTests
{
    private static readonly FilterSet NoFilter = FilterSet.Create(null, showHidden: true);
    private static readonly DateTime Old = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime New = new(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Plan_separates_newer_missing_and_not_newer_files()
    {
        using var src = new TempDir();
        using var dst = new TempDir();
        src.File("newer.txt", "source-new", New);
        dst.File("newer.txt", "target-old", Old);
        src.File("older.txt", "source-old", Old);
        dst.File("older.txt", "target-newer", New);
        src.File("sametime.txt", "aaa", Old);
        dst.File("sametime.txt", "bbbb", Old);
        src.File("same.txt", "same", Old);
        dst.File("same.txt", "same", Old);
        src.File("only.txt", "only", Old);

        var sources = new[] { "newer.txt", "older.txt", "sametime.txt", "same.txt", "only.txt" }.Select(n => Path.Combine(src.Path, n)).ToList();
        var plan = await CompareCopyPlanner.BuildAsync(sources, dst.Path, NoFilter, new CompareOptions());

        Assert.Equal(["newer.txt", "only.txt"], plan.Files.Select(f => Path.GetFileName(f.Source)).OrderBy(n => n));
        Assert.All(plan.Files, f => Assert.False(f.Forced));
        Assert.True(plan.Files.Single(f => f.Source.EndsWith("newer.txt")).Overwrites);
        Assert.False(plan.Files.Single(f => f.Source.EndsWith("only.txt")).Overwrites);

        // 내용이 같은 파일은 강제 대상에도 들지 않는다
        Assert.Equal(2, plan.NotNewer);
        Assert.Equal(["older.txt", "sametime.txt"], plan.NotNewerFiles.Select(f => Path.GetFileName(f.Source)).OrderBy(n => n));
        Assert.All(plan.NotNewerFiles, f => Assert.True(f.Overwrites && f.Forced));
    }

    [Fact]
    public async Task WithForced_moves_not_newer_files_into_the_copy_list()
    {
        using var src = new TempDir();
        using var dst = new TempDir();
        src.Dir("folder");
        dst.Dir("folder");
        src.File(@"folder\older.txt", "source-old", Old);
        dst.File(@"folder\older.txt", "target-newer", New);

        var plan = await CompareCopyPlanner.BuildAsync([Path.Combine(src.Path, "folder")], dst.Path, NoFilter, new CompareOptions());
        Assert.True(plan.IsEmpty);
        Assert.Equal(1, plan.NotNewer);

        var forced = plan.WithForced();
        Assert.False(forced.IsEmpty);
        Assert.Equal(0, forced.NotNewer);
        var file = Assert.Single(forced.Files);
        Assert.Equal(Path.Combine(dst.Path, "folder", "older.txt"), file.Target);
        Assert.True(file.Forced);
    }

    [Fact]
    public async Task Not_newer_files_record_target_snapshot_and_read_only()
    {
        using var src = new TempDir();
        using var dst = new TempDir();
        src.File("a.txt", "source", Old);
        var target = dst.File("a.txt", "target-newer", New);
        File.SetAttributes(target, FileAttributes.ReadOnly);
        try
        {
            var plan = await CompareCopyPlanner.BuildAsync([Path.Combine(src.Path, "a.txt")], dst.Path, NoFilter, new CompareOptions());

            var file = Assert.Single(plan.NotNewerFiles);
            Assert.Equal("target-newer".Length, file.ExpectedTargetSize);
            Assert.Equal(New, file.ExpectedTargetModifiedUtc);
            Assert.True(file.TargetReadOnly);
            Assert.Equal(1, plan.NotNewerReadOnly);
        }
        finally
        {
            File.SetAttributes(target, FileAttributes.Normal);
        }
    }

    /// <summary>대상이 심볼릭 링크면 강제 복사 후보에서 뺀다 (링크를 만들 권한이 없는 환경에서는 확인할 수 없어 끝낸다).</summary>
    [Fact]
    public async Task Linked_targets_are_excluded_from_force_copy()
    {
        using var src = new TempDir();
        using var dst = new TempDir();
        src.File("a.txt", "source", Old);
        var real = dst.File("real.txt", "target-newer", New);
        var link = Path.Combine(dst.Path, "a.txt");
        try
        {
            File.CreateSymbolicLink(link, real);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // 개발자 모드·관리자 권한이 없으면 심볼릭 링크를 만들 수 없다
        }

        var plan = await CompareCopyPlanner.BuildAsync([Path.Combine(src.Path, "a.txt")], dst.Path, NoFilter, new CompareOptions());

        Assert.Empty(plan.NotNewerFiles);
        Assert.Equal(1, plan.NotNewerLinks);
        Assert.Empty(plan.WithForced().Files);
    }
}
