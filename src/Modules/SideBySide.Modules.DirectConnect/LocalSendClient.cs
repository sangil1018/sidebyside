using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using SideBySide.Core.Localization;

namespace SideBySide.Modules.DirectConnect;

/// <summary>
/// 휴대폰(LocalSend) 하나에 보내는 요청. 지문을 알고 있으면 TLS 연결 단계에서 확인해, 다른 기기에는 파일 이름조차 보내지 않는다.
/// </summary>
internal sealed class LocalSendClient : IDisposable
{
    private readonly HttpClient _http;

    /// <param name="expectedFingerprint">null이면 어떤 인증서든 받아들이고 <see cref="ServerFingerprint"/>에 남긴다 (탐색 전용).</param>
    public LocalSendClient(X509Certificate2 identity, IPAddress address, int port, bool secure, string? expectedFingerprint, TimeSpan connectTimeout)
    {
        var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = connectTimeout };
        handler.SslOptions = new SslClientAuthenticationOptions
        {
            // 최신 앱은 서로 인증서를 확인하므로(상호 TLS) 이 PC의 인증서를 내밀지 않으면 연결을 거절한다
            ClientCertificateContext = SslStreamCertificateContext.Create(identity, null, offline: true),
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            AllowTlsResume = false,
            RemoteCertificateValidationCallback = (_, certificate, _, _) =>
            {
                if (certificate is null) return false;
                var fingerprint = LocalSendIdentity.Fingerprint(certificate);
                ServerFingerprint = fingerprint;
                return expectedFingerprint is null || fingerprint.Equals(expectedFingerprint, StringComparison.OrdinalIgnoreCase);
            },
        };
        _http = new HttpClient(handler)
        {
            BaseAddress = new UriBuilder(secure ? "https" : "http", address.ToString(), port, LocalSendMessages.BasePath).Uri,
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public string? ServerFingerprint { get; private set; }

    /// <summary>상대 정보. <paramref name="self"/>를 주면 이 PC도 상대 목록에 올라간다(register), 없으면 조회만(info).</summary>
    public async Task<LocalSendMessages.Device?> IdentifyAsync(LocalSendMessages.Device? self, CancellationToken token)
    {
        using var response = self is null
            ? await _http.GetAsync("info", HttpCompletionOption.ResponseHeadersRead, token)
            : await _http.PostAsync("register", JsonContent(self), token);
        return response.IsSuccessStatusCode ? await ReadAsync<LocalSendMessages.Device>(response, token) : null;
    }

    public async Task<(HttpStatusCode Status, LocalSendMessages.PrepareUploadResult? Result)> PrepareUploadAsync(LocalSendMessages.PrepareUpload request, string? pin, CancellationToken token)
    {
        var path = pin is null ? "prepare-upload" : "prepare-upload?pin=" + Uri.EscapeDataString(pin);
        using var response = await _http.PostAsync(path, JsonContent(request), token);
        return (response.StatusCode, response.StatusCode == HttpStatusCode.OK ? await ReadAsync<LocalSendMessages.PrepareUploadResult>(response, token) : null);
    }

    public async Task<HttpStatusCode> UploadAsync(string sessionId, string fileId, string fileToken, Stream content, long length, Action<long> progress, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"upload?sessionId={Uri.EscapeDataString(sessionId)}&fileId={Uri.EscapeDataString(fileId)}&token={Uri.EscapeDataString(fileToken)}")
        {
            Content = new ProgressContent(content, length, progress),
        };
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        return response.StatusCode;
    }

    public async Task CancelAsync(string sessionId, CancellationToken token)
    {
        using var response = await _http.PostAsync("cancel?sessionId=" + Uri.EscapeDataString(sessionId), null, token);
    }

    private static ByteArrayContent JsonContent<T>(T value)
    {
        var content = new ByteArrayContent(LocalSendMessages.Encode(value));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    private static async Task<T?> ReadAsync<T>(HttpResponseMessage response, CancellationToken token) where T : class
    {
        const int limit = 4 << 20;
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var memory = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, token)) > 0)
        {
            if (memory.Length + read > limit) return null;
            memory.Write(buffer, 0, read);
        }

        return LocalSendMessages.Decode<T>(memory.GetBuffer().AsSpan(0, (int)memory.Length));
    }

    public void Dispose() => _http.Dispose();

    private sealed class ProgressContent : HttpContent
    {
        private readonly Stream _source;
        private readonly long _length;
        private readonly Action<long> _progress;

        public ProgressContent(Stream source, long length, Action<long> progress)
        {
            _source = source;
            _length = length;
            _progress = progress;
            Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var buffer = new byte[(int)Math.Clamp(_length, 1, 1 << 19)];
            long sent = 0;
            while (sent < _length)
            {
                var read = await _source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, _length - sent)), cancellationToken);
                if (read == 0) throw new IOException(L.T("보내는 동안 파일이 바뀌었습니다."));
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                stall.CancelAfter(IncomingFile.StallTimeout);
                try
                {
                    await stream.WriteAsync(buffer.AsMemory(0, read), stall.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException(L.T("응답이 없어 연결을 끊었습니다."));
                }

                sent += read;
                _progress(sent);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _length;
            return true;
        }
    }
}
