using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;

namespace y2akio.Services.Net;

/// <summary>What went wrong with a link or download, as far as the user can do something about it.</summary>
public enum FailureKind
{
    Unknown,
    Dns,              // host name could not be resolved
    ConnectionBlocked,// connection reset / refused / TLS broken: typical for DPI filtering
    Timeout,
    Offline,
    RateLimited,
    LoginRequired,
    NotFound,
    Forbidden,
    Drm,
    UnsupportedUrl,
    NoMedia,
    DiskFull,
    FolderAccess,
    ToolMissing,
}

/// <summary>
/// One place that decides whether a failure is worth retrying and how to describe it, for .NET exceptions
/// and for yt-dlp's stderr alike.
/// </summary>
public static class NetworkErrors
{
    private static readonly string[] DnsMarkers =
    {
        "No such host is known", "getaddrinfo failed", "Failed to resolve", "Could not resolve host", "Name or service not known",
        "Temporary failure in name resolution", "NameResolutionError", "nodename nor servname", "requested name is valid, but no data",
        "Không có máy chủ nào như thế",
    };

    private static readonly string[] BlockedMarkers =
    {
        "Connection reset", "ConnectionResetError", "forcibly closed", "Connection aborted", "Connection refused", "actively refused",
        "Remote end closed", "RemoteDisconnected", "UNEXPECTED_EOF", "EOF occurred in violation", "SSL connection could not be established",
        "Recv failure", "Send failure", "SSL_ERROR_SYSCALL", "TLS connect error", "response ended prematurely", "WRONG_VERSION_NUMBER",
        "error occurred while sending the request", "unexpected EOF", "transport connection",
    };

    private static readonly string[] TimeoutMarkers =
    {
        "timed out", "TimeoutError", "did not answer in time", "Operation too slow", "No data for", "did not properly respond",
    };

    private static readonly string[] OfflineMarkers =
    {
        "Network is unreachable", "No route to host", "unreachable network", "unreachable host", "network is down",
    };

    // "giving up after": yt-dlp used up its own retries. "Conflict": bytes missing, resumable.
    private static readonly string[] OtherTransientMarkers =
    {
        "IncompleteRead", "HTTP Error 500", "HTTP Error 502", "HTTP Error 503", "HTTP Error 504", "HTTP 500", "HTTP 502", "HTTP 503", "HTTP 504",
        "giving up after", "Unable to download video data: <", "times in a row", "Connection closed before", "content too short",
    };

    public static bool IsDnsFailure(string? text) => ContainsAny(text, DnsMarkers);

    /// <summary>yt-dlp output that describes network trouble: running the same thing again may well work.</summary>
    public static bool IsTransient(string? text)
    {
        text = ErrorLines(text);
        return ContainsAny(text, DnsMarkers) || ContainsAny(text, BlockedMarkers) || ContainsAny(text, TimeoutMarkers)
            || ContainsAny(text, OfflineMarkers) || ContainsAny(text, OtherTransientMarkers);
    }

    /// <summary>
    /// Only the "ERROR:" lines of yt-dlp's stderr when there are any: warnings in between often mention a
    /// retry that worked ("timed out. Retrying (1/3)...") and must not decide what the failure was.
    /// </summary>
    private static string? ErrorLines(string? text)
    {
        if (text is null || !text.Contains("ERROR:", StringComparison.Ordinal)) return text;
        return string.Join('\n', text.Split('\n').Where(l => l.TrimStart().StartsWith("ERROR:", StringComparison.Ordinal)));
    }

    /// <summary>An exception that means "the network misbehaved", as opposed to a cancellation or a real answer from the server.</summary>
    public static bool IsTransient(Exception ex, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return false;
        return ex switch
        {
            HttpRequestException { StatusCode: { } status } => (int)status >= 500 || status == HttpStatusCode.RequestTimeout,
            HttpRequestException or SocketException or TimeoutException or OperationCanceledException => true,
            IOException io => !IsDiskFull(io) && io is not (FileNotFoundException or DirectoryNotFoundException or PathTooLongException),
            _ => false,
        };
    }

