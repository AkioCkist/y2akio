using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using y2akio.Services;
using y2akio.Services.Net;

namespace y2akio.Tests;

/// <summary>DNS, connection and retry behaviour with and without a DPI bypass tool, simulated with fake resolvers and servers.</summary>
public class NetworkTests
{
    private static readonly IPAddress Site = IPAddress.Parse("203.0.113.7");
    private static readonly IPAddress[] SiteOnly = { Site };
    private static ResilientDns.Lookup Answers(params IPAddress[] a) => (_, _) => Task.FromResult(a);
    private static ResilientDns.Lookup Fails => (_, _) => throw new SocketException((int)SocketError.HostNotFound);
    private static ResilientDns.Lookup Hangs => async (_, _) => { await Task.Delay(TimeSpan.FromSeconds(30)); return Array.Empty<IPAddress>(); };
    private static ResilientDns.Lookup NotExpected => (host, _) => throw new InvalidOperationException("must not be asked for " + host);

    // ─── DNS ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Working_system_dns_is_used_alone()
    {
        var asked = 0;
        var dns = new ResilientDns(Answers(Site), (_, _) => { asked++; return Task.FromResult(SiteOnly); });
        Assert.Equal(SiteOnly, await dns.ResolveAsync("x.com"));
        Assert.True(dns.SystemHealthy);
        Assert.Equal(0, asked);
    }

    [Fact]
    public async Task Failing_system_dns_falls_back_to_https_dns()
    {
        var dns = new ResilientDns(Fails, Answers(Site)); // "No such host is known. (x.com:443)"
        Assert.Equal(SiteOnly, await dns.ResolveAsync("x.com"));
        Assert.False(dns.SystemHealthy);
    }

    [Fact]
    public async Task Hanging_system_dns_does_not_hold_up_the_lookup()
    {
        var dns = new ResilientDns(Hangs, Answers(Site)) { HedgeDelay = TimeSpan.FromMilliseconds(100) };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(SiteOnly, await dns.ResolveAsync("x.com"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), watch.Elapsed.ToString());
        Assert.False(dns.SystemHealthy);
    }

    [Fact]
    public async Task Filtered_loopback_answer_is_not_believed()
    {
        var dns = new ResilientDns(Answers(IPAddress.Loopback, IPAddress.Any), Answers(Site));
        Assert.Equal(SiteOnly, await dns.ResolveAsync("x.com"));
    }

    [Fact]
    public async Task Both_failing_reports_an_unknown_host()
    {
        var dns = new ResilientDns(Fails, Answers());
        var ex = await Assert.ThrowsAsync<SocketException>(() => dns.ResolveAsync("nope.example.com"));
        Assert.Equal(FailureKind.Dns, NetworkErrors.Classify(ex));
    }

    [Theory]
    [InlineData("nas")]
    [InlineData("printer.local")]
    [InlineData("server.lan")]
    public async Task Local_names_never_leave_the_network(string host)
    {
        var dns = new ResilientDns(Fails, NotExpected);
        await Assert.ThrowsAsync<SocketException>(() => dns.ResolveAsync(host));
        Assert.Empty(await dns.ResolveWithFallbackOnlyAsync(host));
        Assert.True(dns.SystemHealthy);
    }

