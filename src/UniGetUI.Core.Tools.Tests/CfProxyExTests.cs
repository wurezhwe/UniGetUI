using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;

namespace UniGetUI.Core.Tools.Tests;

public sealed class CfProxyExTests : IDisposable
{
    private readonly string _testRoot;

    public CfProxyExTests()
    {
        _testRoot = Path.Combine(
            Path.GetTempPath(),
            nameof(CfProxyExTests),
            Guid.NewGuid().ToString("N")
        );
        CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        Settings.ResetSettings();
    }

    [Theory]
    [InlineData("http://proxy.example", "http://proxy.example/")]
    [InlineData("  http://proxy.example/  ", "http://proxy.example/")]
    [InlineData("https://proxy.example/apps", "https://proxy.example/apps/")]
    [InlineData("https://proxy.example:8443/apps/", "https://proxy.example:8443/apps/")]
    public void NormalizesValidProxyBaseUrls(string input, string expected)
    {
        Assert.True(CfProxyEx.TryNormalizeBaseUri(input, out Uri? uri));
        Assert.Equal(expected, uri.AbsoluteUri);
    }

    [Theory]
    [InlineData("")]
    [InlineData("proxy.example")]
    [InlineData("ftp://proxy.example/")]
    [InlineData("file:///C:/proxy")]
    [InlineData("https://user:secret@proxy.example/")]
    [InlineData("https://proxy.example/?token=secret")]
    [InlineData("https://proxy.example/#fragment")]
    public void RejectsUnsafeOrNonHttpProxyBaseUrls(string input)
    {
        Assert.False(CfProxyEx.TryNormalizeBaseUri(input, out _));
        Assert.Throws<FormatException>(() => CfProxyEx.NormalizeBaseUri(input));
    }

    [Fact]
    public void PrefixesTheAbsoluteTargetAndPreservesItsQuery()
    {
        Uri proxy = CfProxyEx.NormalizeBaseUri("https://proxy.example/apps");
        Uri target = new(
            "https://github.com/org/app/releases/download/v1/app.exe?download=1&sig=a%2Fb#ignored"
        );

        Uri proxied = CfProxyEx.GetProxiedUri(proxy, target);

        Assert.Equal(
            "https://proxy.example/apps/https://github.com/org/app/releases/download/v1/app.exe"
                + "?download=1&sig=a%2Fb",
            proxied.AbsoluteUri
        );
        Assert.Equal("?download=1&sig=a%2Fb", proxied.Query);
        Assert.Equal("", proxied.Fragment);
    }

    [Fact]
    public void AcceptsTargetsWithoutAPathOrWithAnEmptyQuery()
    {
        Uri proxy = CfProxyEx.NormalizeBaseUri("http://proxy.example/");

        Assert.Equal(
            "http://proxy.example/https://example.test/",
            CfProxyEx.GetProxiedUri(proxy, new Uri("https://example.test")).AbsoluteUri
        );
        Assert.Equal(
            "http://proxy.example/http://example.test/file.zip?",
            CfProxyEx.GetProxiedUri(proxy, new Uri("http://example.test/file.zip?")).AbsoluteUri
        );
    }

    [Fact]
    public void DoesNotPrefixAnAlreadyProxiedUrlAgain()
    {
        Uri proxy = CfProxyEx.NormalizeBaseUri("http://proxy.example/");
        Uri alreadyProxied = new(
            "http://proxy.example/https://github.com/org/app/releases/download/v1/app.exe?sig=abc"
        );

        Assert.True(CfProxyEx.IsAlreadyProxied(proxy, alreadyProxied));
        Assert.Same(alreadyProxied, CfProxyEx.GetProxiedUri(proxy, alreadyProxied));
    }

    [Theory]
    [InlineData("http://proxy.example/", "http://proxy.example/")]
    [InlineData("http://proxy.example/apps/", "http://proxy.example/apps/file")]
    [InlineData("http://proxy.example/", "http://proxy.example/https://proxy.example/")]
    public void RefusesToRouteTheProxyThroughItself(string proxyUrl, string targetUrl)
    {
        Uri proxy = CfProxyEx.NormalizeBaseUri(proxyUrl);

        Assert.Throws<InvalidOperationException>(
            () => CfProxyEx.GetProxiedUri(proxy, new Uri(targetUrl))
        );
    }