    public static bool IsDiskFull(Exception ex) =>
        ex is IOException io && (io.HResult & 0xFFFF) is 0x70 or 0x27; // ERROR_DISK_FULL / ERROR_HANDLE_DISK_FULL

    public static FailureKind Classify(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData }:
                    return FailureKind.Dns;
                case SocketException { SocketErrorCode: SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown }:
                    return FailureKind.Offline;
                case SocketException { SocketErrorCode: SocketError.TimedOut }:
                case TimeoutException:
                    return FailureKind.Timeout;
                case SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.ConnectionRefused }:
                    return FailureKind.ConnectionBlocked;
                case UnauthorizedAccessException or DirectoryNotFoundException or DriveNotFoundException:
                    return FailureKind.FolderAccess;
                case System.ComponentModel.Win32Exception { NativeErrorCode: 2 or 3 }:
                    return FailureKind.ToolMissing;
                case IOException when IsDiskFull(e):
                    return FailureKind.DiskFull;
            }
        }
        return Classify(ex.Message);
    }

    /// <summary>Classifies yt-dlp's stderr or an exception message. Order matters: specific causes before generic ones.</summary>
    public static FailureKind Classify(string? text)
    {
        text = ErrorLines(text);
        if (string.IsNullOrWhiteSpace(text)) return FailureKind.Unknown;
        if (Has(text, "No space left", "Not enough disk space", "not enough space on the disk")) return FailureKind.DiskFull;
        if (Has(text, "[Errno 13]", "Permission denied", "is FAT32")) return FailureKind.FolderAccess;
        if (IsDnsFailure(text)) return FailureKind.Dns;
        if (ContainsAny(text, OfflineMarkers)) return FailureKind.Offline;
        if (Has(text, "DRM")) return FailureKind.Drm;
        if (Has(text, "HTTP Error 429", "HTTP 429", "Too Many Requests", "rate-limit", "rate limit")) return FailureKind.RateLimited;
        if (Has(text, "Sign in to confirm", "login required", "log in", "logged-in", "logged in", "Use --cookies", "requires authentication",
                "NSFW tweet", "Private video", "is private", "members-only", "account cookies", "HTTP Error 401")) return FailureKind.LoginRequired;
        if (Has(text, "No video could be found", "No video formats found", "There's no video", "no media found", "No media found")) return FailureKind.NoMedia;
        if (Has(text, "Unsupported URL", "is not a valid URL")) return FailureKind.UnsupportedUrl;
        if (Has(text, "HTTP Error 404", "HTTP 404", "HTTP Error 410", "Video unavailable", "has been removed", "no longer available",
                "does not exist", "doesn't exist", "This video is not available")) return FailureKind.NotFound;
        if (Has(text, "HTTP Error 403", "HTTP 403")) return FailureKind.Forbidden;
        if (ContainsAny(text, BlockedMarkers)) return FailureKind.ConnectionBlocked;
        if (ContainsAny(text, TimeoutMarkers)) return FailureKind.Timeout;
        return FailureKind.Unknown;
    }

    /// <summary>
    /// The line that says what failed: yt-dlp's last "ERROR:" line (its first line is often an unrelated
    /// warning), otherwise the first non-empty line. The "ERROR:" prefix and "please report" boilerplate are dropped.
    /// </summary>
    public static string MainLine(string? text, int maxLength = 300)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var line = lines.LastOrDefault(l => l.StartsWith("ERROR:", StringComparison.Ordinal)) ?? lines[0];
        if (line.StartsWith("ERROR:", StringComparison.Ordinal)) line = line["ERROR:".Length..].Trim();
        foreach (var tail in new[] { "; please report this issue", " (caused by ", ". Use --list-formats" })
        {
            var cut = line.IndexOf(tail, StringComparison.Ordinal);
            if (cut > 0) line = line[..cut];
        }
        return line.Length > maxLength ? line[..maxLength] + "…" : line;
    }

    private static bool Has(string text, params string[] markers) => ContainsAny(text, markers);

    private static bool ContainsAny(string? text, string[] markers) =>
        !string.IsNullOrEmpty(text) && markers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase));
}
