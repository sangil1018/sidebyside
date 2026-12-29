using System.Text;
using SideBySide.Core.FileSystem;
using SideBySide.Core.RecycleBin;

namespace SideBySide.Core.Tests;

public class RecycleBinTests
{
    private static byte[] IndexV2(string path, DateTime deletedUtc, long size)
    {
        var chars = path + "\0";
        var bytes = new List<byte>();
        bytes.AddRange(BitConverter.GetBytes(2L));
        bytes.AddRange(BitConverter.GetBytes(size));
        bytes.AddRange(BitConverter.GetBytes(deletedUtc.ToFileTimeUtc()));
        bytes.AddRange(BitConverter.GetBytes(chars.Length));
        bytes.AddRange(Encoding.Unicode.GetBytes(chars));
        return [.. bytes];
    }

    private static byte[] IndexV1(string path, DateTime deletedUtc)
    {
        var bytes = new byte[24 + 520];
        BitConverter.GetBytes(1L).CopyTo(bytes, 0);
        BitConverter.GetBytes(5L).CopyTo(bytes, 8);
        BitConverter.GetBytes(deletedUtc.ToFileTimeUtc()).CopyTo(bytes, 16);
        Encoding.Unicode.GetBytes(path).CopyTo(bytes, 24);
        return bytes;
    }

    [Fact]
    public void Parses_both_index_versions()
    {
        var when = new DateTime(2025, 3, 1, 10, 0, 0, DateTimeKind.Utc);
        Assert.Equal((@"C:\a\b.txt", when, 42L), RecycleBinStore.ParseIndex(IndexV2(@"C:\a\b.txt", when, 42)));
        Assert.Equal(@"C:\old.txt", RecycleBinStore.ParseIndex(IndexV1(@"C:\old.txt", when))!.Value.OriginalPath);
        Assert.Null(RecycleBinStore.ParseIndex(new byte[10]));
        Assert.Null(RecycleBinStore.ParseIndex(new byte[40]));
    }

    [Fact]
    public void Restores_newest_and_skips_existing()
    {
        using var d = new TempDir();
        var bin = d.Dir("bin");
        var target = Path.Combine(d.Path, "work", "doc.txt");
        var taken = d.File("taken.txt", "keep me");

        File.WriteAllBytes(Path.Combine(bin, "$IAAA.txt"), IndexV2(target, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc), 3));
        File.WriteAllText(Path.Combine(bin, "$RAAA.txt"), "old");
        File.WriteAllBytes(Path.Combine(bin, "$IBBB.txt"), IndexV2(target, new DateTime(2025, 2, 1, 0, 0, 0, DateTimeKind.Utc), 3));
        File.WriteAllText(Path.Combine(bin, "$RBBB.txt"), "new");
        File.WriteAllBytes(Path.Combine(bin, "$ICCC.txt"), IndexV2(taken, DateTime.UtcNow, 3));
        File.WriteAllText(Path.Combine(bin, "$RCCC.txt"), "recycled");

        var restored = RecycleBinStore.Restore([target, taken], _ => bin);

        Assert.Equal([target], restored);
        Assert.Equal("new", File.ReadAllText(target));
        Assert.False(File.Exists(Path.Combine(bin, "$IBBB.txt")));
        Assert.True(File.Exists(Path.Combine(bin, "$RAAA.txt")));
        Assert.Equal("keep me", File.ReadAllText(taken));
    }

    [Fact]
    public void Restores_directories()
    {
        using var d = new TempDir();
        var bin = d.Dir("bin");
        var target = Path.Combine(d.Path, "folder");
        File.WriteAllBytes(Path.Combine(bin, "$IXYZ"), IndexV2(target, DateTime.UtcNow, 0));
        File.WriteAllText(Path.Combine(d.Dir(Path.Combine("bin", "$RXYZ")), "inner.txt"), "x");

        Assert.Single(RecycleBinStore.Restore([target], _ => bin));
        Assert.True(File.Exists(Path.Combine(target, "inner.txt")));
    }
}

