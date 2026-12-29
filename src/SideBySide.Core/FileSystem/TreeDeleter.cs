namespace SideBySide.Core.FileSystem;

/// <summary>
/// 폴더 영구 삭제. 정션·심볼릭 링크는 따라 들어가지 않고 링크 자체만 지운다 (링크 너머 대상 밖 파일을 지우지 않게).
/// 읽기 전용 속성은 풀고 지우며, 지우지 못한 항목(사용 중·권한 없음)은 건너뛰고 센다.
/// </summary>
public static class TreeDeleter
{
    /// <summary>파일 또는 폴더를 지운다. 반환: (지운 파일 수, 지운 바이트, 건너뛴 항목 수). 모두 지웠는지는 <paramref name="path"/>가 남았는지로 본다.</summary>
    public static (int Files, long Bytes, int Skipped) Delete(string path)
    {
        int files = 0, skipped = 0;
        long bytes = 0;
        Visit(path);
        return (files, bytes, skipped);

        void Visit(string current)
        {
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (!info.Exists) return;
            try
            {
                if (info.Attributes.HasFlag(FileAttributes.ReadOnly)) info.Attributes &= ~FileAttributes.ReadOnly;

                if (info is DirectoryInfo dir)
                {
                    if (!dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        foreach (var child in dir.EnumerateFileSystemInfos()) Visit(child.FullName);
                    }

                    dir.Delete(recursive: false); // 링크면 링크만, 아니면 (비었을 때) 폴더를 지운다
                }
                else
                {
                    var length = info.Attributes.HasFlag(FileAttributes.ReparsePoint) ? 0 : ((FileInfo)info).Length;
                    info.Delete();
                    files++;
                    bytes += length;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped++;
            }
        }
    }
}
