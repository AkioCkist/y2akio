using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace y2akio.Services.Net;

/// <summary>
/// Host name lookup that survives a flaky or filtered DNS server. Windows' resolver is asked first; when
/// it fails, returns a bogus address, or has not answered after <see cref="HedgeDelay"/>, the same
/// question goes to public DNS-over-HTTPS servers and the first usable answer wins.
/// <para>
/// Why: DPI bypass tools (GoodbyeDPI and friends) redirect DNS packets, and many lookups then fail or
/// hang for ~11 s; without such a tool, some ISPs simply do not resolve x.com. Both used to end in
/// "No such host is known". DoH runs over port 443 to fixed IPs, so neither affects it.
/// </para>
/// The host name only leaves for the public servers when Windows' own lookup is failing or slow, and never for
/// local names.
/// </summary>
public sealed class ResilientDns
{
    public static ResilientDns Shared { get; } = new();

    public delegate Task<IPAddress[]> Lookup(string host, CancellationToken ct);

    private static readonly TimeSpan CacheTime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan UnhealthyTime = TimeSpan.FromMinutes(2);

    private readonly Lookup _system;
    private readonly Lookup _fallback;
    private readonly ConcurrentDictionary<string, (IPAddress[] Addresses, DateTime At)> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<Task<IPAddress[]>>> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private long _unhealthyUntilTicks;

    /// <summary>How long Windows' resolver may take before the public servers are asked as well.</summary>
    public TimeSpan HedgeDelay { get; init; } = TimeSpan.FromMilliseconds(700);

    /// <summary>Longest a lookup may take in total.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(12);

    public ResilientDns(Lookup? system = null, Lookup? fallback = null)
    {
        _system = system ?? ((host, ct) => Dns.GetHostAddressesAsync(host, ct));
        _fallback = fallback ?? DnsOverHttps.LookupAsync;
    }

    /// <summary>
    /// False for a while after Windows' resolver failed a lookup the public servers could answer. Child
    /// processes (yt-dlp) resolve names on their own, so they are sent through <see cref="LocalTunnelProxy"/> then.
    /// </summary>
    public bool SystemHealthy => DateTime.UtcNow.Ticks >= Interlocked.Read(ref _unhealthyUntilTicks);

