using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using SideBySide.Core.Localization;

namespace SideBySide.Modules.DirectConnect;

internal sealed class LocalSendOptions
{
    /// <summary>HTTP(TCP) 포트. 0이면 임의 포트.</summary>
    public int Port { get; init; } = LocalSendDiscovery.DefaultPort;

    public bool AllowLoopback { get; init; }

    /// <summary>false면 네트워크에 알리거나 훑지 않는다 (테스트용).</summary>
    public bool Discover { get; init; } = true;
}

/// <summary>
/// LocalSend(Android·iOS·PC 공개 앱) 호환. 휴대폰에는 스토어의 LocalSend만 있으면 된다.
/// <list type="bullet">
/// <item>탐색: <see cref="LocalSendDiscovery"/>가 UDP 멀티캐스트로 서로 알리고, 확인은 HTTPS로 한다.</item>
/// <item>받기: prepare-upload(목록 확인·승인) → 파일마다 upload. 한 번에 한 기기만.</item>
/// <item>보내기: 같은 API를 상대에게 호출. 상대는 인증서 지문으로 확인한다.</item>
/// </list>
/// </summary>
internal sealed class LocalSendService : IDisposable
{
    private const int MaxFiles = 10_000;
    private const int PrepareLimit = 8 << 20;
    private const int MessageLimit = 16 * 1024; // 앱이 글로 보여 주는 한도. 넘으면 .txt 파일로 다룬다
    private const int MaxAttempts = 3;
    private static readonly TimeSpan SessionIdle = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DecisionTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(6);

    private readonly X509Certificate2 _identity;
    private readonly LocalSendOptions _options;
    private readonly LocalSendDiscovery _discovery;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly object _gate = new();
    private readonly Dictionary<string, (IPAddress Address, CancellationTokenSource Cancel)> _outgoing = [];
    private MiniHttpServer? _server;
    private ReceiveSession? _session;

    public LocalSendService(X509Certificate2 identity, LocalSendOptions? options = null)
    {
        _identity = identity;
        _options = options ?? new LocalSendOptions();
        SelfFingerprint = LocalSendIdentity.Fingerprint(identity);
        _discovery = new LocalSendDiscovery(identity, _options.AllowLoopback, Self, () => ReceivingEnabled && Port > 0);
        _discovery.PeersChanged += (_, _) => PeersChanged?.Invoke(this, EventArgs.Empty);
    }

    public string SelfFingerprint { get; }

    public string SelfName { get; set; } = Environment.MachineName;

    public string SaveFolder { get; set; } = TransferService.DefaultSaveFolder();

    /// <summary>바꾼 뒤 <see cref="ApplyReceiving"/>.</summary>
    public bool ReceivingEnabled { get; set; }

    /// <summary>받을지 묻는다 (null이면 받기). 토큰은 보낸 쪽이 그만두면 취소된다.</summary>
    public Func<IncomingRequest, CancellationToken, Task<bool>>? Approve { get; set; }

    /// <summary>상대가 PIN을 요구할 때 묻는다. null을 돌려주면 그만둔다.</summary>
    public Func<Peer, CancellationToken, Task<string?>>? AskPin { get; set; }

    public int Port => _server?.Port ?? 0;

    public IReadOnlyList<Peer> Peers => _discovery.Peers;

    /// <summary>새 전송 (작업자 스레드).</summary>
    public event EventHandler<TransferItem>? TransferStarted;

    public event EventHandler<IncomingText>? TextReceived;

    public event EventHandler? PeersChanged;

    public static string PeerId(string fingerprint, bool secure = true) => (secure ? "ls:" : "ls-http:") + fingerprint.ToUpperInvariant();

