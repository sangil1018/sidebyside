using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SideBySide.Modules.DirectConnect;

/// <summary>
/// LAN 전용 작은 HTTP/1.1 서버 (LocalSend 받기, 휴대폰 브라우저 페이지).
/// HttpListener는 관리자 권한(URL ACL)이, Kestrel은 사용자 PC에 없을 수 있는 ASP.NET 런타임이 필요해 직접 둔다.
/// 사설 주소만 받고, 헤더 크기·시간·동시 연결을 제한하며, 길이가 모호한 요청은 거절한다.
/// </summary>
internal sealed class MiniHttpServer : IDisposable
{
    public const int MaxHeaderBytes = 16 * 1024;
    private const int MaxConnections = 96;
    private const int MaxConnectionsPerAddress = 24;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

    private readonly Func<HttpExchange, CancellationToken, Task> _handler;
    private readonly int _preferredPort;
    private readonly bool _allowLoopback;
    private readonly SslServerAuthenticationOptions? _tls;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<IPAddress, int> _perAddress = new();
    private TcpListener? _listener;
    private int _connections;

    /// <param name="certificate">있으면 HTTPS. 클라이언트 인증서는 요청하되 없어도 받는다 (확인은 처리기가 <see cref="HttpExchange.ClientFingerprint"/>로).</param>
    public MiniHttpServer(Func<HttpExchange, CancellationToken, Task> handler, int preferredPort, bool allowLoopback = false, X509Certificate2? certificate = null)
    {
        _handler = handler;
        _preferredPort = preferredPort;
        _allowLoopback = allowLoopback;
        if (certificate is null) return;
        _tls = new SslServerAuthenticationOptions
        {
            ServerCertificateContext = SslStreamCertificateContext.Create(certificate, null, offline: true),
            ClientCertificateRequired = true,
            // 자체 서명 인증서끼리라 발급 기관은 확인할 수 없다. TLS가 개인 키 소유를 증명하고, 신원은 지문으로 판단한다.
            RemoteCertificateValidationCallback = (_, _, _, _) => true,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            // 이어받은 TLS 세션은 예전 연결의 인증서를 물려준다 → 연결마다 신원을 새로 증명하게 한다
            AllowTlsResume = false,
            ApplicationProtocols = [SslApplicationProtocol.Http11],
        };
    }

    public int Port { get; private set; }

