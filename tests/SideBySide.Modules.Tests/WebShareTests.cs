using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SideBySide.Modules.DirectConnect;

namespace SideBySide.Modules.Tests;

/// <summary>앱을 깔지 않은 휴대폰이 브라우저로 주고받는 페이지 (PairDrop 방식).</summary>
public sealed class WebShareTests
{
    private static WebShareServer Server(string folder)
    {
        var server = new WebShareServer(preferredPort: 0, allowLoopback: true) { SaveFolder = folder, SelfName = "My PC" };
        server.Start();
        return server;
    }

    private static HttpClient Browser(WebShareServer server, string? path = null)
        => new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { BaseAddress = new Uri(server.UrlFor(IPAddress.Loopback) + path), Timeout = TimeSpan.FromSeconds(20) };

    private static async Task<JsonElement> StateAsync(HttpClient browser) => JsonDocument.Parse(await browser.GetStringAsync("state")).RootElement;

    [Fact]
    public async Task Page_opens_only_with_the_secret_link()
    {
        using var d = new TempDir();
        using var server = Server(d.Path);
        using var browser = Browser(server);

        var page = await browser.GetAsync("");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.StartsWith("text/html", page.Content.Headers.ContentType!.ToString());
        var html = await page.Content.ReadAsStringAsync();
        Assert.DoesNotContain("{{", html);
        Assert.Contains("default-src 'none'", page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("no-referrer", page.Headers.GetValues("Referrer-Policy").Single());

        // 끝의 /를 빼고 입력해도 열린다
        using var plain = new HttpClient();
        Assert.Equal(HttpStatusCode.OK, (await plain.GetAsync(server.UrlFor(IPAddress.Loopback).ToString().TrimEnd('/'))).StatusCode);

        foreach (var path in new[] { "/", "/state", "/wrongtoken/", "/wrongtoken/state", "/favicon.ico" })
            Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task Guessing_links_gets_locked_out()
    {
        using var d = new TempDir();
        using var server = Server(d.Path);
        using var browser = Browser(server);

        for (var i = 0; i < WebShareServer.MaxWrongLinks; i++) await browser.GetAsync($"/guess{i}/state");

        Assert.Equal((HttpStatusCode)429, (await browser.GetAsync("/again/state")).StatusCode);
        Assert.Equal((HttpStatusCode)429, (await browser.GetAsync("state")).StatusCode); // 맞혀도 잠긴 동안은 알 수 없다
    }

    [Fact]
    public void Every_session_gets_a_new_typable_link()
    {
        using var d = new TempDir();
        using var a = Server(d.Path);
        using var b = Server(d.Path);
        Assert.NotEqual(a.UrlFor(IPAddress.Loopback).AbsolutePath, b.UrlFor(IPAddress.Loopback).AbsolutePath);
        Assert.Matches("^/[a-z2-9]{10}/$", a.UrlFor(IPAddress.Loopback).AbsolutePath);
    }

    [Fact]
    public async Task Phone_uploads_a_file()
    {
        using var d = new TempDir();
        using var server = Server(d.Path);
        TransferItem? item = null;
        server.TransferStarted += (_, i) => item = i;
        using var browser = Browser(server);

        var modified = new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.Zero);
        var response = await browser.PostAsync($"upload?name={Uri.EscapeDataString("../사진 #1&2.jpg")}&modified={modified.ToUnixTimeMilliseconds()}", new ByteArrayContent([1, 2, 3]));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var saved = Path.Combine(d.Path, "사진 #1&2.jpg");
        Assert.Equal([1, 2, 3], File.ReadAllBytes(saved));
        Assert.Equal(modified.UtcDateTime, File.GetLastWriteTimeUtc(saved));
        Assert.Equal(TransferState.Completed, item!.State);
        Assert.Equal(saved, item.SavedPath);
        Assert.False(File.Exists(Path.Combine(d.Path, "..", "사진 #1&2.jpg")));
    }

    [Fact]
    public async Task Upload_without_length_or_name_is_refused()
    {
        using var d = new TempDir();
        using var server = Server(d.Path);
        using var browser = Browser(server);
        var chunked = new HttpRequestMessage(HttpMethod.Post, "upload?name=a.txt") { Content = new ByteArrayContent([1]) };
        chunked.Headers.TransferEncodingChunked = true;

        Assert.Equal(HttpStatusCode.LengthRequired, (await browser.SendAsync(chunked)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsync("upload", new ByteArrayContent([1]))).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await browser.GetAsync("upload?name=a.txt")).StatusCode);
        Assert.Empty(Directory.GetFiles(d.Path));
    }

    [Fact]
    public async Task Phone_sees_and_downloads_only_the_offered_files()
    {
        using var d = new TempDir();
        var a = d.File("out/보고서 \"최종\".txt".Replace("\"", "'"), "alpha");
        var hidden = d.File("out/hidden.txt", "secret");
        using var server = Server(d.Dir("inbox"));
        server.SetFiles([a]);
        using var browser = Browser(server);

        var state = await StateAsync(browser);
        Assert.Equal("My PC", state.GetProperty("device").GetString());
        var file = Assert.Single(state.GetProperty("files").EnumerateArray());
        Assert.Equal("보고서 '최종'.txt", file.GetProperty("name").GetString());
        Assert.Equal(5, file.GetProperty("size").GetInt64());
        Assert.DoesNotContain(d.Path, state.GetRawText()); // PC의 폴더 구조는 알려 주지 않는다

        var id = file.GetProperty("id").GetString()!;
        var download = await browser.GetAsync("file/" + id);
        Assert.Equal("alpha", await download.Content.ReadAsStringAsync());
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("보고서 '최종'.txt", download.Content.Headers.ContentDisposition.FileNameStar);
        Assert.Equal("nosniff", download.Headers.GetValues("X-Content-Type-Options").Single());

        foreach (var bad in new[] { "file/nope", "file/", "file/" + Uri.EscapeDataString(hidden), "file/..%2Fhidden.txt" })
            Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync(bad)).StatusCode);