    /// <summary>암호화하지 않는 기기는 지문을 증명할 수 없으므로 다른 ID를 준다 → 같은 지문을 내세워 암호화된 기기를 바꿔치기하지 못한다.</summary>
    public static Peer CreatePeer(string fingerprint, string name, string? deviceType, IPAddress address, int port, bool secure)
        => new(PeerId(fingerprint, secure), name, deviceType == "mobile" ? "mobile" : "other", address, port, DateTime.UtcNow)
        {
            Kind = PeerKind.LocalSend,
            Fingerprint = fingerprint,
            Secure = secure,
        };

    private LocalSendMessages.Device Self() => LocalSendMessages.Self(SelfName, SelfFingerprint, Port > 0 ? Port : LocalSendDiscovery.DefaultPort);

    public void Start()
    {
        ApplyReceiving();
        if (_options.Discover) _discovery.Start();
    }

    /// <summary>받기를 켜고 끈 것을 반영. 끄면 포트를 닫고, 진행 중이던 받기도 끝낸다.</summary>
    public void ApplyReceiving()
    {
        if (ReceivingEnabled && _server is null)
        {
            var server = new MiniHttpServer(HandleAsync, _options.Port, _options.AllowLoopback, _identity);
            server.Start();
            _server = server;
            if (_options.Discover) _discovery.Announce();
        }
        else if (!ReceivingEnabled && _server is not null)
        {
            _server.Dispose();
            _server = null;
            lock (_gate) EndSession(_session, L.T("취소했습니다."));
        }
    }

    public void RefreshNow() => _discovery.RefreshNow();

    public Task HandleDatagramAsync(byte[] data, IPAddress from) => _discovery.HandleDatagramAsync(data, from);

    // ── 받기 ────────────────────────────────────────────────────

    private sealed class ReceiveFile(LocalSendMessages.FileInfoDto info, TransferItem item)
    {
        public LocalSendMessages.FileInfoDto Info { get; } = info;

        public TransferItem Item { get; } = item;

        public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

        public bool Busy { get; set; }

        public bool Done { get; set; }

        public int Attempts { get; set; }
    }

    private sealed class ReceiveSession(IPAddress address)
    {
        public string Id { get; } = Guid.NewGuid().ToString();

        public IPAddress Address { get; } = address;

        public CancellationTokenSource Cancel { get; } = new();

        /// <summary>null이면 아직 승인을 기다리는 중.</summary>
        public Dictionary<string, ReceiveFile>? Files { get; set; }

        public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;

        public bool IsAbandoned => Files is { } files && !files.Values.Any(f => f.Busy) && DateTime.UtcNow - LastActivityUtc > SessionIdle;
    }

    private Task HandleAsync(HttpExchange x, CancellationToken token)
    {
        if (!x.Path.StartsWith(LocalSendMessages.BasePath, StringComparison.Ordinal)) return StatusAsync(x, 404, token);
        return (x.Method, x.Path[LocalSendMessages.BasePath.Length..]) switch
        {
            ("GET", "info") => x.RespondAsync(200, "application/json", LocalSendMessages.Encode(Self()), token),
            ("POST", "register") => RegisterAsync(x, token),
            ("POST", "prepare-upload") => PrepareUploadAsync(x, token),
            ("POST", "upload") => UploadAsync(x, token),
            ("POST", "cancel") => CancelAsync(x, token),
            _ => StatusAsync(x, 404, token),
        };
    }

    private static Task StatusAsync(HttpExchange x, int status, CancellationToken token) => x.RespondAsync(status, null, [], token);

    private async Task RegisterAsync(HttpExchange x, CancellationToken token)
    {
        var device = LocalSendMessages.Decode<LocalSendMessages.Device>(await x.ReadBodyAsync(64 * 1024, token));
        if (device is null)
        {
            await StatusAsync(x, 400, token);
            return;
        }

        await x.RespondAsync(200, "application/json", LocalSendMessages.Encode(Self()), token);
        // 본문의 주장은 믿지 않고, 보낸 주소로 되걸어 인증서로 확인한 뒤 목록에 넣는다
        _ = _discovery.VerifyAsync(device, x.RemoteAddress, announceSelf: false);
    }

