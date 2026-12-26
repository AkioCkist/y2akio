using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace y2akio.Services.Net;

/// <summary>How hard <see cref="ResilientHttp.SendAsync"/> tries.</summary>
public sealed class HttpRetryPolicy
{
    public static HttpRetryPolicy Default { get; } = new();

    public int Attempts { get; init; } = 4;
    public TimeSpan InitialDelay { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>Longest wait for the response headers of one attempt.</summary>
    public TimeSpan HeaderTimeout { get; init; } = TimeSpan.FromSeconds(12);

    /// <summary>A body that delivers no byte for this long is dropped and requested again.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(15);
}

/// <summary>A fully received HTTP response.</summary>
public sealed record HttpResult(int Status, byte[] Body, Uri FinalUri, string ContentType)
{
    public bool IsSuccess => Status is >= 200 and < 300;
    public string Text => System.Text.Encoding.UTF8.GetString(Body);

    public HttpResult EnsureSuccess() =>
        IsSuccess ? this : throw new HttpRequestException($"HTTP {Status} {(HttpStatusCode)Status}", null, (HttpStatusCode)Status);
}

/// <summary>
/// HTTP plumbing shared by the site scrapers and the download engine: connections resolve through
/// <see cref="ResilientDns"/> and race the host's addresses, and buffered requests are retried when the
/// connection is reset, times out or breaks midway. Networks that filter by DPI reset a share of the
/// connections, with and without a bypass tool, and the next attempt usually goes through.
/// </summary>
public static class ResilientHttp
{
    /// <summary>Head start of each address over the next one (RFC 8305 "happy eyeballs").</summary>
    private static readonly TimeSpan AddressStagger = TimeSpan.FromMilliseconds(250);

    /// <summary>An address that does not even complete the TCP handshake in this time is given up.</summary>
    private static readonly TimeSpan AddressTimeout = TimeSpan.FromSeconds(7);

    /// <summary>A handler whose connections go through <see cref="ResilientDns"/>. Cookies are off: callers send their own header.</summary>
    public static SocketsHttpHandler CreateHandler(ResilientDns? dns = null) => new()
    {
        UseCookies = false,
        AllowAutoRedirect = true,
        ConnectTimeout = TimeSpan.FromSeconds(20),
        // Short enough that switching a DPI tool or VPN on / off does not leave dead connections around.
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
        ConnectCallback = async (context, ct) =>
            new NetworkStream(await ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, dns, ct), ownsSocket: true),
    };

    /// <summary>Opens a TCP connection to the host's fastest reachable address.</summary>
    public static async Task<Socket> ConnectAsync(string host, int port, ResilientDns? dns, CancellationToken ct)
    {
        dns ??= ResilientDns.Shared;
        var addresses = await dns.ResolveAsync(host, ct);
        try
        {
            return await RaceAsync(addresses, port, ct);
        }
        catch (SocketException) when (!ct.IsCancellationRequested)
        {
            // Filtered DNS may have answered with an address that leads nowhere: ask the public servers once.
            var others = (await dns.ResolveWithFallbackOnlyAsync(host, ct)).Except(addresses).ToArray();
            if (others.Length == 0) throw;
            return await RaceAsync(others, port, ct);
        }
    }

    private static async Task<Socket> RaceAsync(IPAddress[] addresses, int port, CancellationToken ct)
    {
        // Alternate IPv6 / IPv4 so a broken IPv6 route costs one stagger, not one timeout per address.
        var v6 = addresses.Where(a => a.AddressFamily == AddressFamily.InterNetworkV6).ToList();
        var v4 = addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToList();
        var ordered = new Queue<IPAddress>();
        for (var i = 0; i < Math.Max(v6.Count, v4.Count); i++)
        {
            if (i < v6.Count) ordered.Enqueue(v6[i]);
            if (i < v4.Count) ordered.Enqueue(v4[i]);
        }
        if (ordered.Count == 0) throw new SocketException((int)SocketError.HostNotFound);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = new List<Task<Socket>>();
        Exception? last = null;
        try
        {
            while (ordered.Count > 0 || running.Count > 0)
            {
                if (ordered.TryDequeue(out var address)) running.Add(ConnectOneAsync(address, port, cts.Token));

                var pace = ordered.Count > 0 ? Task.Delay(AddressStagger, cts.Token) : null;
                while (running.Count > 0)
                {
                    var done = await Task.WhenAny(pace is null ? running.Cast<Task>() : running.Cast<Task>().Append(pace));
                    if (done == pace) break;
                    var attempt = (Task<Socket>)done;
                    running.Remove(attempt);
                    try { return await attempt; }
                    catch (Exception ex) { last = ex; }
                    if (ordered.Count > 0) break; // failed fast: go straight to the next address
                }
                ct.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            cts.Cancel();
            foreach (var loser in running)
                _ = loser.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result.Dispose(); else _ = t.Exception; }, TaskScheduler.Default);
        }
        throw last as SocketException ?? new SocketException((int)SocketError.HostUnreachable);
    }

    private static async Task<Socket> ConnectOneAsync(IPAddress address, int port, CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(AddressTimeout);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), timeout.Token);
            return socket;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            socket.Dispose();
            throw new SocketException((int)SocketError.TimedOut);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // ─── Buffered requests with retries ──────────────────────────────────────

    /// <summary>
    /// Sends the request and reads the whole body, starting over on network trouble and on 502 / 503 / 504.
    /// Other statuses are returned as they are. <paramref name="createRequest"/> runs once per attempt.
    /// </summary>
    public static async Task<HttpResult> SendAsync(
        HttpClient http, Func<HttpRequestMessage> createRequest, CancellationToken ct = default, HttpRetryPolicy? policy = null)
    {
        policy ??= HttpRetryPolicy.Default;
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var result = await SendOnceAsync(http, createRequest, policy, ct);
                if (result.Status is not (502 or 503 or 504) || attempt >= policy.Attempts) return result;
            }
            catch (Exception ex) when (attempt < policy.Attempts && NetworkErrors.IsTransient(ex, ct))
            {
                // next attempt
            }
            await Task.Delay(policy.InitialDelay * Math.Pow(3, attempt - 1), ct);
        }
    }

    private static async Task<HttpResult> SendOnceAsync(
        HttpClient http, Func<HttpRequestMessage> createRequest, HttpRetryPolicy policy, CancellationToken ct)
    {
        using var request = createRequest();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(policy.HeaderTimeout);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            cts.CancelAfter(policy.StallTimeout);

            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
            var expected = response.Content.Headers.ContentLength;
            using var body = new MemoryStream(expected is > 0 and < int.MaxValue ? (int)expected.Value : 0);
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer, cts.Token)) > 0)
            {
                body.Write(buffer, 0, read);
                cts.CancelAfter(policy.StallTimeout); // every byte buys more time: slow is fine, silent is not
            }

            return new HttpResult(
                (int)response.StatusCode,
                body.Capacity == body.Length ? body.GetBuffer() : body.ToArray(),
                response.RequestMessage?.RequestUri ?? request.RequestUri!,
                response.Content.Headers.ContentType?.MediaType ?? "");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"{request.RequestUri?.Host} did not answer in time.");
        }
    }
}
