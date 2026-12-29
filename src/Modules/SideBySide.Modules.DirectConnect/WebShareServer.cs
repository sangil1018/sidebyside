using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SideBySide.Core.Localization;

namespace SideBySide.Modules.DirectConnect;

/// <summary>
/// 앱을 깔지 않은 휴대폰이 브라우저로 주고받는 페이지 (PairDrop 방식을 외부 서버 없이 LAN 안에서).
/// 켤 때마다 새로 만드는 비밀 링크를 아는 사람만 들어올 수 있고, 보이는 것은 사용자가 '보낼 파일'에 넣은 항목뿐이다.
/// 브라우저가 자체 서명 인증서를 막기 때문에 암호화하지 않은 HTTP를 쓴다 (LocalSend의 링크 공유와 같다).
/// </summary>
internal sealed class WebShareServer : IDisposable
{
    public const int DefaultPort = 53318;
    public const int MaxWrongLinks = 20;
    private const int MaxTextBytes = 64 * 1024;
    private const string LinkAlphabet = "abcdefghjkmnpqrstuvwxyz23456789"; // 헷갈리는 글자(i l o 0 1) 제외
    private static readonly TimeSpan WrongLinkWindow = TimeSpan.FromMinutes(1);

    private readonly MiniHttpServer _server;
    private readonly byte[] _secret;
    private readonly string _link;
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _ids = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<IPAddress, (int Count, DateTime SinceUtc)> _wrong = [];
    private List<(string Id, string Path)> _files = [];
    private string _text = string.Empty;

    public WebShareServer(int preferredPort = DefaultPort, bool allowLoopback = false)
    {
        _link = RandomNumberGenerator.GetString(LinkAlphabet, 10);
        _secret = Encoding.ASCII.GetBytes(_link);
        _server = new MiniHttpServer(HandleAsync, preferredPort, allowLoopback);
    }

    public int Port => _server.Port;

    public string SelfName { get; set; } = Environment.MachineName;

    public string SaveFolder { get; set; } = TransferService.DefaultSaveFolder();

    public event EventHandler<TransferItem>? TransferStarted;

    public event EventHandler<IncomingText>? TextReceived;

    public void Start() => _server.Start();

    public Uri UrlFor(IPAddress address) => new UriBuilder("http", address.ToString(), Port, $"/{_link}/").Uri;

    /// <summary>휴대폰 페이지에 보일 파일. 같은 파일은 뺐다 넣어도 링크가 같다.</summary>
    public void SetFiles(IReadOnlyList<string> paths)
    {
        lock (_gate)
        {
            _files = paths.Select(path =>
            {
                if (!_ids.TryGetValue(path, out var id)) _ids[path] = id = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
                return (id, path);
            }).ToList();
        }
    }

    public void SetText(string text)
    {
        lock (_gate) _text = text;
    }

