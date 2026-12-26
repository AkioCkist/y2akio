using System;
using y2akio.Services.Net;

namespace y2akio.Services;

/// <summary>yt-dlp exited with an error. <see cref="Exception.Message"/> is its whole stderr.</summary>
public sealed class YtDlpException : InvalidOperationException
{
    public YtDlpException(string stderr) : base(string.IsNullOrWhiteSpace(stderr) ? "yt-dlp failed without an error message." : stderr.Trim()) { }
}

/// <summary>Turns a failure into one readable sentence in the UI language, with the technical reason behind it.</summary>
public static class ErrorMessages
{
    public static string Describe(Exception ex)
    {
        // The site services throw InvalidOperationException with a message written for the user.
        if (ex is InvalidOperationException { InnerException: null } and not YtDlpException) return ex.Message;

        var detail = NetworkErrors.MainLine(ex.Message);
        var kind = NetworkErrors.Classify(ex);
        return kind == FailureKind.Unknown ? detail : $"{LocalizationService.Get("Error." + kind)} ({detail})";
    }

    /// <summary>True when trying the same download again later can work.</summary>
    public static bool IsRetryable(Exception ex)
    {
        if (ex is YtDlpException) return NetworkErrors.IsTransient(ex.Message);
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (NetworkErrors.IsDiskFull(e)) return false;
            if (NetworkErrors.IsTransient(e)) return true;
        }
        return false;
    }

    /// <summary>
    /// Picks the more useful of two failures for the same link: the site's own page (photos) and yt-dlp (video).
    /// "No video in this post" says nothing when the page that would have shown the photos never loaded.
    /// </summary>
    public static Exception MoreUseful(Exception page, Exception ytDlp) =>
        NetworkErrors.Classify(ytDlp) is FailureKind.NoMedia or FailureKind.UnsupportedUrl or FailureKind.Unknown || !IsRetryable(page)
            ? page
            : ytDlp;
}
