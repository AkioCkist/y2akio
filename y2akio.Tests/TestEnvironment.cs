using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;

namespace y2akio.Tests;

internal static class TestEnvironment
{
    /// <summary>The app's settings, history and queue of the person running the tests stay untouched.</summary>
    [ModuleInitializer]
    public static void UseOwnDataFolder() =>
        Environment.SetEnvironmentVariable("Y2AKIO_DATA_DIR", Path.Combine(Path.GetTempPath(), "y2akio-tests", "data-" + Environment.ProcessId));

    /// <summary>The bundled tools (y2akio\bin), or null on a checkout without them.</summary>
    public static string? BinFolder { get; } = FindBin();

    private static string? FindBin()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var bin = Path.Combine(dir.FullName, "y2akio", "bin");
            if (File.Exists(Path.Combine(bin, "yt-dlp", "yt-dlp.exe"))) return bin;
        }
        return null;
    }
}

/// <summary>A folder that is deleted after the test.</summary>
public sealed class TempFolder : IDisposable
{
    public string Path { get; } = Directory.CreateDirectory(
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "y2akio-tests", Guid.NewGuid().ToString("N"))).FullName;

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch { /* temp folder */ }
    }
}

/// <summary>A TCP server that decides per connection whether to answer, reset, or stay silent, as a filtered network does.</summary>
public sealed class RawServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<int, string, string?> _answer;
    private int _connections;

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public int Connections => Volatile.Read(ref _connections);
    public const string Silent = "silent";

    /// <param name="answer">(connection number from 1, request head) → raw response; null = reset the connection; <see cref="Silent"/> = never answer.</param>
    public RawServer(Func<int, string, string?> answer)
    {
        _answer = answer;
        _listener.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                Socket client;
                try { client = await _listener.AcceptSocketAsync(_stop.Token); }
                catch { return; }
                _ = Task.Run(() => ServeAsync(client));
            }
        });
    }

    public static string Ok(string body, string type = "application/json") =>
        $"HTTP/1.1 200 OK\r\nContent-Type: {type}\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";

    private async Task ServeAsync(Socket client)
    {
        using (client)
        {
            try
            {
                var buffer = new byte[16 * 1024];
                var read = await client.ReceiveAsync(buffer, _stop.Token);
                var answer = _answer(Interlocked.Increment(ref _connections), Encoding.ASCII.GetString(buffer, 0, read));
                if (answer is null)
                {
                    client.LingerState = new LingerOption(true, 0); // closes with a RST, like a DPI filter
                    return;
                }
                if (answer == Silent) { await Task.Delay(Timeout.Infinite, _stop.Token); return; }
                await client.SendAsync(Encoding.UTF8.GetBytes(answer), _stop.Token);
                client.Shutdown(SocketShutdown.Send);
                await client.ReceiveAsync(buffer, _stop.Token);
            }
            catch { /* the client went away */ }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