public class RecycleBinItemTests
{
    private static RecycledItem Recycle(string bin, string id, string original, bool directory = false)
    {
        var chars = original + "\0";
        var bytes = new List<byte>();
        bytes.AddRange(BitConverter.GetBytes(2L));
        bytes.AddRange(BitConverter.GetBytes(1L));
        bytes.AddRange(BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()));
        bytes.AddRange(BitConverter.GetBytes(chars.Length));
        bytes.AddRange(Encoding.Unicode.GetBytes(chars));
        File.WriteAllBytes(Path.Combine(bin, "$I" + id), [.. bytes]);
        var data = Path.Combine(bin, "$R" + id);
        if (directory)
        {
            Directory.CreateDirectory(data);
            File.WriteAllText(Path.Combine(data, "inner.txt"), "x");
            File.SetAttributes(Path.Combine(data, "inner.txt"), FileAttributes.ReadOnly);
        }
        else
        {
            File.WriteAllText(data, "data");
        }

        return RecycleBinStore.List(bin).Single(i => i.IndexFile.EndsWith(id, StringComparison.Ordinal));
    }

    [Fact]
    public void Restores_chosen_items_and_skips_existing_targets()
    {
        using var d = new TempDir();
        var bin = d.Dir("bin");
        var free = Path.Combine(d.Path, "out", "a.txt");
        var taken = d.File("taken.txt", "keep");
        var a = Recycle(bin, "AAA.txt", free);
        var b = Recycle(bin, "BBB.txt", taken);

        var restored = RecycleBinStore.RestoreItems([a, b]);

        Assert.Equal([free], restored);
        Assert.Equal("data", File.ReadAllText(free));
        Assert.False(File.Exists(a.IndexFile));
        Assert.True(File.Exists(b.DataPath));
        Assert.Equal("keep", File.ReadAllText(taken));
    }

    [Fact]
    public void Deletes_chosen_items_permanently_including_read_only_folders()
    {
        using var d = new TempDir();
        var bin = d.Dir("bin");
        var file = Recycle(bin, "AAA.txt", Path.Combine(d.Path, "a.txt"));
        var folder = Recycle(bin, "BBB", Path.Combine(d.Path, "f"), directory: true);
        var kept = Recycle(bin, "CCC.txt", Path.Combine(d.Path, "c.txt"));

        var deleted = RecycleBinStore.DeleteItems([file, folder]);

        Assert.Equal(2, deleted);
        Assert.False(File.Exists(file.DataPath) || File.Exists(file.IndexFile));
        Assert.False(Directory.Exists(folder.DataPath) || File.Exists(folder.IndexFile));
        Assert.Equal([kept.IndexFile], RecycleBinStore.List(bin).Select(i => i.IndexFile));
    }

    [Fact]
    public void Deleting_a_folder_does_not_follow_junctions()
    {
        using var d = new TempDir();
        var bin = d.Dir("bin");
        var outside = d.File("outside/keep.txt", "keep");
        var folder = Recycle(bin, "JJJ", Path.Combine(d.Path, "j"), directory: true);
        var link = Path.Combine(folder.DataPath, "link");
        // 정션은 관리자·개발자 모드 없이 만들 수 있다
        using (var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{Path.GetDirectoryName(outside)}\"")
               {
                   CreateNoWindow = true,
                   UseShellExecute = false,
               })!)
        {
            mklink.WaitForExit();
        }

        Assert.True(Directory.Exists(Path.Combine(link)));

        Assert.Equal(1, RecycleBinStore.DeleteItems([folder]));
        Assert.True(File.Exists(outside));
    }
}

public class DirectorySearchTests
{
    [Fact]
    public void Recursive_search_prunes_and_matches()
    {
        using var d = new TempDir();
        d.File("a/report.txt", "1");
        d.File("a/deep/report-2.txt", "1");
        d.File("bin/report.txt", "excluded folder");
        d.File("other.md", "1");

        var found = DirectoryLoader.Search(
                d.Path,
                (name, isDir, _) => !isDir && name.Contains("report", StringComparison.OrdinalIgnoreCase),
                (name, _) => name != "bin")
            .Select(e => Path.GetRelativePath(d.Path, e.FullPath).Replace('\\', '/'))
            .Order()
            .ToList();

        Assert.Equal(["a/deep/report-2.txt", "a/report.txt"], found);
    }
}