        // 목록에서 빼면 받던 링크도 막힌다. 다시 넣은 파일은 링크가 유지된다.
        server.SetFiles([a, hidden]);
        Assert.Equal(id, (await StateAsync(browser)).GetProperty("files")[0].GetProperty("id").GetString());
        server.SetFiles([]);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("file/" + id)).StatusCode);
    }

    [Fact]
    public async Task Downloads_everything_as_one_zip()
    {
        using var d = new TempDir();
        using var server = Server(d.Dir("inbox"));
        server.SetFiles([d.File("a/same.txt", "one"), d.File("b/same.txt", "two"), Path.Combine(d.Path, "gone.txt")]);
        using var browser = Browser(server);

        var response = await browser.GetAsync("all.zip");

        Assert.Equal("application/zip", response.Content.Headers.ContentType!.MediaType);
        using var zip = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync()));
        Assert.Equal(["same.txt", "same (1).txt"], zip.Entries.Select(e => e.FullName));
        using var reader = new StreamReader(zip.Entries[1].Open());
        Assert.Equal("two", reader.ReadToEnd());
    }

    [Fact]
    public async Task Text_goes_both_ways()
    {
        using var d = new TempDir();
        using var server = Server(d.Path);
        IncomingText? got = null;
        server.TextReceived += (_, t) => got = t;
        server.SetText("<b>링크</b> https://example.com");
        using var browser = Browser(server);

        Assert.Equal("<b>링크</b> https://example.com", (await StateAsync(browser)).GetProperty("text").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await browser.PostAsync("text", new StringContent("안녕\n하세요"))).StatusCode);
        Assert.Equal("안녕\n하세요", got?.Text);

        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsync("text", new StringContent("  "))).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await browser.PostAsync("text", new StringContent(new string('a', 100_000)))).StatusCode);
    }

    [Fact]
    public async Task Stopping_closes_the_link()
    {
        using var d = new TempDir();
        var server = Server(d.Path);
        using var browser = Browser(server);
        await StateAsync(browser);
        server.Dispose();
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => browser.GetAsync("state"));
    }

    [Theory]
    [InlineData("http://192.168.0.5:53318/abcdefghjk/")]
    [InlineData("http://192.168.137.1:65535/abcdefghjk/")]
    public void Qr_code_is_square_with_a_quiet_zone(string url)
    {
        var modules = QrImage.Encode(url);
        var size = modules.GetLength(0);
        Assert.Equal(size, modules.GetLength(1));
        Assert.True(size >= 21 + 8);
        for (var i = 0; i < size; i++)
        {
            Assert.False(modules[0, i] || modules[3, i] || modules[size - 1, i] || modules[i, 0] || modules[i, 3]);
        }

        Assert.True(modules[4, 4] && modules[4, 10] && modules[10, 4]); // 왼쪽 위 위치 표시
    }

    [Fact]
    public void Addresses_prefer_the_real_network()
    {
        var list = new List<LanAddress>
        {
            new(IPAddress.Parse("172.28.0.1"), "vEthernet (WSL)", HasGateway: false),
            new(IPAddress.Parse("192.168.137.1"), "로컬 영역 연결* 2", HasGateway: false),
            new(IPAddress.Parse("192.168.0.5"), "Wi-Fi", HasGateway: true),
            new(IPAddress.Parse("169.254.3.4"), "Ethernet 2", HasGateway: false),
        };
        Assert.Equal(["192.168.0.5", "192.168.137.1", "172.28.0.1"], LanAddress.Rank(list).Select(a => a.Address.ToString()));
    }
}