    public void Start()
    {
        var listener = new TcpListener(IPAddress.Any, _preferredPort);
        try
        {
            listener.Start();
        }
        catch (SocketException) when (_preferredPort != 0)
        {
            listener = new TcpListener(IPAddress.Any, 0); // 같은 PC의 LocalSend 앱 등이 쓰고 있으면 임의 포트
            listener.Start();
        }

        _listener = listener;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = AcceptLoopAsync(listener, _cts.Token);
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token);
            }
            catch (SocketException) when (!token.IsCancellationRequested)
            {
                await Task.Delay(50, CancellationToken.None); // 받자마자 끊긴 연결 등 일시적 오류
                continue;
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or InvalidOperationException)
            {
                return;
            }

            if (client.Client.RemoteEndPoint is not IPEndPoint remote || !Protocol.IsLocalNetwork(remote.Address, _allowLoopback))
            {
                client.Dispose();
                continue;
            }

            var address = remote.Address;
            var total = Interlocked.Increment(ref _connections);
            var mine = _perAddress.AddOrUpdate(address, 1, (_, n) => n + 1);
            _ = Task.Run(async () =>
            {
                try
                {
                    if (total <= MaxConnections && mine <= MaxConnectionsPerAddress) await ServeAsync(client, address, token);
                }
                catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or TimeoutException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
                {
                    // 상대가 끊었거나 TLS가 맞지 않는다 → 이 연결만 버린다
                }
                finally
                {
                    client.Dispose();
                    Interlocked.Decrement(ref _connections);
                    _perAddress.AddOrUpdate(address, 0, (_, n) => Math.Max(0, n - 1));
                }
            }, CancellationToken.None);
        }
    }

    private async Task ServeAsync(TcpClient client, IPAddress address, CancellationToken token)
    {
        client.NoDelay = true;
        Stream stream = client.GetStream();
        string? fingerprint = null;
        if (_tls is not null)
        {
            var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
            handshake.CancelAfter(HandshakeTimeout);
            await ssl.AuthenticateAsServerAsync(_tls, handshake.Token);
            if (ssl.RemoteCertificate is { } remoteCertificate) fingerprint = LocalSendIdentity.Fingerprint(remoteCertificate);
            stream = ssl;
        }

        await using var _ = stream;
        var reader = new HttpReader(stream);
        while (!token.IsCancellationRequested)
        {
            HttpExchange? exchange;
            try
            {
                exchange = await HttpExchange.ReadAsync(reader, stream, address, fingerprint, IdleTimeout, HeaderTimeout, token);
            }
            catch (HttpFormatException ex)
            {
                await HttpExchange.WriteErrorAsync(stream, ex.Status, token);
                await LingerAsync(client, stream, token);
                return;
            }

            if (exchange is null) return;
            try
            {
                await _handler(exchange, token);
                if (!exchange.HasResponded) await exchange.RespondAsync(500, null, [], token);
            }
            catch (HttpFormatException ex)
            {
                if (!exchange.HasResponded) await exchange.RespondAsync(ex.Status, null, [], token);
                exchange.KeepAlive = false;
            }

            if (!exchange.KeepAlive || !await exchange.TryDrainAsync(token))
            {
                await LingerAsync(client, stream, token);
                return;
            }
        }
    }

    /// <summary>읽지 않은 본문이 남은 채 닫으면 상대가 응답 대신 '연결 재설정'을 볼 수 있다 → 잠깐 받아서 버린다.</summary>
    private static async Task LingerAsync(TcpClient client, Stream stream, CancellationToken token)
    {
        if (stream is SslStream ssl) await ssl.ShutdownAsync();
        else client.Client.Shutdown(SocketShutdown.Send);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(1));
        var trash = new byte[16 * 1024];
        while (await stream.ReadAsync(trash, cts.Token) > 0)
        {
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener?.Stop();
        _listener = null;
        Port = 0;
    }
}

/// <summary>요청 형식이 잘못됐다 (응답 코드 포함).</summary>
internal sealed class HttpFormatException(int status) : IOException("HTTP " + status.ToString(CultureInfo.InvariantCulture))
{
    public int Status { get; } = status;
}

/// <summary>연결 하나의 읽기 버퍼. 요청 사이에 남은 바이트를 다음 요청으로 넘긴다.</summary>
internal sealed class HttpReader(Stream stream)
{
    private readonly byte[] _buffer = new byte[32 * 1024];
    private int _start, _end;
    private Task<int>? _pending;

    /// <summary>버퍼에 더 채운다. 상대가 닫았으면 false. 기다리다 만 읽기는 취소하지 않고 다음 호출이 이어받는다 (스트림을 망가뜨리지 않게).</summary>
    private async Task<bool> FillAsync(TimeSpan timeout, CancellationToken token)
    {
        if (_pending is null)
        {
            if (_start == _end) _start = _end = 0;
            else if (_end == _buffer.Length)
            {
                Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                _end -= _start;
                _start = 0;
            }

            if (_end == _buffer.Length) throw new HttpFormatException(431);
            _pending = stream.ReadAsync(_buffer, _end, _buffer.Length - _end, CancellationToken.None);
        }

        var read = await _pending.WaitAsync(timeout, token);
        _pending = null;
        _end += read;
        return read > 0;
    }

    /// <summary>상대가 연결을 닫을 때까지 기다린다. 다음 요청이 먼저 오면 닫히지 않은 것으로 보고 취소될 때까지 기다린다.</summary>
    public async Task WaitForDisconnectAsync(CancellationToken token)
    {
        try
        {
            if (_start == _end && !await FillAsync(Timeout.InfiniteTimeSpan, token)) return;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return;
        }

        await Task.Delay(Timeout.Infinite, token);
    }

    /// <summary>줄 하나 (CRLF 제외). 연결이 닫혔으면 null.</summary>
    public async Task<string?> ReadLineAsync(int maxLength, TimeSpan timeout, CancellationToken token)
    {
        var line = new StringBuilder();
        while (true)
        {
            while (_start < _end)
            {
                var c = _buffer[_start++];
                if (c == '\n')
                {
                    if (line.Length > 0 && line[^1] == '\r') line.Length--;
                    return line.ToString();
                }

                if (line.Length >= maxLength) throw new HttpFormatException(431);
                line.Append((char)c);
            }

            if (!await FillAsync(timeout, token)) return line.Length == 0 ? null : throw new HttpFormatException(400);
        }
    }