    [Fact]
    public async Task Parallel_lookups_share_one_question_and_the_answer_is_cached()
    {
        var asked = 0;
        var dns = new ResilientDns(async (_, _) => { Interlocked.Increment(ref asked); await Task.Delay(50); return SiteOnly; }, NotExpected);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => dns.ResolveAsync("x.com")));
        await dns.ResolveAsync("x.com");
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task One_caller_giving_up_does_not_fail_the_others()
    {
        var dns = new ResilientDns(async (_, _) => { await Task.Delay(300); return SiteOnly; }, Answers(Site));
        using var cts = new CancellationTokenSource(50);
        var quitter = dns.ResolveAsync("x.com", cts.Token);
        var other = dns.ResolveAsync("x.com");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => quitter);
        Assert.Equal(SiteOnly, await other);
    }

    [Fact]
    public void Https_dns_answers_are_parsed()
    {
        var found = DnsOverHttps.Parse("""{"Status":0,"Answer":[{"name":"x.com","type":5,"data":"y."},{"name":"y","type":1,"data":"203.0.113.7"}]}""");
        Assert.Equal(SiteOnly, found!);
        Assert.Empty(DnsOverHttps.Parse("""{"Status":3}""")!); // the name does not exist
        Assert.Null(DnsOverHttps.Parse("""{"Status":2}"""));   // server failure: ask another one
    }

    // ─── Connections ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Unreachable_address_from_system_dns_is_replaced_by_the_real_one()
    {
        using var server = new RawServer((_, _) => RawServer.Ok("{}"));
        // 127.0.0.2 with nothing listening = the refused address of a filtered answer.
        var dns = new ResilientDns((_, _) => Task.FromResult(new[] { IPAddress.Parse("::ffff:127.0.0.9").MapToIPv6() }), Answers(IPAddress.Loopback));
        using var socket = await ResilientHttp.ConnectAsync("site.example.com", server.Port, dns, CancellationToken.None);
        Assert.True(socket.Connected);
    }

    private static readonly HttpRetryPolicy Fast = new()
    {
        InitialDelay = TimeSpan.FromMilliseconds(10), HeaderTimeout = TimeSpan.FromMilliseconds(400), StallTimeout = TimeSpan.FromMilliseconds(400),
    };

    private static async Task<HttpResult> GetAsync(RawServer server, HttpRetryPolicy? policy = null)
    {
        using var http = new HttpClient(ResilientHttp.CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        return await ResilientHttp.SendAsync(http, () => new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{server.Port}/"), default, policy ?? Fast);
    }

    [Fact]
    public async Task Connection_resets_are_retried()
    {
        using var server = new RawServer((n, _) => n <= 2 ? null : RawServer.Ok("done"));
        Assert.Equal("done", (await GetAsync(server)).Text);
        Assert.Equal(3, server.Connections);
    }

    [Fact]
    public async Task Silent_server_is_given_up_and_asked_again()
    {
        using var server = new RawServer((n, _) => n == 1 ? RawServer.Silent : RawServer.Ok("done"));
        Assert.Equal("done", (await GetAsync(server)).Text);
    }

    [Fact]
    public async Task Body_that_stops_midway_is_requested_again()
    {
        using var server = new RawServer((n, _) => n == 1 ? "HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\nhalf" : RawServer.Ok("whole"));
        Assert.Equal("whole", (await GetAsync(server)).Text);
    }

    [Fact]
    public async Task Overloaded_server_is_retried_but_a_real_answer_is_not()
    {
        using var busy = new RawServer((n, _) => n == 1 ? "HTTP/1.1 503 Busy\r\nContent-Length: 0\r\nConnection: close\r\n\r\n" : RawServer.Ok("done"));
        Assert.Equal("done", (await GetAsync(busy)).Text);

        using var gone = new RawServer((_, _) => "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        Assert.Equal(404, (await GetAsync(gone)).Status);
        Assert.Equal(1, gone.Connections);
    }

    [Fact]
    public async Task Permanently_blocked_site_ends_in_an_explainable_error()
    {
        using var server = new RawServer((_, _) => null);
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => GetAsync(server));
        Assert.Equal(FailureKind.ConnectionBlocked, NetworkErrors.Classify(ex));
        Assert.True(ErrorMessages.IsRetryable(ex));
        Assert.Contains("DPI", ErrorMessages.Describe(ex));
    }

    // ─── Local proxy for yt-dlp ──────────────────────────────────────────────

    private static (LocalTunnelProxy Proxy, HttpClient Client) ProxyClient(bool withPassword = true)
    {
        var proxy = new LocalTunnelProxy(new ResilientDns(Fails, Answers(IPAddress.Loopback)));
        var url = new Uri(proxy.Url);
        var handler = new SocketsHttpHandler { Proxy = new WebProxy($"http://127.0.0.1:{url.Port}") };
        if (withPassword)
        {
            var user = url.UserInfo.Split(':');
            handler.Proxy.Credentials = new NetworkCredential(user[0], user[1]);
        }
        return (proxy, new HttpClient(handler));
    }

    [Fact]
    public async Task Proxy_resolves_names_windows_cannot()
    {
        using var server = new RawServer((_, head) => RawServer.Ok(head.Split("\r\n")[0]));
        var (proxy, client) = ProxyClient();
        using (proxy) using (client)
            Assert.Equal("GET /a?b=1 HTTP/1.1", await client.GetStringAsync($"http://blocked.example.com:{server.Port}/a?b=1"));
    }

    [Fact]
    public async Task Proxy_tunnels_connect_requests()
    {
        using var server = new RawServer((_, _) => "pong");
        using var proxy = new LocalTunnelProxy(new ResilientDns(Fails, Answers(IPAddress.Loopback)));
        var url = new Uri(proxy.Url);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, url.Port);
        var stream = tcp.GetStream();
        var auth = Convert.ToBase64String(Encoding.ASCII.GetBytes(url.UserInfo));
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT blocked.example.com:{server.Port} HTTP/1.1\r\nProxy-Authorization: Basic {auth}\r\n\r\nping"));
        var all = await new StreamReader(stream).ReadToEndAsync();
        Assert.StartsWith("HTTP/1.1 200", all);
        Assert.EndsWith("pong", all);
    }

    [Fact]
    public async Task Proxy_refuses_other_programs()
    {
        var (proxy, client) = ProxyClient(withPassword: false);
        using (proxy) using (client)
        using (var response = await client.GetAsync("http://blocked.example.com/"))
            Assert.Equal(HttpStatusCode.ProxyAuthenticationRequired, response.StatusCode);
    }

    // ─── Error classification ────────────────────────────────────────────────

    [Theory]
    [InlineData("ERROR: [twitter] 1: Unable to download JSON metadata: Failed to resolve 'x.com' ([Errno 11001] getaddrinfo failed)", FailureKind.Dns, true)]
    [InlineData("ERROR: [youtube] a: <urlopen error [WinError 10054] An existing connection was forcibly closed by the remote host>", FailureKind.ConnectionBlocked, true)]
    [InlineData("ERROR: [twitter] 1: curl: (35) Recv failure: Connection was reset", FailureKind.ConnectionBlocked, true)]
    [InlineData("ERROR: Unable to download webpage: The read operation timed out", FailureKind.Timeout, true)]
    [InlineData("ERROR: [twitter] 1: No video could be found in this tweet", FailureKind.NoMedia, false)]
    [InlineData("ERROR: [youtube] a: Private video. Sign in if you've been granted access", FailureKind.LoginRequired, false)]
    [InlineData("ERROR: [youtube] a: Video unavailable", FailureKind.NotFound, false)]
    [InlineData("ERROR: Unsupported URL: https://example.com/", FailureKind.UnsupportedUrl, false)]
    [InlineData("ERROR: unable to download video data: HTTP Error 403: Forbidden", FailureKind.Forbidden, false)]
    [InlineData("ERROR: [Errno 28] No space left on device", FailureKind.DiskFull, false)]
    [InlineData("WARNING: timed out. Retrying (1/3)...\nERROR: [a] b: This video is DRM protected", FailureKind.Drm, false)]
    public void Yt_dlp_errors_are_understood(string stderr, FailureKind kind, bool retry)
    {
        Assert.Equal(kind, NetworkErrors.Classify(stderr));
        Assert.Equal(retry, ErrorMessages.IsRetryable(new YtDlpException(stderr)));
        var shown = ErrorMessages.Describe(new YtDlpException(stderr));
        Assert.DoesNotContain("Error." + kind, shown); // = missing translation
        Assert.DoesNotContain('\n', shown);
    }

    [Fact]
    public void Page_error_wins_over_yt_dlp_finding_no_video()
    {
        var page = new HttpRequestException("x", new SocketException((int)SocketError.HostNotFound));
        var noVideo = new YtDlpException("ERROR: [twitter] 1: No video could be found in this tweet");
        Assert.Same(page, ErrorMessages.MoreUseful(page, noVideo));
    }
}
