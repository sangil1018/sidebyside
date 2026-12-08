namespace SideBySide.Core.FileSystem;

/// <summary>덮어쓰기 백업 한 건: 덮어쓴 대상, 원래 내용을 옮겨 둔 백업 파일, 덮어쓴 뒤 대상의 크기·수정 시각.</summary>
public sealed record OverwriteBackupEntry(string Target, string BackupPath, long WrittenSize, DateTime WrittenModifiedUtc);

/// <summary>
/// 덮어쓰기 전에 대상 파일의 원래 내용을 백업 폴더로 옮겨 두고, 실행 취소 때 되돌린다.
/// <see cref="FileTransfer.CopyFilesAsync"/>가 <see cref="Covers"/>에 해당하는 대상을 덮어쓸 때만 쓴다
/// (같은 볼륨이면 이름만 바꾸므로 즉시, 다른 볼륨이면 백업 폴더로 복사).
/// 백업 폴더는 작업마다 하나(<c>&lt;루트&gt;\yyyyMMdd-HHmmss-xxxxxxxx</c>)이고, 오래된 폴더는 <see cref="Purge"/>로 지운다.
/// </summary>
public sealed class OverwriteBackup
{
    private readonly HashSet<string> _targets;
    private readonly List<OverwriteBackupEntry> _entries = [];
    private readonly Dictionary<string, string> _pending = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="root">백업 폴더들을 둘 위치 (앱 데이터 폴더 아래).</param>
    /// <param name="targets">백업할 대상 파일 경로 (이 밖의 덮어쓰기는 백업하지 않는다).</param>
    public OverwriteBackup(string root, IEnumerable<string> targets)
    {
        Root = Path.GetFullPath(root);
        Folder = Path.Combine(Root, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
        _targets = targets.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public string Root { get; }

    /// <summary>이번 작업의 백업 폴더 (처음 백업할 때 만든다).</summary>
    public string Folder { get; }

    public IReadOnlyList<OverwriteBackupEntry> Entries => _entries;

    public bool Covers(string target) => _targets.Contains(Path.GetFullPath(target));

    /// <summary>대상 파일을 백업 폴더로 옮긴다. 대상 자리는 비게 된다.</summary>
    internal void Stash(string target)
    {
        var slot = Path.Combine(Folder, (_entries.Count + _pending.Count).ToString("D5"));
        Directory.CreateDirectory(slot);
        var backup = Path.Combine(slot, Path.GetFileName(target));
        File.Move(target, backup);
        _pending[target] = backup;
    }

    /// <summary>새 내용을 놓지 못했을 때: 옮겨 둔 원래 파일을 제자리로 돌린다.</summary>
    internal void Unstash(string target)
    {
        if (!_pending.Remove(target, out var backup)) return;
        if (!File.Exists(target)) File.Move(backup, target);
        TryDeleteSlot(backup);
    }

    /// <summary>새 내용을 놓았을 때: 실행 취소 때 "그 뒤로 바뀌지 않았는지" 확인할 크기·시각을 기록한다.</summary>
    internal void Commit(string target)
    {
        if (!_pending.Remove(target, out var backup)) return;
        var info = new FileInfo(target);
        _entries.Add(new OverwriteBackupEntry(target, backup, info.Length, info.LastWriteTimeUtc));
    }

    /// <summary>
    /// 백업한 원래 내용을 제자리로 되돌린다 (나중에 덮어쓴 것부터).
    /// 덮어쓴 뒤 대상이 다시 바뀌었으면(크기·수정 시각이 다르면) 그 사람의 변경을 지키기 위해 건너뛴다.
    /// 되돌리지 못한 대상 경로를 돌려준다 (모두 되돌렸으면 빈 목록).
    /// </summary>
    public IReadOnlyList<string> Restore()
    {
        var failed = new List<string>();
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            var e = _entries[i];
            try
            {
                if (!File.Exists(e.BackupPath))
                {
                    failed.Add(e.Target);
                    continue;
                }

                if (Directory.Exists(e.Target))
                {
                    failed.Add(e.Target);
                    continue;
                }

                if (File.Exists(e.Target))
                {
                    var now = new FileInfo(e.Target);
                    if (now.Length != e.WrittenSize || now.LastWriteTimeUtc != e.WrittenModifiedUtc)
                    {
                        failed.Add(e.Target);
                        continue;
                    }

                    ClearReadOnly(e.Target);
                    File.Move(e.BackupPath, e.Target, overwrite: true);
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(e.Target)!);
                    File.Move(e.BackupPath, e.Target);
                }

                TryDeleteSlot(e.BackupPath);
                _entries.RemoveAt(i);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed.Add(e.Target);
            }
        }

        DeleteIfEmpty();
        return failed;
    }

    /// <summary>백업한 것이 없으면 이번 작업의 백업 폴더를 지운다.</summary>
    public void DeleteIfEmpty()
    {
        try
        {
            if (Directory.Exists(Folder) && !Directory.EnumerateFileSystemEntries(Folder, "*", SearchOption.AllDirectories).Any(File.Exists))
                Directory.Delete(Folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>만든 지 <paramref name="olderThan"/>이 지난 백업 폴더를 지운다 (실행 취소 기록은 앱을 닫으면 사라지므로).</summary>
    public static void Purge(string root, TimeSpan olderThan)
    {
        try
        {
            if (!Directory.Exists(root)) return;
            var limit = DateTime.UtcNow - olderThan;
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                try
                {
                    if (Directory.GetCreationTimeUtc(dir) >= limit) continue;
                    foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
                    Directory.Delete(dir, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteSlot(string backupPath)
    {
        try
        {
            var slot = Path.GetDirectoryName(backupPath)!;
            if (Directory.Exists(slot) && !Directory.EnumerateFileSystemEntries(slot).Any()) Directory.Delete(slot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void ClearReadOnly(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
    }
}