    [Fact]
    public void RefusesNonHttpTargets()
    {
        Uri proxy = CfProxyEx.NormalizeBaseUri("http://proxy.example/");

        Assert.Throws<ArgumentException>(
            () => CfProxyEx.GetProxiedUri(proxy, new Uri("file:///C:/installer.exe"))
        );
        Assert.Throws<ArgumentException>(
            () => CfProxyEx.GetProxiedUri(proxy, new Uri("ftp://example.test/installer.exe"))
        );
    }

    [Fact]
    public async Task HandlerRequestsTheProxiedUrlAndSendsTheEncodedPasswordCookie()
    {
        byte[] payload = [0x4D, 0x5A, 0x00, 0x01, 0x02, 0xFF, 0x7F];
        using RecordingProxyServer server = new(
            _ => ProxyResponse.Bytes(200, "application/octet-stream", payload)
        );
        using CfProxyExHttpClientHandler handler = new(server.BaseUri, "p@ss 123");
        using HttpClient client = new(handler);

        byte[] received = await client.GetByteArrayAsync(
            "https://updates.example.test/releases/app.exe?channel=stable&sig=a%2Fb"
        );

        Assert.Equal(payload, received);
        RecordedRequest request = Assert.Single(server.Requests);
        Assert.Equal(
            "/https://updates.example.test/releases/app.exe?channel=stable&sig=a%2Fb",
            request.PathAndQuery
        );
        Assert.Contains("__PROXY_PWD__=p%40ss%20123", request.Cookie);
    }

    [Fact]
    public async Task HandlerKeepsTheCookieAcrossProxyPrefixedRedirects()
    {
        byte[] payload = Encoding.UTF8.GetBytes("downloaded through the redirect");
        using RecordingProxyServer server = new(
            request =>
            {
                if (request.Index == 0)
                {
                    string location =
                        "http://"
                        + request.Host
                        + "/https://updates.example.test/final.bin?ok=1";
                    return ProxyResponse.Redirect(location);
                }

                return ProxyResponse.Bytes(200, "application/octet-stream", payload);
            }
        );
        using (CfProxyExHttpClientHandler handler = new(server.BaseUri, "redirect-secret"))
        using (HttpClient client = new(handler))
        {
            byte[] received = await client.GetByteArrayAsync(
                "https://updates.example.test/start"
            );

            Assert.Equal(payload, received);
            RecordedRequest[] requests = server.Requests.ToArray();
            Assert.Equal(2, requests.Length);
            Assert.Equal("/https://updates.example.test/start", requests[0].PathAndQuery);
            Assert.Equal(
                "/https://updates.example.test/final.bin?ok=1",
                requests[1].PathAndQuery
            );
            Assert.All(
                requests,
                request => Assert.Contains("__PROXY_PWD__=redirect-secret", request.Cookie)
            );
        }
    }

    [Fact]
    public async Task HandlerAcceptsAnAlreadyRewrittenUrlFromTheProxy()
    {
        byte[] payload = [1, 2, 3, 4];
        using RecordingProxyServer server = new(
            _ => ProxyResponse.Bytes(200, "application/octet-stream", payload)
        );
        using CfProxyExHttpClientHandler handler = new(server.BaseUri, "rewrite-secret");
        using HttpClient client = new(handler);
        Uri rewritten = new(
            server.BaseUri.AbsoluteUri + "https://updates.example.test/already-rewritten.bin"
        );

        byte[] received = await client.GetByteArrayAsync(rewritten);

        Assert.Equal(payload, received);
        RecordedRequest request = Assert.Single(server.Requests);
        Assert.Equal(
            "/https://updates.example.test/already-rewritten.bin",
            request.PathAndQuery
        );
        Assert.Contains("__PROXY_PWD__=rewrite-secret", request.Cookie);
    }