    public async Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct = default)
    {
        if (IPAddress.TryParse(host.Trim('[', ']'), out var literal)) return new[] { literal };
        if (_cache.TryGetValue(host, out var hit) && DateTime.UtcNow - hit.At < CacheTime) return hit.Addresses;

        // Parallel requests for the same host share one lookup. It runs on its own timeout: one caller
        // giving up must not fail the others.
        var lookup = _inFlight.GetOrAdd(host, h => new Lazy<Task<IPAddress[]>>(() => LookupOnceAsync(h)));
        try
        {
            return await lookup.Value.WaitAsync(ct);
        }
        catch (SocketException) when (hit.Addresses is { Length: > 0 })
        {
            return hit.Addresses; // stale, but better than failing: CDN addresses rarely change within a session
        }
    }

    private async Task<IPAddress[]> LookupOnceAsync(string host)
    {
        await Task.Yield(); // let GetOrAdd's caller see the entry before it can be removed again
        try { return await LookupAsync(host); }
        finally { _inFlight.TryRemove(host, out _); }
    }

    /// <summary>
    /// Looks the link's host up before yt-dlp needs it: the answer is then in Windows' DNS cache, and a
    /// failing resolver is noticed here instead of after a failed yt-dlp run. Never throws.
    /// </summary>
    public async Task ProbeAsync(string url, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.HostNameType != UriHostNameType.Dns) return;
        try { await ResolveAsync(uri.IdnHost, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { /* yt-dlp reports it */ }
    }

    /// <summary>Records that another program (yt-dlp) could not resolve a name through Windows.</summary>
    public void MarkSystemUnhealthy() =>
        Interlocked.Exchange(ref _unhealthyUntilTicks, (DateTime.UtcNow + UnhealthyTime).Ticks);

    /// <summary>
    /// Asks only the public servers. Used when connecting to every address from Windows' resolver failed
    /// (filtered DNS can return a wrong, unreachable address).
    /// </summary>
    public async Task<IPAddress[]> ResolveWithFallbackOnlyAsync(string host, CancellationToken ct = default)
    {
        if (IsLocalName(host)) return Array.Empty<IPAddress>();
        try
        {
            var addresses = await _fallback(host, ct);
            if (addresses.Length > 0) _cache[host] = (addresses, DateTime.UtcNow);
            return addresses;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return Array.Empty<IPAddress>();
        }
    }

    private async Task<IPAddress[]> LookupAsync(string host)
    {
        using var cts = new CancellationTokenSource(Timeout);
        var ct = cts.Token;
        var system = SystemAsync(host, ct);

        if (IsLocalName(host)) return await system ?? throw NotFound();

        // Healthy: give Windows a head start. Known to be failing: ask both at once.
        if (SystemHealthy)
        {
            await Task.WhenAny(system, Task.Delay(HedgeDelay, ct));
            if (system.IsCompletedSuccessfully && system.Result is { } quick) return Remember(host, quick);
        }

        var fallback = FallbackAsync(host, ct);
        var first = await Task.WhenAny(system, fallback);
        var answer = await first ?? await (first == system ? fallback : system);
        cts.Cancel(); // stop the loser

        if (answer is null) throw NotFound();
        if (!system.IsCompletedSuccessfully || system.Result is null)
            MarkSystemUnhealthy();
        return Remember(host, answer);
    }

    /// <summary>Windows' answer, or null when it failed or is unusable.</summary>
    private async Task<IPAddress[]?> SystemAsync(string host, CancellationToken ct)
    {
        try
        {
            // WaitAsync: a hung getaddrinfo call does not react to cancellation.
            var addresses = await _system(host, ct).WaitAsync(ct);
            if (!IsLocalName(host)) addresses = addresses.Where(a => !IsBogus(a)).ToArray();
            return addresses.Length > 0 ? addresses : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<IPAddress[]?> FallbackAsync(string host, CancellationToken ct)
    {
        try
        {
            var addresses = await _fallback(host, ct).WaitAsync(ct);
            return addresses.Length > 0 ? addresses : null;
        }
        catch
        {
            return null;
        }
    }

    private IPAddress[] Remember(string host, IPAddress[] addresses)
    {
        _cache[host] = (addresses, DateTime.UtcNow);
        return addresses;
    }

    private static SocketException NotFound() => new((int)SocketError.HostNotFound);

    /// <summary>Loopback / unspecified answers for a public site come from a DNS filter, not from the site.</summary>
    private static bool IsBogus(IPAddress a) =>
        IPAddress.IsLoopback(a) || a.Equals(IPAddress.Any) || a.Equals(IPAddress.IPv6Any);

    /// <summary>Names that only mean something on this machine or network; never sent to a public server.</summary>
    internal static bool IsLocalName(string host)
    {
        host = host.TrimEnd('.');
        if (!host.Contains('.')) return true;
        string[] suffixes = { ".local", ".localhost", ".lan", ".home", ".internal", ".intranet", ".corp", ".home.arpa", ".test" };
        return suffixes.Any(s => host.EndsWith(s, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>A-record lookups over HTTPS at Cloudflare and Google, addressed by IP so no DNS is needed to reach them.</summary>
internal static class DnsOverHttps
{
    private static readonly string[] Servers =
    {
        "https://1.1.1.1/dns-query?type=A&name=",
        "https://8.8.8.8/resolve?type=A&name=",
        "https://1.0.0.1/dns-query?type=A&name=",
        "https://8.8.4.4/resolve?type=A&name=",
    };

    private static readonly TimeSpan Stagger = TimeSpan.FromMilliseconds(400);

    private static readonly Lazy<HttpClient> Http = new(() =>
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(4),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        })
        { Timeout = TimeSpan.FromSeconds(6) };
        client.DefaultRequestHeaders.Accept.ParseAdd("application/dns-json");
        return client;
    });

    /// <summary>Starts the servers one after another, <see cref="Stagger"/> apart; the first answer wins.</summary>
    public static async Task<IPAddress[]> LookupAsync(string host, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = new List<Task<IPAddress[]?>>();
        try
        {
            for (var next = 0; next < Servers.Length || running.Count > 0;)
            {
                if (next < Servers.Length) running.Add(AskAsync(Servers[next++], host, cts.Token));

                var pace = next < Servers.Length ? Task.Delay(Stagger, cts.Token) : null;
                while (running.Count > 0)
                {
                    var done = await Task.WhenAny(pace is null ? running.Cast<Task>() : running.Cast<Task>().Append(pace));
                    if (done == pace) break; // slow server: bring in the next one
                    var answer = (Task<IPAddress[]?>)done;
                    running.Remove(answer);
                    if (await answer is { } addresses) return addresses; // may be empty: the name really does not exist
                }
                ct.ThrowIfCancellationRequested();
            }
            return Array.Empty<IPAddress>();
        }
        finally
        {
            cts.Cancel();
        }
    }

    /// <returns>The addresses, an empty array when the server says the name has none, or null when the server could not be asked.</returns>
    private static async Task<IPAddress[]?> AskAsync(string server, string host, CancellationToken ct)
    {
        try
        {
            using var response = await Http.Value.GetAsync(server + Uri.EscapeDataString(host), ct);
            if (!response.IsSuccessStatusCode) return null;
            return Parse(await response.Content.ReadAsStringAsync(ct));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Parses the <c>application/dns-json</c> format both servers use.</summary>
    internal static IPAddress[]? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("Status", out var status) || status.ValueKind != JsonValueKind.Number) return null;
        if (status.GetInt32() is not (0 or 3)) return null; // 0 = NOERROR, 3 = NXDOMAIN; SERVFAIL etc.: ask another server
        if (!root.TryGetProperty("Answer", out var answers) || answers.ValueKind != JsonValueKind.Array) return Array.Empty<IPAddress>();

        return answers.EnumerateArray()
            .Where(a => a.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.Number && t.GetInt32() == 1)
            .Select(a => a.TryGetProperty("data", out var d) && IPAddress.TryParse(d.GetString(), out var ip) ? ip : null)
            .OfType<IPAddress>()
            .ToArray();
    }
}