    private async Task PrepareUploadAsync(HttpExchange x, CancellationToken token)
    {
        var request = LocalSendMessages.Decode<LocalSendMessages.PrepareUpload>(await x.ReadBodyAsync(PrepareLimit, token));
        if (request is not { Info: { } info, Files: { Count: > 0 and <= MaxFiles } files } || files.Values.Any(f => f?.FileName is null || f.Size < 0))
        {
            await StatusAsync(x, 400, token);
            return;
        }

        if (x.ClientFingerprint is { } proven && !proven.Equals(info.Fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            await StatusAsync(x, 403, token); // 다른 기기의 지문을 내세웠다
            return;
        }

        var session = new ReceiveSession(x.RemoteAddress);
        bool busy;
        lock (_gate)
        {
            if (_session is { IsAbandoned: true }) EndSession(_session, L.T("보낸 쪽이 응답하지 않습니다."));
            busy = _session is not null;
            if (!busy) _session = session;
        }

        if (busy)
        {
            await StatusAsync(x, 409, token);
            return;
        }

        try
        {
            var sender = LocalSendMessages.DisplayName(info.Alias, x.RemoteAddress.ToString());
            if (MessageOf(files) is { } message)
            {
                TextReceived?.Invoke(this, new IncomingText(sender, message));
                await StatusAsync(x, 204, token);
                return;
            }

            var first = files.Values.First()!;
            var total = files.Values.Sum(f => (decimal)f!.Size);
            var incoming = new IncomingRequest(x.RemoteAddress, sender, Protocol.SanitizeRelativePath(first.FileName), total > long.MaxValue ? long.MaxValue : (long)total, null)
            {
                FileCount = files.Count,
                TrustId = x.ClientFingerprint is { } fingerprint ? PeerId(fingerprint) : null,
            };
            var decision = await DecideAsync(x, incoming, session.Cancel, token);
            if (decision is null)
            {
                x.KeepAlive = false; // 보낸 쪽이 그만뒀다
                await StatusAsync(x, 403, token);
                return;
            }

            if (decision == false)
            {
                TransferStarted?.Invoke(this, new TransferItem(TransferDirection.Receive, incoming.FileName, incoming.FileSize, sender) { State = TransferState.Rejected });
                await StatusAsync(x, 403, token);
                return;
            }

            var accepted = files.ToDictionary(
                f => f.Key,
                f => new ReceiveFile(f.Value!, new TransferItem(TransferDirection.Receive, Protocol.SanitizeRelativePath(f.Value!.FileName), f.Value.Size, sender)));
            foreach (var file in accepted.Values) TransferStarted?.Invoke(this, file.Item);
            lock (_gate)
            {
                session.Files = accepted;
                session.LastActivityUtc = DateTime.UtcNow;
            }

            await x.RespondAsync(200, "application/json", LocalSendMessages.Encode(new LocalSendMessages.PrepareUploadResult
            {
                SessionId = session.Id,
                Files = accepted.ToDictionary(f => f.Key, f => f.Value.Token),
            }), token);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_session, session) && session.Files is null) _session = null;
            }
        }
    }

    private static string? MessageOf(Dictionary<string, LocalSendMessages.FileInfoDto?> files)
    {
        if (files.Count != 1 || files.Values.First() is not { Preview: { } text } file) return null;
        return file.FileType?.StartsWith("text/", StringComparison.OrdinalIgnoreCase) == true && file.Size <= MessageLimit && Encoding.UTF8.GetByteCount(text) <= MessageLimit ? text : null;
    }

    /// <summary>승인을 기다린다. 그 사이 보낸 쪽이 연결을 끊거나 취소하면 null (확인 창도 거둔다).</summary>
    private async Task<bool?> DecideAsync(HttpExchange x, IncomingRequest request, CancellationTokenSource senderCancel, CancellationToken token)
    {
        if (Approve is not { } approve) return true;
        using var decided = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var withdrawn = CancellationTokenSource.CreateLinkedTokenSource(token, senderCancel.Token);
        var disconnect = x.WaitForDisconnectAsync(decided.Token);
        var answer = approve(request, withdrawn.Token);
        var cancelled = Task.Delay(Timeout.Infinite, withdrawn.Token);
        var done = await Task.WhenAny(answer, disconnect, cancelled);
        if (done != answer) withdrawn.Cancel();
        var accepted = false;
        try
        {
            accepted = await answer;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
        }

        decided.Cancel();
        withdrawn.Cancel();
        await Task.WhenAll(disconnect, cancelled).ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return done == answer ? accepted : null;
    }

    private async Task UploadAsync(HttpExchange x, CancellationToken token)
    {
        if (!x.Query.TryGetValue("sessionId", out var sessionId) || !x.Query.TryGetValue("fileId", out var fileId) || !x.Query.TryGetValue("token", out var fileToken))
        {
            await StatusAsync(x, 400, token);
            return;
        }

        ReceiveSession? session;
        ReceiveFile? file = null;
        lock (_gate)
        {
            session = _session;
            if (session?.Files is { } files && session.Id == sessionId && session.Address.Equals(x.RemoteAddress)
                && files.TryGetValue(fileId, out var found) && found.Token == fileToken && !found.Busy && !found.Done)
            {
                file = found;
                file.Busy = true;
                file.Attempts++;
                session.LastActivityUtc = DateTime.UtcNow;
            }
        }

        if (file is null || session is null)
        {
            await StatusAsync(x, 403, token);
            return;
        }

        var outcome = SaveOutcome.Failed;
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, session.Cancel.Token);
            DateTime? modified = DateTimeOffset.TryParse(file.Info.Metadata?.Modified, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var date) ? date.UtcDateTime : null;
            outcome = await IncomingFile.SaveAsync(SaveFolder, x.Body, file.Info.Size, file.Item.FileName, file.Item, expectEnd: true, file.Info.Sha256, modified, stop.Token);
        }
        finally
        {
            lock (_gate)
            {
                file.Busy = false;
                file.Done = outcome != SaveOutcome.ChecksumMismatch || file.Attempts >= MaxAttempts;
                session.LastActivityUtc = DateTime.UtcNow;
                if (ReferenceEquals(_session, session) && session.Files!.Values.All(f => f.Done)) _session = null;
            }
        }

        await StatusAsync(x, outcome switch { SaveOutcome.Saved => 200, SaveOutcome.ChecksumMismatch => 422, _ => 500 }, token);
    }

    private async Task CancelAsync(HttpExchange x, CancellationToken token)
    {
        x.Query.TryGetValue("sessionId", out var id);
        lock (_gate)
        {
            if (_session is { } session && session.Address.Equals(x.RemoteAddress) && (session.Id == id || (session.Files is null && id is null)))
                EndSession(session, L.T("보낸 쪽이 취소했습니다."));
            else if (id is not null && _outgoing.TryGetValue(id, out var sending) && sending.Address.Equals(x.RemoteAddress))
                sending.Cancel.Cancel();
        }

        await StatusAsync(x, 200, token);
    }

    /// <summary><see cref="_gate"/> 안에서 호출.</summary>
    private void EndSession(ReceiveSession? session, string reason)
    {
        if (session is null) return;
        if (ReferenceEquals(_session, session)) _session = null;
        session.Cancel.Cancel();
        foreach (var file in session.Files?.Values.Where(f => !f.Done && !f.Busy) ?? []) file.Item.Fail(reason);
    }

    // ── 보내기 ──────────────────────────────────────────────────

    private sealed record Outgoing(TransferItem Item, LocalSendMessages.FileInfoDto Info, Func<Stream> Open);

    public Task SendFilesAsync(Peer peer, IReadOnlyList<string> files, CancellationToken cancellationToken)
    {
        var batch = files.Where(File.Exists).Select((path, i) =>
        {
            var info = new FileInfo(path);
            return new Outgoing(
                new TransferItem(TransferDirection.Send, info.Name, info.Length, peer.Name),
                new LocalSendMessages.FileInfoDto
                {
                    Id = "f" + i,
                    FileName = info.Name,
                    Size = info.Length,
                    FileType = LocalSendMessages.MimeType(path),
                    Metadata = new LocalSendMessages.Metadata { Modified = info.LastWriteTimeUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) },
                },
                () => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan));
        }).ToList();
        return batch.Count == 0 ? Task.CompletedTask : SendAsync(peer, batch, isText: false, cancellationToken);
    }

    /// <summary>글을 메시지로 보낸다 (휴대폰에서 바로 읽고 복사). 너무 길면 앱이 .txt 파일로 받는다.</summary>
    public async Task<TransferItem> SendTextAsync(Peer peer, string text, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var item = new TransferItem(TransferDirection.Send, TextLabel(text), bytes.Length, peer.Name);
        var info = new LocalSendMessages.FileInfoDto
        {
            Id = "f0",
            FileName = Guid.NewGuid().ToString() + ".txt",
            Size = bytes.Length,
            FileType = "text/plain",
            Preview = bytes.Length <= MessageLimit ? text : null,
        };
        await SendAsync(peer, [new Outgoing(item, info, () => new MemoryStream(bytes, writable: false))], isText: true, cancellationToken);
        return item;
    }

    /// <summary>전송 목록에 보일 한 줄.</summary>
    public static string TextLabel(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length > 60 ? line[..60] + "…" : line;
    }

    private async Task SendAsync(Peer peer, IReadOnlyList<Outgoing> batch, bool isText, CancellationToken cancellationToken)
    {
        foreach (var o in batch) TransferStarted?.Invoke(this, o.Item);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        var locked = false;
        string? sessionId = null;
        LocalSendClient? client = null;
        try
        {
            await _sendLock.WaitAsync(stop.Token);
            locked = true;
            client = new LocalSendClient(_identity, peer.Address, peer.TcpPort, peer.Secure, peer.Secure ? peer.Fingerprint : null, ConnectTimeout);
            var result = await PrepareAsync(client, peer, batch, isText, stop.Token);
            if (result?.SessionId is not { } id || result.Files is not { } tokens) return;

            sessionId = id;
            lock (_gate) _outgoing[id] = (peer.Address, stop);
            foreach (var o in batch)
            {
                if (tokens.TryGetValue(o.Info.Id!, out var fileToken)) await UploadOneAsync(client, id, fileToken, o, stop.Token);
                else o.Item.State = TransferState.Rejected; // 휴대폰에서 이 파일은 빼고 받았다
            }

            sessionId = null;
        }
        catch (OperationCanceledException)
        {
            FailRest(batch, cancellationToken.IsCancellationRequested || _cts.IsCancellationRequested ? L.T("취소했습니다.") : L.T("받는 쪽이 취소했습니다."));
            if (sessionId is not null && client is not null) await TryCancelAsync(client, sessionId);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or InvalidOperationException)
        {
            FailRest(batch, Explain(ex));
        }
        finally
        {
            lock (_gate)
            {
                foreach (var key in _outgoing.Where(p => ReferenceEquals(p.Value.Cancel, stop)).Select(p => p.Key).ToList()) _outgoing.Remove(key);
            }

            client?.Dispose();
            if (locked) _sendLock.Release();
        }
    }

    /// <summary>보낼 목록을 알리고 답을 기다린다. 더 보낼 것이 없으면(거절·글 전달 완료·오류) 항목 상태를 정하고 null.</summary>
    private async Task<LocalSendMessages.PrepareUploadResult?> PrepareAsync(LocalSendClient client, Peer peer, IReadOnlyList<Outgoing> batch, bool isText, CancellationToken token)
    {
        var request = new LocalSendMessages.PrepareUpload { Info = Self(), Files = batch.ToDictionary(o => o.Info.Id!, o => (LocalSendMessages.FileInfoDto?)o.Info) };
        string? pin = null;
        while (true)
        {
            HttpStatusCode status;
            LocalSendMessages.PrepareUploadResult? result;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(DecisionTimeout);
                try
                {
                    (status, result) = await client.PrepareUploadAsync(request, pin, timeout.Token);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new TimeoutException(L.T("받는 기기가 응답하지 않았습니다."));
                }
            }

            switch ((int)status)
            {
                case 200 when result is not null:
                    return result;
                case 204:
                    foreach (var o in batch)
                    {
                        if (isText) o.Item.Transferred = o.Item.TotalBytes;
                        o.Item.State = isText ? TransferState.Completed : TransferState.Rejected;
                    }

                    return null;
                case 401 when AskPin is { } ask:
                    pin = await ask(peer, token);
                    if (!string.IsNullOrEmpty(pin)) continue;
                    FailRest(batch, L.T("PIN이 필요합니다."));
                    return null;
                case 403:
                    foreach (var o in batch) o.Item.State = TransferState.Rejected;
                    return null;
                default:
                    FailRest(batch, Explain(status));
                    return null;
            }
        }
    }

    private static async Task UploadOneAsync(LocalSendClient client, string sessionId, string fileToken, Outgoing o, CancellationToken token)
    {
        Stream content;
        try
        {
            content = o.Open();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            o.Item.Fail(ex.Message); // 이 파일만 건너뛴다
            return;
        }

        await using (content)
        {
            o.Item.State = TransferState.Running;
            var status = await client.UploadAsync(sessionId, o.Info.Id!, fileToken, content, o.Info.Size, sent => o.Item.Transferred = sent, token);
            if ((int)status is >= 200 and < 300)
            {
                o.Item.Transferred = o.Item.TotalBytes;
                o.Item.State = TransferState.Completed;
            }
            else
            {
                o.Item.Fail(Explain(status));
            }
        }
    }

    private static async Task TryCancelAsync(LocalSendClient client, string sessionId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await client.CancelAsync(sessionId, timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
        }
    }

    private static void FailRest(IReadOnlyList<Outgoing> batch, string message)
    {
        foreach (var o in batch.Where(o => o.Item.State is TransferState.Waiting or TransferState.Running)) o.Item.Fail(message);
    }

    private static string Explain(HttpStatusCode status) => (int)status switch
    {
        401 => L.T("PIN이 필요합니다."),
        403 => L.T("받는 쪽이 취소했습니다."),
        409 => L.T("받는 기기가 다른 전송을 하고 있습니다. 잠시 뒤 다시 보내세요."),
        429 => L.T("PIN을 너무 많이 틀렸습니다. 휴대폰에서 LocalSend를 다시 열어 주세요."),
        _ => L.F("받는 기기에서 오류가 났습니다 (HTTP {0}).", (int)status),
    };

    private static string Explain(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is AuthenticationException) return L.T("기기를 확인하지 못했습니다. 목록을 새로 고친 뒤 다시 보내세요.");
            if (e is SocketException) return L.T("기기에 연결하지 못했습니다. 휴대폰 화면이 켜져 있고 LocalSend가 열려 있는지 확인하세요.");
        }

        return ex is HttpRequestException { InnerException: { } inner } ? inner.Message : ex.Message;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _discovery.Dispose();
        _server?.Dispose();
        _server = null;
        lock (_gate) EndSession(_session, L.T("취소했습니다."));
        TransferStarted = null;
        TextReceived = null;
        PeersChanged = null;
    }
}