    [Fact]
    public async Task HandlerReportsThePasswordPageInsteadOfReturningItAsAnInstaller()
    {
        string loginPage =
            "<!DOCTYPE html><html><head><script>function setPassword() { "
            + "document.cookie = '__PROXY_PWD__=' + document.getElementById('password').value; "
            + "}</script></head><body><input id=\"password\" type=\"password\"></body></html>";
        using RecordingProxyServer server = new(
            _ =>
                ProxyResponse.Bytes(
                    200,
                    "text/html; charset=utf-8",
                    Encoding.UTF8.GetBytes(loginPage)
                )
        );
        using CfProxyExHttpClientHandler handler = new(server.BaseUri, "wrong");
        using HttpClient client = new(handler);

        CfProxyExAuthenticationException exception = await Assert.ThrowsAsync<CfProxyExAuthenticationException>(
            () => client.GetAsync("https://updates.example.test/app.exe")
        );

        Assert.Contains("URL and password", exception.Message);
        Assert.DoesNotContain("wrong", exception.Message);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task HandlerReportsTheForbiddenVariantOfThePasswordPage()
    {
        string forbiddenPage =
            "<h1>403 Forbidden</h1><br>You do not have access to view this webpage.";
        using RecordingProxyServer server = new(
            _ =>
                ProxyResponse.Bytes(
                    403,
                    "text/html; charset=utf-8",
                    Encoding.UTF8.GetBytes(forbiddenPage)
                )
        );
        using CfProxyExHttpClientHandler handler = new(server.BaseUri, null);
        using HttpClient client = new(handler);

        await Assert.ThrowsAsync<CfProxyExAuthenticationException>(
            () => client.GetAsync("https://updates.example.test/app.exe")
        );
    }

    [Fact]
    public async Task HandlerLeavesNormalHtmlIntactAndPreservesItsContentType()
    {
        string html = "<!DOCTYPE html><html><body><h1>Release notes</h1></body></html>";
        using RecordingProxyServer server = new(
            _ =>
                ProxyResponse.Bytes(
                    200,
                    "text/html; charset=utf-8",
                    Encoding.UTF8.GetBytes(html)
                )
        );
        using CfProxyExHttpClientHandler handler = new(server.BaseUri, "");
        using HttpClient client = new(handler);

        using HttpResponseMessage response = await client.GetAsync(
            "https://updates.example.test/releases"
        );
        string received = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(html, received);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("utf-8", response.Content.Headers.ContentType?.CharSet);
        Assert.DoesNotContain("__PROXY_PWD__", Assert.Single(server.Requests).Cookie);
    }

    [Fact]
    public void DisabledFactoryReturnsTheOrdinaryHttpHandler()
    {
        Settings.Set(Settings.K.EnableCfProxyEx, false);

        using HttpClientHandler handler = CoreTools.CreateInstallerDownloadHttpClientHandler();

        Assert.IsNotType<CfProxyExHttpClientHandler>(handler);
    }

    [Fact]
    public void FactoryMethodCreatesAConfiguredCfProxyExHandler()
    {
        using HttpClientHandler handler = CfProxyEx.CreateHttpClientHandler(
            "http://proxy.example/apps",
            "test-secret"
        );

        CfProxyExHttpClientHandler typed = Assert.IsType<CfProxyExHttpClientHandler>(handler);
        Assert.Equal("http://proxy.example/apps/", typed.ProxyBaseUri.AbsoluteUri);
        Assert.False(typed.UseProxy);
    }

    [Fact]
    public void EnabledFactoryFailsClearlyInsteadOfBypassingAnInvalidProxyUrl()
    {
        Settings.Set(Settings.K.EnableCfProxyEx, true);
        Settings.Set(Settings.K.DisableCfProxyExAutoRegion, true);
        InvalidOperationException missingUrl = Assert.Throws<InvalidOperationException>(
            CoreTools.CreateInstallerDownloadHttpClientHandler
        );
        Assert.Contains("not a valid", missingUrl.Message);

        Settings.SetValue(Settings.K.CfProxyExURL, "not-a-url");
        InvalidOperationException invalidUrl = Assert.Throws<InvalidOperationException>(
            CoreTools.CreateInstallerDownloadHttpClientHandler
        );
        Assert.Contains("not a valid", invalidUrl.Message);
    }

    public void Dispose()
    {
        Settings.ResetSettings();
        CoreData.TEST_DataDirectoryOverride = null;
        if (Directory.Exists(_testRoot))
            Directory.Delete(_testRoot, recursive: true);
    }

    private sealed record RecordedRequest(
        string Method,
        string PathAndQuery,
        string Cookie,
        string UserAgent,
        string Host,
        int Index
    );

    private sealed record ProxyResponse(
        int StatusCode,
        string ContentType,
        byte[] Body,
        string? Location = null
    )
    {
        public static ProxyResponse Bytes(int statusCode, string contentType, byte[] body) =>
            new(statusCode, contentType, body);

        public static ProxyResponse Redirect(string location) =>
            new(302, "text/html; charset=utf-8", [], location);
    }

    /// <summary>
    /// A minimal cf-proxy-ex stand-in: records the URL-prefix request it received and
    /// serves scripted responses over a raw loopback socket. TcpListener is used instead
    /// of HttpListener so the test also runs where HTTP.sys URL reservations are unavailable.
    /// </summary>
    private sealed class RecordingProxyServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Func<RecordedRequest, ProxyResponse> _handler;
        private readonly Task _acceptLoop;
        private int _requestCount;

        public RecordingProxyServer(Func<RecordedRequest, ProxyResponse> handler)
        {
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            BaseUri = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public Uri BaseUri { get; }
        public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

        private async Task AcceptLoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    break;
                }

                _ = Task.Run(() => ServeClientAsync(client));
            }
        }

        private async Task ServeClientAsync(TcpClient client)
        {
            using (client)
            await using (NetworkStream stream = client.GetStream())
            using (StreamReader reader = new(stream, Encoding.ASCII, false, 4096, leaveOpen: true))
            {
                while (!_stop.IsCancellationRequested)
                {
                    string? requestLine;
                    try
                    {
                        requestLine = await reader.ReadLineAsync(_stop.Token);
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
                    {
                        return;
                    }

                    if (string.IsNullOrEmpty(requestLine))
                        return;

                    string[] requestParts = requestLine.Split(' ', 3);
                    if (requestParts.Length < 3)
                        return;

                    Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
                    while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 } header)
                    {
                        int colon = header.IndexOf(':');
                        if (colon > 0)
                            headers[header[..colon].Trim()] = header[(colon + 1)..].Trim();
                    }

                    int requestIndex = Interlocked.Increment(ref _requestCount) - 1;
                    RecordedRequest request = new(
                        requestParts[0],
                        requestParts[1],
                        headers.GetValueOrDefault("Cookie", ""),
                        headers.GetValueOrDefault("User-Agent", ""),
                        headers.GetValueOrDefault("Host", ""),
                        requestIndex
                    );
                    Requests.Enqueue(request);

                    ProxyResponse response;
                    try
                    {
                        response = _handler(request);
                    }
                    catch (Exception)
                    {
                        response = ProxyResponse.Bytes(500, "text/plain", []);
                    }

                    StringBuilder head = new();
                    head.Append($"HTTP/1.1 {response.StatusCode} {ReasonPhrase(response.StatusCode)}\r\n");
                    head.Append($"Content-Type: {response.ContentType}\r\n");
                    head.Append($"Content-Length: {response.Body.Length}\r\n");
                    if (response.Location is not null)
                        head.Append($"Location: {response.Location}\r\n");
                    head.Append("Connection: close\r\n\r\n");
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), _stop.Token);
                    if (
                        !request.Method.Equals("HEAD", StringComparison.OrdinalIgnoreCase)
                        && response.Body.Length > 0
                    )
                        await stream.WriteAsync(response.Body, _stop.Token);
                    await stream.FlushAsync(_stop.Token);
                    return;
                }
            }
        }

        private static string ReasonPhrase(int statusCode) =>
            statusCode switch
            {
                200 => "OK",
                302 => "Found",
                403 => "Forbidden",
                _ => "Response",
            };

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            try
            {
                _acceptLoop.Wait(TimeSpan.FromSeconds(5));
            }
            catch (AggregateException)
            {
            }
            _stop.Dispose();
        }
    }
}