    public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken token)
    {
        if (destination.Length == 0) return 0;
        if (_start == _end)
        {
            if (_pending is null) return await stream.ReadAsync(destination, token); // 큰 본문은 버퍼를 거치지 않는다
            if (!await FillAsync(Timeout.InfiniteTimeSpan, token)) return 0;
        }

        var count = Math.Min(destination.Length, _end - _start);
        _buffer.AsMemory(_start, count).CopyTo(destination);
        _start += count;
        return count;
    }
}

/// <summary>요청 하나와 그 응답.</summary>
internal sealed class HttpExchange
{
    private const long MaxDrain = 1 << 20;
    private readonly HttpReader _reader;
    private readonly Stream _stream;
    private readonly BodyStream _body;

    private HttpExchange(HttpReader reader, Stream stream, string method, string target, Dictionary<string, string> headers, IPAddress remote, string? fingerprint)
    {
        _reader = reader;
        _stream = stream;
        Method = method;
        Headers = headers;
        RemoteAddress = remote;
        ClientFingerprint = fingerprint;
        var question = target.IndexOf('?');
        Path = Uri.UnescapeDataString(question < 0 ? target : target[..question]);
        Query = ParseQuery(question < 0 ? string.Empty : target[(question + 1)..]);

        var chunked = false;
        if (headers.TryGetValue("Transfer-Encoding", out var encoding))
        {
            if (!encoding.Equals("chunked", StringComparison.OrdinalIgnoreCase) || headers.ContainsKey("Content-Length")) throw new HttpFormatException(400);
            chunked = true;
        }

        long length = 0;
        if (headers.TryGetValue("Content-Length", out var text) && !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out length)) throw new HttpFormatException(400);
        ContentLength = chunked ? null : length;
        var expects = headers.TryGetValue("Expect", out var expect) && expect.Equals("100-continue", StringComparison.OrdinalIgnoreCase);
        _body = new BodyStream(reader, chunked, length, expects ? ContinueAsync : null);
    }

    public string Method { get; }

    public string Path { get; }

    public Dictionary<string, string> Query { get; }

    public Dictionary<string, string> Headers { get; }

    public IPAddress RemoteAddress { get; }

    /// <summary>TLS로 증명된 상대 인증서의 지문. HTTP이거나 인증서를 내지 않았으면 null.</summary>
    public string? ClientFingerprint { get; }

    /// <summary>본문 길이. chunked면 null (미리 알 수 없음).</summary>
    public long? ContentLength { get; }

    public Stream Body => _body;

    public bool HasResponded { get; private set; }

    public bool KeepAlive { get; set; } = true;

    /// <summary>다음 요청 머리를 읽는다. 상대가 정상적으로 닫았거나 놀고 있으면 null.</summary>
    public static async Task<HttpExchange?> ReadAsync(HttpReader reader, Stream stream, IPAddress remote, string? fingerprint, TimeSpan idle, TimeSpan header, CancellationToken token)
    {
        string? first;
        try
        {
            first = await reader.ReadLineAsync(MiniHttpServer.MaxHeaderBytes, idle, token);
        }
        catch (TimeoutException)
        {
            return null;
        }

        if (string.IsNullOrEmpty(first)) return null;
        var parts = first.Split(' ');
        if (parts.Length != 3 || !parts[1].StartsWith('/') || parts[2] is not ("HTTP/1.1" or "HTTP/1.0")) throw new HttpFormatException(400);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(header);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var left = MiniHttpServer.MaxHeaderBytes - first.Length;
        while (true)
        {
            var line = await reader.ReadLineAsync(Math.Max(0, left), header, deadline.Token) ?? throw new HttpFormatException(400);
            if (line.Length == 0) break;
            left -= line.Length + 2;
            var colon = line.IndexOf(':');
            if (colon <= 0 || char.IsWhiteSpace(line[0]) || char.IsWhiteSpace(line[colon - 1])) throw new HttpFormatException(400);
            var name = line[..colon];
            var value = line[(colon + 1)..].Trim();
            if (!headers.TryAdd(name, value))
            {
                // 길이를 정하는 헤더가 겹치면 요청 경계가 모호하다
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) throw new HttpFormatException(400);
                headers[name] += ", " + value;
            }
        }

        var exchange = new HttpExchange(reader, stream, parts[0], parts[1], headers, remote, fingerprint);
        if (parts[2] == "HTTP/1.0" || (headers.TryGetValue("Connection", out var connection) && connection.Contains("close", StringComparison.OrdinalIgnoreCase))) exchange.KeepAlive = false;
        return exchange;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=');
            var key = equals < 0 ? pair : pair[..equals];
            var value = equals < 0 ? string.Empty : pair[(equals + 1)..];
            result[Uri.UnescapeDataString(key.Replace('+', ' '))] = Uri.UnescapeDataString(value.Replace('+', ' '));
        }

        return result;
    }

    /// <summary>작은 본문을 통째로 읽는다. 한도를 넘으면 413.</summary>
    public async Task<byte[]> ReadBodyAsync(int limit, CancellationToken token)
    {
        if (ContentLength > limit) throw new HttpFormatException(413);
        using var memory = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await Body.ReadSomeAsync(buffer, IncomingFile.StallTimeout, token)) > 0)
        {
            if (memory.Length + read > limit) throw new HttpFormatException(413);
            memory.Write(buffer, 0, read);
        }

        return memory.ToArray();
    }

    /// <summary>본문을 다 읽은 뒤, 응답을 만드는 동안 상대가 기다리다 끊는지 본다.</summary>
    public Task WaitForDisconnectAsync(CancellationToken token) => _reader.WaitForDisconnectAsync(token);

    public Task RespondAsync(int status, string? contentType, byte[] body, CancellationToken token, params (string Name, string Value)[] headers)
        => RespondAsync(status, contentType, new MemoryStream(body, writable: false), body.Length, token, headers);

    /// <summary>길이를 아는 스트림으로 응답한다.</summary>
    public async Task RespondAsync(int status, string? contentType, Stream content, long length, CancellationToken token, params (string Name, string Value)[] headers)
    {
        await WriteHeadAsync(status, contentType, status == 204 ? null : $"Content-Length: {length.ToString(CultureInfo.InvariantCulture)}", headers, token);
        if (Method != "HEAD" && status != 204) await CopyExactAsync(content, length, token);
        await _stream.FlushAsync(token);
    }

    private async Task CopyExactAsync(Stream content, long length, CancellationToken token)
    {
        var buffer = new byte[(int)Math.Clamp(length, 1, 1 << 17)];
        while (length > 0)
        {
            var read = await content.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length)), token);
            if (read == 0) throw new EndOfStreamException(); // 보내는 사이 파일이 줄었다 → 연결을 끊어 받는 쪽이 실패로 알게 한다
            await _stream.WriteAsync(buffer.AsMemory(0, read), token);
            length -= read;
        }
    }

    /// <summary>길이를 미리 알 수 없는 응답 (ZIP). 끝나면 연결을 이어 쓸 수 있게 chunked로 보낸다.</summary>
    public async Task RespondChunkedAsync(int status, string contentType, Func<Stream, Task> write, CancellationToken token, params (string Name, string Value)[] headers)
    {
        await WriteHeadAsync(status, contentType, "Transfer-Encoding: chunked", headers, token);
        if (Method == "HEAD") return;
        try
        {
            await using (var buffered = new BufferedStream(new ChunkedWriteStream(_stream), 1 << 16)) await write(buffered);
            await _stream.WriteAsync("0\r\n\r\n"u8.ToArray(), token);
            await _stream.FlushAsync(token);
        }
        catch
        {
            KeepAlive = false; // 끝 표시를 보내지 않아 받는 쪽이 '완료'로 착각하지 않는다
            throw;
        }
    }

    private async Task WriteHeadAsync(int status, string? contentType, string? framing, (string Name, string Value)[] headers, CancellationToken token)
    {
        HasResponded = true;
        // 큰 본문을 읽지 않고 거절한 경우 다음 요청으로 이어 갈 수 없다
        if (!_body.Finished && ContentLength > MaxDrain) KeepAlive = false;
        var head = new StringBuilder("HTTP/1.1 ").Append(status).Append(' ').Append(Reason(status)).Append("\r\n");
        if (contentType is not null) head.Append("Content-Type: ").Append(contentType).Append("\r\n");
        if (framing is not null) head.Append(framing).Append("\r\n");
        foreach (var (name, value) in headers) head.Append(name).Append(": ").Append(value.Replace('\r', ' ').Replace('\n', ' ')).Append("\r\n");
        head.Append(KeepAlive ? "Connection: keep-alive\r\n\r\n" : "Connection: close\r\n\r\n");
        await _stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), token);
    }

    public static async Task WriteErrorAsync(Stream stream, int status, CancellationToken token)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {Reason(status)}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), token);
        await stream.FlushAsync(token);
    }

    private async Task ContinueAsync(CancellationToken token)
    {
        if (HasResponded) return;
        await _stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), token);
        await _stream.FlushAsync(token);
    }

    /// <summary>처리기가 읽지 않은 본문을 버려 다음 요청 자리로 간다. 너무 많으면 false (연결을 닫는다).</summary>
    public async Task<bool> TryDrainAsync(CancellationToken token)
    {
        var buffer = new byte[16 * 1024];
        long total = 0;
        while (!_body.Finished)
        {
            var read = await _body.ReadSomeAsync(buffer, TimeSpan.FromSeconds(5), token);
            if (read == 0) return _body.Finished;
            if ((total += read) > MaxDrain) return false;
        }

        return true;
    }

    private static string Reason(int status) => status switch
    {
        200 => "OK",
        204 => "No Content",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        409 => "Conflict",
        411 => "Length Required",
        413 => "Content Too Large",
        422 => "Unprocessable Content",
        429 => "Too Many Requests",
        431 => "Request Header Fields Too Large",
        _ => "Internal Server Error",
    };

    /// <summary>요청 본문 (길이 고정 또는 chunked). 본문 끝에서 0을 돌려주고, 중간에 끊기면 IOException.</summary>
    private sealed class BodyStream(HttpReader reader, bool chunked, long length, Func<CancellationToken, Task>? beforeFirstRead) : Stream
    {
        private long _left = chunked ? 0 : length;
        private bool _firstChunk = true;
        private Func<CancellationToken, Task>? _beforeFirstRead = beforeFirstRead;

        public bool Finished { get; private set; } = !chunked && length == 0;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Finished || buffer.Length == 0) return 0;
            if (_beforeFirstRead is { } before)
            {
                _beforeFirstRead = null;
                await before(cancellationToken);
            }

            if (chunked && _left == 0)
            {
                await NextChunkAsync(cancellationToken);
                if (Finished) return 0;
            }

            var read = await reader.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _left)], cancellationToken);
            if (read == 0) throw new EndOfStreamException();
            _left -= read;
            if (!chunked && _left == 0) Finished = true;
            return read;
        }

        private async Task NextChunkAsync(CancellationToken token)
        {
            if (!_firstChunk && await LineAsync(token) is not "") throw new HttpFormatException(400);
            _firstChunk = false;
            var size = await LineAsync(token);
            var extension = size.IndexOf(';');
            if (extension >= 0) size = size[..extension];
            if (!long.TryParse(size.Trim(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _left) || _left < 0) throw new HttpFormatException(400);
            if (_left > 0) return;
            var trailers = 0;
            while (await LineAsync(token) is not "")
            {
                if (++trailers > 32) throw new HttpFormatException(400);
            }

            Finished = true;
        }

        private async Task<string> LineAsync(CancellationToken token)
            => await reader.ReadLineAsync(1024, IncomingFile.StallTimeout, token) ?? throw new EndOfStreamException();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>쓰는 족족 chunk 하나로 내보낸다 (앞에 BufferedStream을 둔다).</summary>
    private sealed class ChunkedWriteStream(Stream inner) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        private static byte[] Head(int count) => Encoding.ASCII.GetBytes(count.ToString("x", CultureInfo.InvariantCulture) + "\r\n");

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count == 0) return;
            inner.Write(Head(count));
            inner.Write(buffer, offset, count);
            inner.Write("\r\n"u8);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0) return;
            await inner.WriteAsync(Head(buffer.Length), cancellationToken);
            await inner.WriteAsync(buffer, cancellationToken);
            await inner.WriteAsync("\r\n"u8.ToArray(), cancellationToken);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
