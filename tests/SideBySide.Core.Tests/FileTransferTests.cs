using SideBySide.Core.FileSystem;

namespace SideBySide.Core.Tests;

public class FileTransferTests
{
    private static readonly DateTime OldTime = new(2020, 5, 6, 7, 8, 9, DateTimeKind.Utc);

    private static Func<TransferConflict, Task<ConflictChoice>> Always(ConflictChoice choice, List<TransferConflict>? seen = null)
        => c =>
        {
            seen?.Add(c);
            return Task.FromResult(choice);
        };

    private sealed class SyncProgress(List<TransferProgress> list) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => list.Add(value);
    }

    [Fact]
    public async Task Copies_tree_and_preserves_timestamps()
    {
        using var d = new TempDir();
        d.File("src/a.txt", "aaa", OldTime);
        d.File("src/sub/b.txt", "bb", OldTime);
        var dest = d.Dir("dest");
        var progress = new List<TransferProgress>();

        var result = await FileTransfer.RunAsync(TransferKind.Copy, [Path.Combine(d.Path, "src")], dest, Always(ConflictChoice.Skip), new SyncProgress(progress));

        Assert.False(result.Cancelled);
        Assert.Empty(result.Errors);
        Assert.Equal(2, result.FilesProcessed);
        Assert.Equal("bb", File.ReadAllText(Path.Combine(dest, "src", "sub", "b.txt")));
        Assert.Equal(OldTime, File.GetLastWriteTimeUtc(Path.Combine(dest, "src", "a.txt")));
        Assert.True(File.Exists(Path.Combine(d.Path, "src", "a.txt")));
        var item = Assert.Single(result.Items);
        Assert.True(item.CreatedNew);

        Assert.Equal(5, progress[^1].BytesTotal);
        Assert.Equal(5, progress[^1].BytesDone);
        Assert.Equal(1.0, progress[^1].Fraction);
        for (int i = 1; i < progress.Count; i++) Assert.True(progress[i].BytesDone >= progress[i - 1].BytesDone);
    }

    [Fact]
    public async Task Large_file_streams_with_progress()
    {
        using var d = new TempDir();
        var big = Path.Combine(d.Path, "big.bin");
        var data = new byte[9 * 1024 * 1024];
        new Random(1).NextBytes(data);
        File.WriteAllBytes(big, data);
        File.SetLastWriteTimeUtc(big, OldTime);
        var dest = d.Dir("dest");
        var progress = new List<TransferProgress>();

        await FileTransfer.RunAsync(TransferKind.Copy, [big], dest, Always(ConflictChoice.Skip), new SyncProgress(progress));

        Assert.Equal(data, File.ReadAllBytes(Path.Combine(dest, "big.bin")));
        Assert.Equal(OldTime, File.GetLastWriteTimeUtc(Path.Combine(dest, "big.bin")));
        Assert.Equal(data.Length, progress[^1].BytesDone);
    }

    [Theory]
    [InlineData(ConflictChoice.Overwrite, "new", "a.txt")]
    [InlineData(ConflictChoice.Skip, "old", "a.txt")]
    [InlineData(ConflictChoice.KeepBoth, "old", "a (2).txt")]
    public async Task Conflicts(ConflictChoice choice, string expectedOriginal, string expectedNewFile)
    {
        using var d = new TempDir();
        var src = d.File("src/a.txt", "new");
        d.File("dest/a.txt", "old");
        var dest = Path.Combine(d.Path, "dest");
        var seen = new List<TransferConflict>();

        var result = await FileTransfer.RunAsync(TransferKind.Copy, [src], dest, Always(choice, seen));

        var conflict = Assert.Single(seen);
        Assert.True(conflict.CanOverwrite);
        Assert.Equal(3, conflict.SourceSize);
        Assert.Equal(expectedOriginal, File.ReadAllText(Path.Combine(dest, "a.txt")));
        if (choice != ConflictChoice.Skip) Assert.Equal("new", File.ReadAllText(Path.Combine(dest, expectedNewFile)));
        Assert.Equal(choice == ConflictChoice.Skip ? 1 : 0, result.Skipped);
    }

    [Fact]
    public async Task Cancel_choice_stops_transfer()
    {
        using var d = new TempDir();
        var a = d.File("src/a.txt", "1");
        var b = d.File("src/b.txt", "2");
        d.File("dest/a.txt", "x");
        var dest = Path.Combine(d.Path, "dest");

        var result = await FileTransfer.RunAsync(TransferKind.Copy, [a, b], dest, Always(ConflictChoice.Cancel));

        Assert.True(result.Cancelled);
        Assert.False(File.Exists(Path.Combine(dest, "b.txt")));
    }

    [Fact]
    public async Task Copy_into_same_folder_creates_copy_names()
    {
        using var d = new TempDir();
        var file = d.File("a.txt", "1");
        var dir = d.Dir("folder");

        var first = await FileTransfer.RunAsync(TransferKind.Copy, [file, dir], d.Path, Always(ConflictChoice.Skip));
        var second = await FileTransfer.RunAsync(TransferKind.Copy, [file], d.Path, Always(ConflictChoice.Skip));

        Assert.True(File.Exists(Path.Combine(d.Path, "a - 복사본.txt")));
        Assert.True(Directory.Exists(Path.Combine(d.Path, "folder - 복사본")));
        Assert.Equal(Path.Combine(d.Path, "a - 복사본 (2).txt"), Assert.Single(second.Items).Destination);
        Assert.All(first.Items, i => Assert.True(i.CreatedNew));
    }

    [Fact]
    public async Task Move_merges_into_existing_folder_and_removes_source()
    {
        using var d = new TempDir();
        d.File("src/data/a.txt", "a");
        d.File("src/data/sub/b.txt", "b");
        d.File("dest/data/existing.txt", "e");
        var dest = Path.Combine(d.Path, "dest");

        var result = await FileTransfer.RunAsync(TransferKind.Move, [Path.Combine(d.Path, "src", "data")], dest, Always(ConflictChoice.Skip));

        Assert.Empty(result.Errors);
        Assert.False(Directory.Exists(Path.Combine(d.Path, "src", "data")));
        Assert.True(File.Exists(Path.Combine(dest, "data", "a.txt")));
        Assert.True(File.Exists(Path.Combine(dest, "data", "sub", "b.txt")));
        Assert.True(File.Exists(Path.Combine(dest, "data", "existing.txt")));
        Assert.False(Assert.Single(result.Items).CreatedNew);
    }

    /// <summary>Windows는 아이콘 등을 꾸민 폴더에 읽기 전용 속성을 붙인다. 내용만 옮기고 빈 폴더를 남기면 안 된다.</summary>
    [Fact]
    public async Task Move_removes_read_only_source_folders_after_merging()
    {
        using var d = new TempDir();
        d.File("src/data/a.txt", "a");
        d.File("src/data/sub/b.txt", "b");
        d.Dir("dest/data/sub");
        var source = Path.Combine(d.Path, "src", "data");
        var dest = Path.Combine(d.Path, "dest");
        File.SetAttributes(Path.Combine(source, "sub"), FileAttributes.Directory | FileAttributes.ReadOnly);
        File.SetAttributes(source, FileAttributes.Directory | FileAttributes.ReadOnly);

        var result = await FileTransfer.RunAsync(TransferKind.Move, [source], dest, Always(ConflictChoice.Skip));

        Assert.Empty(result.Errors);
        Assert.False(Directory.Exists(source));
        Assert.True(File.Exists(Path.Combine(dest, "data", "sub", "b.txt")));
    }

    /// <summary>건너뛴 파일이 남은 폴더는 지우지 않고, 속성도 건드리지 않는다.</summary>
    [Fact]
    public async Task Move_keeps_read_only_source_folder_when_something_was_skipped()
    {
        using var d = new TempDir();
        d.File("src/data/a.txt", "mine");
        d.File("dest/data/a.txt", "theirs");
        var source = Path.Combine(d.Path, "src", "data");
        File.SetAttributes(source, FileAttributes.Directory | FileAttributes.ReadOnly);

        await FileTransfer.RunAsync(TransferKind.Move, [source], Path.Combine(d.Path, "dest"), Always(ConflictChoice.Skip));

        Assert.Equal("mine", File.ReadAllText(Path.Combine(source, "a.txt")));
        Assert.True(File.GetAttributes(source).HasFlag(FileAttributes.ReadOnly));
        File.SetAttributes(source, FileAttributes.Directory);
    }

    [Fact]
    public async Task Move_whole_folder_on_same_volume()
    {
        using var d = new TempDir();
        d.File("src/data/a.txt", "a");
        var dest = d.Dir("dest");

        var result = await FileTransfer.RunAsync(TransferKind.Move, [Path.Combine(d.Path, "src", "data")], dest, Always(ConflictChoice.Skip));

        Assert.Equal(1, result.FilesProcessed);
        Assert.True(File.Exists(Path.Combine(dest, "data", "a.txt")));
        Assert.False(Directory.Exists(Path.Combine(d.Path, "src", "data")));
    }

    [Fact]
    public async Task Refuses_copy_into_itself()
    {
        using var d = new TempDir();
        var src = d.Dir("src");
        var inner = d.Dir("src/inner");

        var result = await FileTransfer.RunAsync(TransferKind.Copy, [src], inner, Always(ConflictChoice.Skip));

        Assert.Single(result.Errors);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task Cancellation_token_removes_partial_file()
    {
        using var d = new TempDir();
        var big = Path.Combine(d.Path, "big.bin");
        File.WriteAllBytes(big, new byte[16 * 1024 * 1024]);
        var dest = d.Dir("dest");
        using var cts = new CancellationTokenSource();
        var cancelling = new CancelAfterFirst(cts);

        // 매 버퍼마다 보고하게 해서 "첫 1MB를 쓴 뒤 취소"가 디스크 속도와 무관하게 일어나도록
        var interval = FileTransfer.ReportIntervalMs;
        FileTransfer.ReportIntervalMs = 0;
        TransferResult result;
        try
        {
            result = await FileTransfer.RunAsync(TransferKind.Copy, [big], dest, Always(ConflictChoice.Skip), cancelling, cts.Token);
        }
        finally
        {
            FileTransfer.ReportIntervalMs = interval;
        }

        Assert.True(result.Cancelled);
        Assert.False(File.Exists(Path.Combine(dest, "big.bin")));
    }

    /// <summary>덮어쓰는 도중 취소(=실패)돼도 기존 대상 파일은 그대로 남고, 임시 파일도 남지 않는다.</summary>
    [Fact]
    public async Task Cancelled_overwrite_keeps_existing_target()
    {
        using var d = new TempDir();
        var big = Path.Combine(d.Path, "big.bin");
        File.WriteAllBytes(big, new byte[16 * 1024 * 1024]);
        var dest = d.Dir("dest");
        var target = d.File("dest/big.bin", "precious", OldTime);
        using var cts = new CancellationTokenSource();

        var interval = FileTransfer.ReportIntervalMs;
        FileTransfer.ReportIntervalMs = 0;
        TransferResult result;
        try
        {
            result = await FileTransfer.RunAsync(TransferKind.Copy, [big], dest, Always(ConflictChoice.Overwrite), new CancelAfterFirst(cts), cts.Token);
        }
        finally
        {
            FileTransfer.ReportIntervalMs = interval;
        }

        Assert.True(result.Cancelled);
        Assert.Equal("precious", File.ReadAllText(target));
        Assert.Equal(["big.bin"], Directory.GetFiles(dest).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Overwrite_replaces_read_only_target_without_leftovers()
    {
        using var d = new TempDir();
        var src = d.File("src/a.txt", "new", OldTime);
        var dest = d.Dir("dest");
        var target = d.File("dest/a.txt", "old");
        File.SetAttributes(target, FileAttributes.ReadOnly);

        var result = await FileTransfer.CopyFilesAsync([(src, target)], [], dest, Always(ConflictChoice.Overwrite));

        Assert.Empty(result.Errors);
        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal(OldTime, File.GetLastWriteTimeUtc(target));
        Assert.Equal(["a.txt"], Directory.GetFiles(dest).Select(Path.GetFileName));
        File.SetAttributes(target, FileAttributes.Normal);
    }

    [Fact]
    public async Task Backup_keeps_original_and_restore_puts_it_back()
    {
        using var d = new TempDir();
        var src = d.File("src/a.txt", "forced", OldTime);
        var other = d.File("src/b.txt", "normal", OldTime);
        var dest = d.Dir("dest");
        var target = d.File("dest/a.txt", "original-newer", new DateTime(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetAttributes(target, FileAttributes.ReadOnly);
        var otherTarget = d.File("dest/b.txt", "not-backed-up");
        var backup = new OverwriteBackup(Path.Combine(d.Path, "backup"), [target]);

        var result = await FileTransfer.CopyFilesAsync([(src, target), (other, otherTarget)], [], dest, Always(ConflictChoice.Overwrite), backup: backup);

        Assert.Empty(result.Errors);
        Assert.Equal("forced", File.ReadAllText(target));
        Assert.Equal("normal", File.ReadAllText(otherTarget));
        var entry = Assert.Single(backup.Entries); // 백업 대상만 백업한다
        Assert.Equal("original-newer", File.ReadAllText(entry.BackupPath));

        Assert.Empty(backup.Restore());
        Assert.Equal("original-newer", File.ReadAllText(target));
        Assert.True(File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly));
        Assert.False(Directory.Exists(backup.Folder)); // 다 되돌리면 백업 폴더도 지운다
        File.SetAttributes(target, FileAttributes.Normal);
    }

    [Fact]
    public async Task Restore_skips_target_changed_after_overwrite()
    {
        using var d = new TempDir();
        var src = d.File("src/a.txt", "forced", OldTime);
        var dest = d.Dir("dest");
        var target = d.File("dest/a.txt", "original");
        var backup = new OverwriteBackup(Path.Combine(d.Path, "backup"), [target]);
        await FileTransfer.CopyFilesAsync([(src, target)], [], dest, Always(ConflictChoice.Overwrite), backup: backup);

        // 덮어쓴 뒤 누군가 다시 고침 → 그 변경을 지키기 위해 되돌리지 않는다
        File.WriteAllText(target, "edited later");
        Assert.Equal([Path.GetFullPath(target)], backup.Restore());
        Assert.Equal("edited later", File.ReadAllText(target));
        Assert.True(File.Exists(Assert.Single(backup.Entries).BackupPath));
    }

    [Fact]
    public void Purge_removes_only_old_backup_folders()
    {
        using var d = new TempDir();
        var root = d.Dir("backup");
        var old = d.Dir("backup/old");
        d.File("backup/old/0/a.txt", "x");
        Directory.SetCreationTimeUtc(old, DateTime.UtcNow.AddDays(-10));
        var recent = d.Dir("backup/recent");

        OverwriteBackup.Purge(root, TimeSpan.FromDays(7));

        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(recent));
    }

    private sealed class CancelAfterFirst(CancellationTokenSource cts) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value)
        {
            if (value.BytesDone > 0) cts.Cancel();
        }
    }
}
