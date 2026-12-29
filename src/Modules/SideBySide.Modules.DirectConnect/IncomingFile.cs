using System.Security.Cryptography;
using SideBySide.Core.Localization;

namespace SideBySide.Modules.DirectConnect;

internal enum SaveOutcome
{
    Saved,
    Failed,
    ChecksumMismatch,
}

/// <summary>
/// 받은 바이트를 안전하게 파일로 저장한다. 모든 받기 방식(AgentZi TCP, LocalSend, 휴대폰 브라우저)이 함께 쓴다.
/// .part로 받은 뒤 완료되면 겹치지 않는 이름으로 바꾸고, 인터넷에서 받은 파일로 표시(Zone.Identifier)한다. 실패하면 .part를 남기지 않는다.
/// </summary>
internal static class IncomingFile
{
    public static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);
    private const int BufferSize = 1 << 20;
    private const long DiskReserve = 64L << 20;

    /// <param name="relativeName">이미 <see cref="Protocol.SanitizeFileName"/>를 거친 이름.</param>
    /// <param name="expectEnd">true면 size 바이트 뒤에 데이터가 더 있을 때 실패로 본다 (HTTP 본문). 같은 연결에 다음 파일이 이어지는 방식은 false.</param>
    /// <param name="sha256">보낸 쪽이 알려 준 SHA-256 (16진수). 없으면 확인하지 않는다.</param>
    public static async Task<SaveOutcome> SaveAsync(
        string saveFolder,
        Stream source,
        long size,
        string relativeName,
        TransferItem item,
        bool expectEnd = false,
        string? sha256 = null,
        DateTime? modifiedUtc = null,
        CancellationToken token = default)
    {
        string root, folder;
        try
        {
            root = Path.GetFullPath(saveFolder);
            Directory.CreateDirectory(root);
            var free = new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace;
            if (size > free - DiskReserve) throw new IOException(L.T("디스크 공간이 부족합니다."));
            var target = Path.Combine(root, relativeName);
            if (!Protocol.IsInside(root, target)) throw new IOException(L.T("파일 이름이 올바르지 않습니다."));
            folder = Path.GetDirectoryName(target)!;
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            item.Fail(ex.Message);
            return SaveOutcome.Failed;
        }

        var fileName = Path.GetFileName(relativeName);
        var part = Path.Combine(folder, fileName + "." + Guid.NewGuid().ToString("N")[..8] + ".part");
        item.State = TransferState.Running;
        var buffer = new byte[(int)Math.Min(BufferSize, Math.Max(4096, size))];
        try
        {
            using var hash = sha256 is { Length: > 0 } ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            await using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous))
            {
                long received = 0;
                long lastReport = 0;
                while (received < size)
                {
                    var want = (int)Math.Min(buffer.Length, size - received);
                    var read = await source.ReadSomeAsync(buffer.AsMemory(0, want), StallTimeout, token);
                    if (read == 0) throw new IOException(L.T("전송이 중간에 끊겼습니다."));
                    hash?.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), token);
                    received += read;
                    if (received - lastReport >= (1 << 20) || received == size)
                    {
                        item.Transferred = received;
                        lastReport = received;
                    }
                }

                if (expectEnd && await source.ReadSomeAsync(buffer.AsMemory(0, 1), StallTimeout, token) != 0)
                    throw new IOException(L.T("보낸 쪽이 알려 준 크기와 실제 크기가 다릅니다."));
            }

            if (hash is not null && !Convert.ToHexString(hash.GetHashAndReset()).Equals(sha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(part);
                item.Fail(L.T("받은 내용이 원본과 다릅니다 (체크섬 불일치)."));
                return SaveOutcome.ChecksumMismatch;
            }

            if (modifiedUtc is { } modified) TrySetModified(part, modified);

            // 완료: 겹치지 않는 최종 이름으로 바꾸고, 인터넷에서 받은 파일로 표시 (실행 파일이면 SmartScreen 경고)
            var final = Protocol.UniquePath(folder, fileName);
            if (!Protocol.IsInside(root, final)) throw new IOException(L.T("파일 이름이 올바르지 않습니다."));
            File.Move(part, final);
            MarkFromNetwork(final);
            item.Transferred = size;
            item.SavedPath = final;
            item.State = TransferState.Completed;
            return SaveOutcome.Saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or TimeoutException or ObjectDisposedException)
        {
            TryDelete(part);
            item.Fail(ex is OperationCanceledException ? L.T("취소했습니다.") : ex.Message);
            return SaveOutcome.Failed;
        }
    }

    private static void MarkFromNetwork(string path)
    {
        try
        {
            // 대체 스트림을 쓰면 수정 시각이 바뀌므로 되돌린다
            var modified = File.GetLastWriteTimeUtc(path);
            File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
            File.SetLastWriteTimeUtc(path, modified);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // FAT 드라이브 등 대체 스트림을 지원하지 않는 곳
        }
    }

    private static void TrySetModified(string path, DateTime modifiedUtc)
    {
        try { File.SetLastWriteTimeUtc(path, modifiedUtc); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

internal static class StreamReadExtensions
{
    /// <summary>한 번 읽는다. 시간이 지나면 <see cref="TimeoutException"/>.</summary>
    public static async Task<int> ReadSomeAsync(this Stream stream, Memory<byte> buffer, TimeSpan timeout, CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);
        try
        {
            return await stream.ReadAsync(buffer, cts.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException(L.T("응답이 없어 연결을 끊었습니다."));
        }
    }
}