    private async Task HandleAsync(HttpExchange x, CancellationToken token)
    {
        var parts = x.Path.Split('/', 3); // "", 링크, 나머지
        var link = parts[1];
        if (IsLockedOut(x.RemoteAddress))
        {
            await StatusAsync(x, 429, token);
            return;
        }

        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(link), _secret))
        {
            if (link is not ("" or "favicon.ico")) CountWrongLink(x.RemoteAddress);
            await StatusAsync(x, 404, token);
            return;
        }

        var route = parts.Length > 2 ? parts[2] : string.Empty;
        var (method, handler) = route switch
        {
            "" => ("GET", (Func<HttpExchange, CancellationToken, Task>)PageAsync),
            "state" => ("GET", StateAsync),
            "all.zip" => ("GET", ZipAsync),
            "upload" => ("POST", UploadAsync),
            "text" => ("POST", TextAsync),
            _ when route.StartsWith("file/", StringComparison.Ordinal) => ("GET", (y, t) => FileAsync(y, route["file/".Length..], t)),
            _ => ("GET", (y, t) => StatusAsync(y, 404, t)),
        };
        if (x.Method != method && !(method == "GET" && x.Method == "HEAD")) await StatusAsync(x, 405, token);
        else await handler(x, token);
    }

    private static (string, string)[] Headers(params (string, string)[] extra) =>
        [("Cache-Control", "no-store"), ("X-Content-Type-Options", "nosniff"), ("Referrer-Policy", "no-referrer"), .. extra];

    private static Task StatusAsync(HttpExchange x, int status, CancellationToken token)
    {
        if (status == 404 && x.Method is "GET" or "HEAD")
        {
            return x.RespondAsync(status, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(L.T("링크가 끝났거나 잘못되었습니다. PC 화면의 QR 코드를 다시 찍어 주세요.")), token, Headers());
        }

        return x.RespondAsync(status, null, [], token, Headers());
    }

    private bool IsLockedOut(IPAddress address)
    {
        lock (_gate)
        {
            if (!_wrong.TryGetValue(address, out var w)) return false;
            if (DateTime.UtcNow - w.SinceUtc <= WrongLinkWindow) return w.Count >= MaxWrongLinks;
            _wrong.Remove(address);
            return false;
        }
    }

    private void CountWrongLink(IPAddress address)
    {
        lock (_gate) _wrong[address] = _wrong.TryGetValue(address, out var w) ? (w.Count + 1, w.SinceUtc) : (1, DateTime.UtcNow);
    }

    // ── 페이지 ──────────────────────────────────────────────────

    private static readonly Lazy<string> Template = new(() =>
    {
        using var stream = typeof(WebShareServer).Assembly.GetManifestResourceStream("WebShare.html")!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    });

    private Task PageAsync(HttpExchange x, CancellationToken token)
    {
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var strings = new Dictionary<string, string>
        {
            ["send"] = L.T("사진·파일 보내기"),
            ["sendHint"] = L.T("고르면 바로 PC로 전송됩니다. 끝날 때까지 이 화면을 켜 두세요."),
            ["fromPc"] = L.T("PC에서 온 것"),
            ["empty"] = L.T("PC에서 ‘보낼 파일’에 넣으면 여기에 나타납니다."),
            ["save"] = L.T("저장"),
            ["saveAll"] = L.T("모두 저장 (ZIP)"),
            ["copy"] = L.T("복사"),
            ["copied"] = L.T("복사함"),
            ["textLabel"] = L.T("글·링크 보내기"),
            ["textSend"] = L.T("PC로 보내기"),
            ["textSent"] = L.T("PC로 보냈습니다."),
            ["waiting"] = L.T("대기"),
            ["done"] = L.T("완료"),
            ["failed"] = L.T("실패"),
            ["retry"] = L.T("다시 시도"),
            ["ended"] = L.T("링크가 끝났거나 잘못되었습니다. PC 화면의 QR 코드를 다시 찍어 주세요."),
            ["offline"] = L.T("PC와 연결이 끊겼습니다. 같은 Wi-Fi인지 확인하세요."),
        };
        var html = Template.Value
            .Replace("{{lang}}", L.IsEnglish ? "en" : "ko")
            .Replace("{{nonce}}", nonce)
            .Replace("{{title}}", WebUtility.HtmlEncode(SelfName))
            .Replace("{{data}}", JsonSerializer.Serialize(new { @base = $"/{_link}/", strings })); // 기본 인코더가 <, >, &를 이스케이프한다
        return x.RespondAsync(200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html), token, Headers(
            ("Content-Security-Policy", $"default-src 'none'; script-src 'nonce-{nonce}'; style-src 'nonce-{nonce}'; img-src data:; connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'")));
    }

    private Task StateAsync(HttpExchange x, CancellationToken token)
    {
        List<(string Id, string Path)> files;
        string text;
        lock (_gate) (files, text) = (_files, _text);
        var state = new
        {
            device = SelfName,
            text,
            files = files.Select(f => (f.Id, Info: new FileInfo(f.Path))).Where(f => f.Info.Exists).Select(f => new { id = f.Id, name = f.Info.Name, size = f.Info.Length }),
        };
        return x.RespondAsync(200, "application/json", JsonSerializer.SerializeToUtf8Bytes(state), token, Headers());
    }

    // ── 휴대폰 → PC ─────────────────────────────────────────────

    private static string BrowserName(HttpExchange x) => L.F("휴대폰 브라우저 ({0})", x.RemoteAddress);

    private async Task UploadAsync(HttpExchange x, CancellationToken token)
    {
        if (!x.Query.TryGetValue("name", out var name) || name.Length == 0)
        {
            await StatusAsync(x, 400, token);
            return;
        }

        if (x.ContentLength is not { } size)
        {
            await StatusAsync(x, 411, token);
            return;
        }

        DateTime? modified = x.Query.TryGetValue("modified", out var text) && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var ms) && ms is > 0 and < 32503680000000
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime
            : null;
        var item = new TransferItem(TransferDirection.Receive, Protocol.SanitizeFileName(name), size, BrowserName(x));
        TransferStarted?.Invoke(this, item);
        var outcome = await IncomingFile.SaveAsync(SaveFolder, x.Body, size, item.FileName, item, expectEnd: true, modifiedUtc: modified, token: token);
        await StatusAsync(x, outcome == SaveOutcome.Saved ? 200 : 500, token);
    }

    private async Task TextAsync(HttpExchange x, CancellationToken token)
    {
        var text = Encoding.UTF8.GetString(await x.ReadBodyAsync(MaxTextBytes, token));
        if (string.IsNullOrWhiteSpace(text))
        {
            await StatusAsync(x, 400, token);
            return;
        }

        TextReceived?.Invoke(this, new IncomingText(BrowserName(x), text));
        await StatusAsync(x, 204, token);
    }

    // ── PC → 휴대폰 ─────────────────────────────────────────────

    private static (string, string) Attachment(string name) => ("Content-Disposition", $"attachment; filename=\"download{AsciiExtension(name)}\"; filename*=UTF-8''{Uri.EscapeDataString(name)}");

    private static string AsciiExtension(string name)
    {
        var extension = Path.GetExtension(name);
        return extension.Length <= 10 && extension.Skip(1).All(char.IsAsciiLetterOrDigit) ? extension : string.Empty;
    }

    private static FileStream? TryOpen(string path)
    {
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // 목록에 넣은 뒤 지웠거나 다른 프로그램이 쓰는 중
        }
    }

    private async Task FileAsync(HttpExchange x, string id, CancellationToken token)
    {
        string? path;
        lock (_gate) path = _files.FirstOrDefault(f => f.Id == id).Path;
        await using var file = path is null ? null : TryOpen(path);
        if (file is null)
        {
            await StatusAsync(x, 404, token);
            return;
        }

        var name = Path.GetFileName(path!);
        var size = file.Length;
        var item = new TransferItem(TransferDirection.Send, name, size, BrowserName(x));
        if (x.Method == "GET") TransferStarted?.Invoke(this, item);
        await TrackAsync(item, () => x.RespondAsync(200, LocalSendMessages.MimeType(name), new CountingStream(file, item), size, token, Headers(Attachment(name))));
    }

    private async Task ZipAsync(HttpExchange x, CancellationToken token)
    {
        List<(string Id, string Path)> files;
        lock (_gate) files = _files;
        var existing = files.Select(f => f.Path).Where(File.Exists).ToList();
        if (existing.Count == 0)
        {
            await StatusAsync(x, 404, token);
            return;
        }

        var name = $"SideBySide {DateTime.Now:yyyy-MM-dd HHmm}.zip";
        var item = new TransferItem(TransferDirection.Send, name, existing.Sum(p => new FileInfo(p).Length), BrowserName(x));
        if (x.Method == "GET") TransferStarted?.Invoke(this, item);
        await TrackAsync(item, () => x.RespondChunkedAsync(200, "application/zip", async output =>
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // 사진·영상은 이미 압축돼 있다 → 묶기만 한다
            using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8);
            foreach (var path in existing)
            {
                await using var file = TryOpen(path);
                if (file is null) continue;
                var entry = zip.CreateEntry(UniqueName(Path.GetFileName(path), used), CompressionLevel.NoCompression);
                var modified = File.GetLastWriteTime(path);
                if (modified.Year is >= 1980 and < 2108) entry.LastWriteTime = modified;
                await using var target = entry.Open();
                await new CountingStream(file, item).CopyToAsync(target, 1 << 17, token);
            }
        }, token, Headers(Attachment(name))));
    }

    private static string UniqueName(string name, HashSet<string> used)
    {
        var candidate = name;
        for (var i = 1; !used.Add(candidate); i++) candidate = $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}";
        return candidate;
    }

    private static async Task TrackAsync(TransferItem item, Func<Task> send)
    {
        item.State = TransferState.Running;
        try
        {
            await send();
            item.State = TransferState.Completed;
        }
        catch (Exception ex)
        {
            item.Fail(ex is OperationCanceledException ? L.T("취소했습니다.") : L.T("전송이 중간에 끊겼습니다."));
            throw;
        }
    }

    public void Dispose()
    {
        _server.Dispose();
        TransferStarted = null;
        TextReceived = null;
    }

    /// <summary>읽은 만큼 진행률을 올린다.</summary>
    private sealed class CountingStream(Stream inner, TransferItem item) : Stream
    {
        private long _reported;
        private long _read;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            _read += read;
            if (read == 0 || _read - _reported >= 1 << 20)
            {
                item.Transferred += _read - _reported;
                _reported = _read;
            }

            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
