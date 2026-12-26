using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace y2akio.Services.Net;

/// <summary>
/// A tiny HTTP proxy on 127.0.0.1 that gives yt-dlp the app's <see cref="ResilientDns"/>. yt-dlp resolves host
/// names itself, so when Windows' DNS fails it dies with "getaddrinfo failed"; with
/// <c>--proxy</c> pointing here, only the host name reaches this process and TLS stays end to end between
/// yt-dlp and the site. Started on first use, only used while the system's DNS misbehaves.
/// A random password keeps other programs on the machine from using it.
/// </summary>
public sealed class LocalTunnelProxy : IDisposable
{
    private static readonly Lazy<LocalTunnelProxy> SharedInstance = new(() => new LocalTunnelProxy());
    public static LocalTunnelProxy Shared => SharedInstance.Value;

    private const int MaxHeaderBytes = 32 * 1024;
    private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ResilientDns? _dns;
    private readonly string _expectedAuthorization;

    /// <summary>Value for yt-dlp's <c>--proxy</c>, password included.</summary>
    public string Url { get; }

    public LocalTunnelProxy(ResilientDns? dns = null)
    {
        _dns = dns;
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        _expectedAuthorization = "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("y2akio:" + password));
        _listener.Start();
        Url = $"http://y2akio:{password}@127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _ = AcceptLoopAsync();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            Socket client;
            try { client = await _listener.AcceptSocketAsync(_stop.Token); }
            catch (SocketException) { continue; } // that one client went away before it was accepted
            catch { return; }
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(Socket client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                await using var downstream = new NetworkStream(client, ownsSocket: false);
                var (head, rest) = await ReadHeadAsync(downstream);
                var lines = head.Split("\r\n");
                var parts = lines[0].Split(' ');
                if (parts.Length < 3) { await ReplyAsync(downstream, "400 Bad Request"); return; }

                if (!IsAuthorized(lines))
                {
                    await ReplyAsync(downstream, "407 Proxy Authentication Required", "Proxy-Authenticate: Basic realm=\"y2akio\"\r\n");
                    return;
                }

                // HTTPS arrives as "CONNECT host:443"; plain HTTP as "GET http://host/path".
                var isConnect = parts[0] == "CONNECT";
                if (!Uri.TryCreate(isConnect ? "https://" + parts[1] : parts[1], UriKind.Absolute, out var target))
                {
                    await ReplyAsync(downstream, "400 Bad Request");
                    return;
                }

                Socket server;
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    timeout.CancelAfter(ConnectTimeout);
                    server = await ResilientHttp.ConnectAsync(target.IdnHost, target.Port, _dns, timeout.Token);
                }
                catch (Exception ex)
                {
                    var status = NetworkErrors.Classify(ex) == FailureKind.Dns ? "502 Could not resolve host" : "504 Gateway Timeout";
                    await ReplyAsync(downstream, status);
                    return;
                }

                using (server)
                {
                    await using var upstream = new NetworkStream(server, ownsSocket: false);
                    if (isConnect) await downstream.WriteAsync("HTTP/1.1 200 Connection established\r\n\r\n"u8.ToArray(), _stop.Token);
                    else await upstream.WriteAsync(Encoding.Latin1.GetBytes(ToOriginRequest(lines, parts, target)), _stop.Token);
                    if (rest.Length > 0) await upstream.WriteAsync(rest, _stop.Token);

                    // Either side closing ends its direction; the other may still have data to deliver.
                    await Task.WhenAll(PumpAsync(downstream, upstream, server), PumpAsync(upstream, downstream, client));
                }
            }
            catch
            {
                // one broken connection: yt-dlp sees it close and retries
            }
        }
    }

    private bool IsAuthorized(string[] lines)
    {
        const string name = "Proxy-Authorization:";
        foreach (var line in lines)
        {
            if (!line.StartsWith(name, StringComparison.OrdinalIgnoreCase)) continue;
            return CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(line[name.Length..].Trim()), Encoding.ASCII.GetBytes(_expectedAuthorization));
        }
        return false;
    }

    /// <summary>Rewrites a proxy-style request ("GET http://host/x") to what the origin server expects ("GET /x"), one request per connection.</summary>
    private static string ToOriginRequest(string[] lines, string[] requestLine, Uri target)
    {
        var sb = new StringBuilder($"{requestLine[0]} {target.PathAndQuery} HTTP/1.1\r\n");
        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i].Length == 0
                || lines[i].StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase)
                || lines[i].StartsWith("Connection:", StringComparison.OrdinalIgnoreCase)) continue;
            sb.Append(lines[i]).Append("\r\n");
        }
        return sb.Append("Connection: close\r\n\r\n").ToString();
    }

    private async Task PumpAsync(Stream from, Stream to, Socket toSocket)
    {
        try { await from.CopyToAsync(to, 64 * 1024, _stop.Token); }
        catch { /* closed by either side */ }
        try { toSocket.Shutdown(SocketShutdown.Send); } catch { /* already closed */ }
    }

    /// <summary>Reads up to the blank line that ends the request head; returns the head and whatever arrived after it.</summary>
    private async Task<(string Head, byte[] Remainder)> ReadHeadAsync(Stream stream)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        timeout.CancelAfter(HeaderTimeout);
        var buffer = new byte[MaxHeaderBytes];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(length), timeout.Token);
            if (read == 0) throw new EndOfStreamException();
            length += read;
            var end = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
            if (end >= 0) return (Encoding.Latin1.GetString(buffer, 0, end), buffer[(end + 4)..length]);
        }
        throw new InvalidDataException("Request head too large.");
    }

    private async Task ReplyAsync(Stream stream, string status, string headers = "") =>
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\n{headers}Content-Length: 0\r\nConnection: close\r\n\r\n"), _stop.Token);

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
