using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using SideBySide.Modules.DirectConnect;

namespace SideBySide.Modules.Tests;

/// <summary>
/// LocalSend v2.2 호환. 휴대폰 역할은 앱 코드를 쓰지 않고 공식 문서의 JSON·경로를 그대로 말하는 HttpClient/서버로 대신한다.
/// </summary>
public sealed class LocalSendTests
{
    private static readonly X509Certificate2 PcCert = LocalSendIdentity.Create();
    private static readonly X509Certificate2 PhoneCert = LocalSendIdentity.Create();

    private static LocalSendService Pc(string folder, bool receive = true)
    {
        var service = new LocalSendService(PcCert, new LocalSendOptions { Port = 0, AllowLoopback = true, Discover = false })
        {
            SelfName = "My PC",
            SaveFolder = folder,
            ReceivingEnabled = receive,
        };
        service.Start();
        return service;
    }

    /// <summary>휴대폰 앱처럼 서버 인증서 지문을 확인하고 자기 인증서를 내미는 클라이언트.</summary>
    private static HttpClient Phone(LocalSendService pc, X509Certificate2? cert = null, bool withCert = true)
    {
        var handler = new SocketsHttpHandler { UseProxy = false };
        handler.SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, server, _, _) => LocalSendIdentity.Fingerprint(server!) == LocalSendIdentity.Fingerprint(PcCert),
        };
        if (withCert) handler.SslOptions.ClientCertificateContext = SslStreamCertificateContext.Create(cert ?? PhoneCert, null, offline: true);
        return new HttpClient(handler) { BaseAddress = new Uri($"https://127.0.0.1:{pc.Port}/api/localsend/v2/"), Timeout = TimeSpan.FromSeconds(20) };
    }

    private static string Info(string? fingerprint = null) =>
        $$"""{"alias":"Galaxy S24","version":"2.2","deviceModel":"Samsung","deviceType":"mobile","fingerprint":"{{fingerprint ?? LocalSendIdentity.Fingerprint(PhoneCert)}}","port":53317,"protocol":"https","download":false}""";

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static StringContent Prepare(params (string Id, string Name, byte[] Body)[] files)
    {
        var entries = files.Select(f =>
            JsonSerializer.Serialize(f.Id) + ":" + JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["id"] = f.Id,
                ["fileName"] = f.Name,
                ["size"] = f.Body.Length,
                ["fileType"] = "image/jpeg",
                ["sha256"] = Convert.ToHexString(SHA256.HashData(f.Body)).ToLowerInvariant(),
                ["metadata"] = new Dictionary<string, string> { ["modified"] = "2021-01-02T12:34:56Z" },
            }));
        return Json("{\"info\":" + Info() + ",\"files\":{" + string.Join(",", entries) + "}}");
    }

    private static async Task<(string Session, Dictionary<string, string> Tokens)> AcceptedAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        return (root.GetProperty("sessionId").GetString()!, root.GetProperty("files").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!));
    }

    private static string Upload(string session, string file, string token) => $"upload?sessionId={session}&fileId={Uri.EscapeDataString(file)}&token={token}";

    // ── 신원 ────────────────────────────────────────────────────

    [Fact]
    public void Identity_is_a_plain_v3_rsa_certificate_and_survives_saving()
    {
        using var restored = LocalSendIdentity.Load(LocalSendIdentity.Save(PcCert));

        Assert.NotNull(restored);
        Assert.True(restored.HasPrivateKey);
        Assert.Equal(LocalSendIdentity.Fingerprint(PcCert), LocalSendIdentity.Fingerprint(restored));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(PcCert.RawData)), LocalSendIdentity.Fingerprint(PcCert));
        Assert.Equal(3, PcCert.Version);
        Assert.Equal(2048, PcCert.GetRSAPublicKey()!.KeySize);
        Assert.Empty(PcCert.Extensions);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not base64!")]
    [InlineData("AAAA")]
    public void Unreadable_identity_is_ignored(string? saved) => Assert.Null(LocalSendIdentity.Load(saved));

    // ── 이름 ────────────────────────────────────────────────────

    [Theory]
    [InlineData("a.jpg", "a.jpg")]
    [InlineData("여행/첫째 날/a.jpg", @"여행\첫째 날\a.jpg")]
    [InlineData("../../evil.dll", "evil.dll")]
    [InlineData("/etc/./passwd", @"etc\passwd")]
    [InlineData(@"C:\Windows\x.dll", @"C_\Windows\x.dll")]
    [InlineData("CON/nul.txt", @"_CON\_nul.txt")]
    [InlineData("a//b.txt", @"a\b.txt")]
    [InlineData("..", "file")]
    [InlineData("", "file")]
    public void Relative_paths_keep_folders_but_never_escape(string input, string expected) => Assert.Equal(expected, Protocol.SanitizeRelativePath(input));

    // ── 받기 ────────────────────────────────────────────────────

    [Fact]
    public async Task Register_answers_with_this_pc()
    {
        using var d = new TempDir();
        using var pc = Pc(d.Path);
        using var phone = Phone(pc);

        var response = await phone.PostAsync("register", Json(Info()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("My PC", body.GetProperty("alias").GetString());
        Assert.Equal("2.2", body.GetProperty("version").GetString());
        Assert.Equal("desktop", body.GetProperty("deviceType").GetString());
        Assert.Equal(LocalSendIdentity.Fingerprint(PcCert), body.GetProperty("fingerprint").GetString());
        Assert.False(body.GetProperty("download").GetBoolean());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // 1.17 이전 앱은 클라이언트 인증서를 내밀지 않는다
    public async Task Receives_files_with_folders_and_dates(bool withCert)
    {
        using var d = new TempDir();
        using var pc = Pc(d.Path);
        IncomingRequest? asked = null;
        pc.Approve = (r, _) => { asked = r; return Task.FromResult(true); };
        using var phone = Phone(pc, withCert: withCert);
        var photo = RandomNumberGenerator.GetBytes(3_000_000);
        var note = Encoding.UTF8.GetBytes("hello");

        var (session, tokens) = await AcceptedAsync(await phone.PostAsync("prepare-upload", Prepare(("id 1", "Trip/사진.jpg", photo), ("b", "note.txt", note))));
        var chunked = new HttpRequestMessage(HttpMethod.Post, Upload(session, "id 1", tokens["id 1"])) { Content = new ByteArrayContent(photo) };
        chunked.Headers.TransferEncodingChunked = true; // 앱은 파일을 스트림으로 보내 길이를 밝히지 않는다
        var results = await Task.WhenAll(phone.SendAsync(chunked), phone.PostAsync(Upload(session, "b", tokens["b"]), new ByteArrayContent(note)));

        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(photo, File.ReadAllBytes(Path.Combine(d.Path, "Trip", "사진.jpg")));
        Assert.Equal("hello", File.ReadAllText(Path.Combine(d.Path, "note.txt")));
        Assert.Equal(new DateTime(2021, 1, 2, 12, 34, 56, DateTimeKind.Utc), File.GetLastWriteTimeUtc(Path.Combine(d.Path, "note.txt")));
        Assert.Empty(Directory.GetFiles(d.Path, "*.part", SearchOption.AllDirectories));
        Assert.Equal(2, asked!.FileCount);
        Assert.Equal(photo.Length + note.Length, asked.FileSize);
        Assert.Equal("Galaxy S24", asked.SenderName);
        // 인증서로 증명한 기기만 '항상 받기'로 기억할 수 있다
        Assert.Equal(withCert ? LocalSendService.PeerId(LocalSendIdentity.Fingerprint(PhoneCert)) : null, asked.TrustId);

        // 끝난 세션은 자리를 비운다
        await AcceptedAsync(await phone.PostAsync("prepare-upload", Prepare(("c", "c.txt", note))));
    }

    [Fact]
    public async Task Rejected_request_gets_403_and_frees_the_slot()
    {
        using var d = new TempDir();
        using var pc = Pc(d.Path);
        pc.Approve = (_, _) => Task.FromResult(false);
        using var phone = Phone(pc);

        for (var i = 0; i < 2; i++)
            Assert.Equal(HttpStatusCode.Forbidden, (await phone.PostAsync("prepare-upload", Prepare(("a", "a.txt", [1])))).StatusCode);
        Assert.Empty(Directory.GetFileSystemEntries(d.Path));
    }

    [Fact]
    public async Task Impersonating_another_fingerprint_is_refused()
    {
        using var d = new TempDir();
        using var pc = Pc(d.Path);
        using var stranger = LocalSendIdentity.Create();
        using var phone = Phone(pc, stranger);

        Assert.Equal(HttpStatusCode.Forbidden, (await phone.PostAsync("prepare-upload", Prepare(("a", "a.txt", [1])))).StatusCode);
    }

    [Fact]
    public async Task Upload_needs_the_right_token_and_works_once()
    {
        using var d = new TempDir();
        using var pc = Pc(d.Path);
        using var phone = Phone(pc);
        var (session, tokens) = await AcceptedAsync(await phone.PostAsync("prepare-upload", Prepare(("a", "a.txt", [1]), ("b", "b.txt", [2]))));

        Assert.Equal(HttpStatusCode.BadRequest, (await phone.PostAsync("upload?sessionId=" + session, new ByteArrayContent([1]))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await phone.PostAsync(Upload(session, "a", tokens["b"]), new ByteArrayContent([1]))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await phone.PostAsync(Upload("other", "a", tokens["a"]), new ByteArrayContent([1]))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await phone.PostAsync(Upload(session, "a", tokens["a"]), new ByteArrayContent([1]))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await phone.PostAsync(Upload(session, "a", tokens["a"]), new ByteArrayContent([1]))).StatusCode);
        Assert.Single(Directory.GetFiles(d.Path));
    }

    [Fact]
    public async Task Damaged_file_is_reported_and_can_be_retried()
    {
        using var d = new TempDir();
        using var pc = Pc(d.Path);
        using var phone = Phone(pc);
        var (session, tokens) = await AcceptedAsync(await phone.PostAsync("prepare-upload", Prepare(("a", "a.txt", [1, 2, 3]))));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await phone.PostAsync(Upload(session, "a", tokens["a"]), new ByteArrayContent([1, 2, 4]))).StatusCode);
        Assert.Empty(Directory.GetFiles(d.Path));
        Assert.Equal(HttpStatusCode.OK, (await phone.PostAsync(Upload(session, "a", tokens["a"]), new ByteArrayContent([1, 2, 3]))).StatusCode);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(Path.Combine(d.Path, "a.txt")));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task Wrong_size_leaves_nothing(int actual)
    {
        using var d = new TempDir();
        using var pc = Pc(d.Path);
        using var phone = Phone(pc);
        var (session, tokens) = await AcceptedAsync(await phone.PostAsync("prepare-upload", Prepare(("a", "a.txt", [1, 2, 3]))));

        Assert.Equal(HttpStatusCode.InternalServerError, (await phone.PostAsync(Upload(session, "a", tokens["a"]), new ByteArrayContent(new byte[actual]))).StatusCode);
        Assert.Empty(Directory.GetFiles(d.Path));
    }

    [Fact]
    public async Task Second_sender_is_told_busy_until_the_first_cancels()
    {
        using var d = new TempDir();
        using var pc = Pc(d.Path);
        var asked = new TaskCompletionSource();
        var withdrawn = new TaskCompletionSource();
        pc.Approve = async (_, token) =>
        {
            asked.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { withdrawn.TrySetResult(); }
            return false;
        };
        using var phone = Phone(pc);
        using var hangUp = new CancellationTokenSource();
        var first = phone.PostAsync("prepare-upload", Prepare(("a", "a.txt", [1])), hangUp.Token);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(HttpStatusCode.Conflict, (await phone.PostAsync("prepare-upload", Prepare(("b", "b.txt", [1])))).StatusCode);

        // 휴대폰에서 기다리다 취소하면(연결 끊김) PC의 확인 창도 거둔다
        hangUp.Cancel();
        await withdrawn.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        pc.Approve = null;
        HttpResponseMessage again;
        var tries = 0;
        while ((again = await phone.PostAsync("prepare-upload", Prepare(("b", "b.txt", [1])))).StatusCode == HttpStatusCode.Conflict && tries++ < 50) await Task.Delay(50);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
    }

    [Fact]
    public async Task Cancel_ends_the_running_session()
    {
        using var d = new TempDir();
        using var pc = Pc(d.Path);
        using var phone = Phone(pc);
        var (session, tokens) = await AcceptedAsync(await phone.PostAsync("prepare-upload", Prepare(("a", "a.txt", [1]))));

        Assert.Equal(HttpStatusCode.OK, (await phone.PostAsync("cancel?sessionId=" + session, null)).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await phone.PostAsync(Upload(session, "a", tokens["a"]), new ByteArrayContent([1]))).StatusCode);
        await AcceptedAsync(await phone.PostAsync("prepare-upload", Prepare(("b", "b.txt", [1]))));
    }

    [Fact]
    public async Task Text_message_arrives_as_text_not_as_a_file()
    {
        using var d = new TempDir();
        using var pc = Pc(d.Path);
        IncomingText? got = null;
        pc.TextReceived += (_, t) => got = t;
        using var phone = Phone(pc);

        var response = await phone.PostAsync("prepare-upload", Json(
            "{\"info\":" + Info() + ""","files":{"t":{"id":"t","fileName":"t.txt","size":19,"fileType":"text/plain","preview":"https://example.com"}}}"""));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("https://example.com", got?.Text);
        Assert.Equal("Galaxy S24", got?.SenderName);
        Assert.Empty(Directory.GetFiles(d.Path));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"info":{"alias":"x"},"files":{}}""")]
    [InlineData("""{"info":null,"files":{"a":null}}""")]
    [InlineData("""{"info":{"alias":"x"},"files":{"a":{"id":"a","fileName":"a","size":-1}}}""")]
    public async Task Broken_requests_get_400(string body)
    {
        using var d = new TempDir();
        using var pc = Pc(d.Path);
        using var phone = Phone(pc, withCert: false);
        Assert.Equal(HttpStatusCode.BadRequest, (await phone.PostAsync("prepare-upload", Json(body))).StatusCode);
    }

    // ── HTTP 서버 방어 ──────────────────────────────────────────

    [Theory]
    [InlineData("POST /x HTTP/1.1\r\nHost: a\r\nContent-Length: 3\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n", "400")]
    [InlineData("POST /x HTTP/1.1\r\nHost: a\r\nContent-Length: -1\r\n\r\n", "400")]
    [InlineData("POST /x HTTP/1.1\r\nHost: a\r\nContent-Length: 1\r\nContent-Length: 2\r\n\r\nab", "400")]
    [InlineData("GARBAGE\r\n\r\n", "400")]
    [InlineData("GET /x HTTP/1.1\r\n Folded: a\r\n\r\n", "400")]
    [InlineData("GET /%zz%2 HTTP/1.1\r\nHost: a\r\n\r\n", "200")]
    public async Task Malformed_http_is_refused(string raw, string status)
    {
        using var server = new MiniHttpServer((x, t) => x.RespondAsync(200, "text/plain", "ok"u8.ToArray(), t), 0, allowLoopback: true);
        server.Start();
        Assert.StartsWith("HTTP/1.1 " + status, await RawAsync(server.Port, raw));
    }

    [Fact]
    public async Task Endless_headers_are_cut_off()
    {
        using var server = new MiniHttpServer((x, t) => x.RespondAsync(200, "text/plain", "ok"u8.ToArray(), t), 0, allowLoopback: true);
        server.Start();
        Assert.StartsWith("HTTP/1.1 431", await RawAsync(server.Port, "GET / HTTP/1.1\r\nX: " + new string('a', MiniHttpServer.MaxHeaderBytes + 10)));
    }

    [Fact]
    public async Task Connection_is_reused_even_when_the_handler_ignored_the_body()
    {
        using var server = new MiniHttpServer((x, t) => x.RespondAsync(200, "text/plain", Encoding.UTF8.GetBytes(x.Path), t), 0, allowLoopback: true);
        server.Start();
        var reply = await RawAsync(server.Port,
            "POST /one HTTP/1.1\r\nHost: a\r\nContent-Length: 4\r\n\r\nbodyPOST /two HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\n\r\n3;x=y\r\nabc\r\n0\r\nT: v\r\n\r\nGET /three HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n");
        Assert.Contains("/one", reply);
        Assert.Contains("/two", reply);
        Assert.EndsWith("/three", reply);
    }

    private static async Task<string> RawAsync(int port, string request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        client.Client.Shutdown(SocketShutdown.Send);
        using var cts = new CancellationTokenSource(10_000);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(cts.Token);
    }

    // ── 보내기 (휴대폰 = 문서대로 답하는 서버) ──────────────────

    private sealed class FakePhone : IDisposable
    {
        private readonly MiniHttpServer _server;

        public FakePhone(Func<HttpExchange, CancellationToken, Task> handler)
        {
            _server = new MiniHttpServer(handler, 0, allowLoopback: true, PhoneCert);
            _server.Start();
        }

        public int Port => _server.Port;

        public Peer Peer(string? fingerprint = null) => LocalSendService.CreatePeer(
            fingerprint ?? LocalSendIdentity.Fingerprint(PhoneCert), "Galaxy S24", "mobile", IPAddress.Loopback, Port, secure: true);

        public void Dispose() => _server.Dispose();
    }

    private static async Task<string> BodyAsync(HttpExchange x) => await new StreamReader(x.Body).ReadToEndAsync();

    [Fact]
    public async Task Sends_files_and_marks_skipped_ones()
    {
        using var d = new TempDir();
        var a = d.File("가나.txt", "alpha");
        var b = d.File("b.txt", "bravo");
        JsonElement asked = default;
        string? clientFingerprint = null;
        var uploads = new List<string>();
        using var phone = new FakePhone(async (x, t) =>
        {
            if (x.Path.EndsWith("/prepare-upload"))
            {
                clientFingerprint = x.ClientFingerprint;
                asked = JsonDocument.Parse(await BodyAsync(x)).RootElement;
                var first = asked.GetProperty("files").EnumerateObject().First(f => f.Value.GetProperty("fileName").GetString() == "가나.txt").Name;
                await x.RespondAsync(200, "application/json", Encoding.UTF8.GetBytes("{\"sessionId\":\"s 1\",\"files\":{\"" + first + "\":\"tok\"}}"), t);
                return;
            }

            uploads.Add($"{x.Path}|{x.Query["sessionId"]}|{x.Query["token"]}|{await BodyAsync(x)}");
            await x.RespondAsync(200, null, [], t);
        });
        using var pc = Pc(d.Dir("inbox"));
        var items = new List<TransferItem>();
        pc.TransferStarted += (_, i) => items.Add(i);

        await pc.SendFilesAsync(phone.Peer(), [a, b], CancellationToken.None);

        Assert.Equal("/api/localsend/v2/upload|s 1|tok|alpha", Assert.Single(uploads));
        Assert.Equal(LocalSendIdentity.Fingerprint(PcCert), clientFingerprint);
        var info = asked.GetProperty("info");
        Assert.Equal("My PC", info.GetProperty("alias").GetString());
        Assert.Equal("https", info.GetProperty("protocol").GetString());
        Assert.Equal(pc.Port, info.GetProperty("port").GetInt32());
        Assert.Equal(LocalSendIdentity.Fingerprint(PcCert), info.GetProperty("fingerprint").GetString());
        var file = asked.GetProperty("files").EnumerateObject().First();
        Assert.Equal(file.Name, file.Value.GetProperty("id").GetString());
        Assert.Equal(5, file.Value.GetProperty("size").GetInt64());
        Assert.Equal("text/plain", file.Value.GetProperty("fileType").GetString());
        Assert.Equal([TransferState.Completed, TransferState.Rejected], items.Select(i => i.State));
    }

    [Fact]
    public async Task Sends_text_as_a_message()
    {
        using var d = new TempDir();
        JsonElement asked = default;
        using var phone = new FakePhone(async (x, t) =>
        {
            asked = JsonDocument.Parse(await BodyAsync(x)).RootElement;
            await x.RespondAsync(204, null, [], t);
        });
        using var pc = Pc(d.Path);

        var item = await pc.SendTextAsync(phone.Peer(), "안녕 https://example.com", CancellationToken.None);

        Assert.Equal(TransferState.Completed, item.State);
        var file = Assert.Single(asked.GetProperty("files").EnumerateObject()).Value;
        Assert.Equal("안녕 https://example.com", file.GetProperty("preview").GetString());
        Assert.Equal("text/plain", file.GetProperty("fileType").GetString());
        Assert.Equal(Encoding.UTF8.GetByteCount("안녕 https://example.com"), file.GetProperty("size").GetInt64());
    }

    [Theory]
    [InlineData(403, TransferState.Rejected)]
    [InlineData(409, TransferState.Failed)]
    [InlineData(500, TransferState.Failed)]
    public async Task Refusals_are_shown(int status, TransferState expected)
    {
        using var d = new TempDir();
        using var phone = new FakePhone((x, t) => x.RespondAsync(status, null, [], t));
        using var pc = Pc(d.Dir("inbox"));
        TransferItem? item = null;
        pc.TransferStarted += (_, i) => item = i;
        await pc.SendFilesAsync(phone.Peer(), [d.File("a.txt", "x")], CancellationToken.None);
        Assert.Equal(expected, item!.State);
    }

    [Fact]
    public async Task Asks_for_the_pin_until_it_is_right()
    {
        using var d = new TempDir();
        using var phone = new FakePhone((x, t) => x.RespondAsync(x.Query.GetValueOrDefault("pin") == "42 7" ? 204 : 401, null, [], t));
        using var pc = Pc(d.Path);
        var answers = new Queue<string?>(["1", "42 7"]);
        pc.AskPin = (_, _) => Task.FromResult(answers.Dequeue());

        Assert.Equal(TransferState.Completed, (await pc.SendTextAsync(phone.Peer(), "hi", CancellationToken.None)).State);
        Assert.Empty(answers);

        pc.AskPin = (_, _) => Task.FromResult<string?>(null);
        Assert.Equal(TransferState.Failed, (await pc.SendTextAsync(phone.Peer(), "hi", CancellationToken.None)).State);
    }

    [Fact]
    public async Task Never_sends_to_a_device_with_a_different_certificate()
    {
        using var d = new TempDir();
        var reached = false;
        using var phone = new FakePhone((x, t) => { reached = true; return x.RespondAsync(204, null, [], t); });
        using var pc = Pc(d.Path);

        var item = await pc.SendTextAsync(phone.Peer(new string('0', 64)), "secret", CancellationToken.None);

        Assert.Equal(TransferState.Failed, item.State);
        Assert.False(reached);
    }

    [Fact]
    public async Task Two_pcs_talk_to_each_other()
    {
        using var d = new TempDir();
        using var from = new LocalSendService(PhoneCert, new LocalSendOptions { Port = 0, AllowLoopback = true, Discover = false }) { SaveFolder = d.Dir("x"), ReceivingEnabled = true };
        from.Start();
        using var to = Pc(d.Dir("inbox"));
        var big = Path.Combine(d.Path, "big.bin");
        File.WriteAllBytes(big, RandomNumberGenerator.GetBytes(5_000_001));

        await from.SendFilesAsync(LocalSendService.CreatePeer(LocalSendIdentity.Fingerprint(PcCert), "PC", "desktop", IPAddress.Loopback, to.Port, secure: true), [big, d.File("empty.txt", "")], CancellationToken.None);

        Assert.Equal(File.ReadAllBytes(big), File.ReadAllBytes(Path.Combine(d.Path, "inbox", "big.bin")));
        Assert.Equal(0, new FileInfo(Path.Combine(d.Path, "inbox", "empty.txt")).Length);
    }

    // ── 탐색 ────────────────────────────────────────────────────

    [Fact]
    public void Announcement_matches_the_spec()
    {
        var json = JsonDocument.Parse(LocalSendMessages.Announcement("My PC", "AB12", 53317)).RootElement;
        Assert.Equal("My PC", json.GetProperty("alias").GetString());
        Assert.Equal("2.2", json.GetProperty("version").GetString());
        Assert.Equal("desktop", json.GetProperty("deviceType").GetString());
        Assert.Equal("AB12", json.GetProperty("fingerprint").GetString());
        Assert.Equal(53317, json.GetProperty("port").GetInt32());
        Assert.Equal("https", json.GetProperty("protocol").GetString());
        Assert.False(json.GetProperty("download").GetBoolean());
        Assert.True(json.GetProperty("announce").GetBoolean());
    }

    [Theory]
    [InlineData(true, "register")]
    [InlineData(false, "info")] // 받기가 꺼져 있으면 이 PC를 알리지 않고 상대만 확인한다
    public async Task Answers_an_announcement_over_http_and_lists_the_phone(bool receiving, string expectedPath)
    {
        using var d = new TempDir();
        var paths = new List<string>();
        using var phone = new FakePhone(async (x, t) =>
        {
            lock (paths) paths.Add(x.Path);
            await BodyAsync(x);
            await x.RespondAsync(200, "application/json", Encoding.UTF8.GetBytes(Info("claimed-but-ignored")), t);
        });
        using var pc = Pc(d.Path, receiving);

        await pc.HandleDatagramAsync(Encoding.UTF8.GetBytes(Info().Replace("53317", phone.Port.ToString()).Replace("}", ",\"announce\":true}")), IPAddress.Loopback);

        var peer = Assert.Single(pc.Peers);
        Assert.Equal("/api/localsend/v2/" + expectedPath, Assert.Single(paths));
        Assert.Equal(LocalSendService.PeerId(LocalSendIdentity.Fingerprint(PhoneCert)), peer.Id); // 본문이 아니라 인증서의 지문
        Assert.Equal("Galaxy S24", peer.Name);
        Assert.True(peer.IsPhone);
        Assert.Equal(PeerKind.LocalSend, peer.Kind);
        Assert.Equal(phone.Port, peer.TcpPort);
    }

    [Fact]
    public async Task Ignores_its_own_announcement_and_garbage()
    {
        using var d = new TempDir();
        using var pc = Pc(d.Path);
        await pc.HandleDatagramAsync(LocalSendMessages.Announcement("My PC", LocalSendIdentity.Fingerprint(PcCert), pc.Port), IPAddress.Loopback);
        await pc.HandleDatagramAsync("{"u8.ToArray(), IPAddress.Loopback);
        await pc.HandleDatagramAsync("[1]"u8.ToArray(), IPAddress.Loopback);
        await pc.HandleDatagramAsync(Encoding.UTF8.GetBytes(Info()), IPAddress.Parse("8.8.8.8"));
        Assert.Empty(pc.Peers);
    }

    [Fact]
    public async Task Phone_that_registers_is_listed_after_calling_it_back()
    {
        using var d = new TempDir();
        using var server = new FakePhone((x, t) => x.RespondAsync(200, "application/json", Encoding.UTF8.GetBytes(Info()), t));
        using var pc = Pc(d.Path);
        var found = new TaskCompletionSource();
        pc.PeersChanged += (_, _) => found.TrySetResult();
        using var phone = Phone(pc);

        await phone.PostAsync("register", Json(Info().Replace("53317", server.Port.ToString())));

        await found.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("Galaxy S24", Assert.Single(pc.Peers).Name);
    }

    [Fact]
    public async Task Receiving_off_opens_no_port()
    {
        using var d = new TempDir();
        using var pc = Pc(d.Path, receive: false);
        Assert.Equal(0, pc.Port);
        pc.ReceivingEnabled = true;
        pc.ApplyReceiving();
        Assert.NotEqual(0, pc.Port);
        using var phone = Phone(pc);
        Assert.Equal(HttpStatusCode.OK, (await phone.GetAsync("info")).StatusCode);
        pc.ReceivingEnabled = false;
        pc.ApplyReceiving();
        Assert.Equal(0, pc.Port);
    }
}
