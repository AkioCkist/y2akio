using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using y2akio.Models;
using y2akio.Services.Net;

namespace y2akio.Services;

/// <summary>URL analysis, normalization, retry policy, and preview metadata.</summary>
public partial class YtDlpService
{
    /// <summary>
    /// Analyzes a pasted link. Runs a fast <c>--flat-playlist</c> probe first. Playlists return
    /// entry metadata; definite single-video URLs go directly to the full format analysis.
    /// </summary>
    /// <param name="cookiesPath">Optional Netscape cookies file for login-gated sites.</param>
    public async Task<AnalyzeResult> AnalyzeAsync(string url, string? cookiesPath = null, CancellationToken ct = default)
    {
        // Fast path: a URL that is definitely one video needs no playlist probe — a flat probe on a
        // single video costs a full extraction (~3s) AND still returns the full formats array, so it
        // would only be wasted work before the real dump below. Go straight to the single dump.
        if (LooksLikeSingleVideoUrl(url))
            return new AnalyzeResult { IsPlaylist = false, Video = await AnalyzeVideoAsync(url, cookiesPath, ct) };

        var flatJson = await RunDumpJsonAsync(url, flat: true, cookiesPath, ct);

        string next;
        using (var doc = JsonDocument.Parse(flatJson))
        {
            var root = doc.RootElement;
            if (root.TryGetProperty("entries", out _))
            {
                var playlist = PlaylistInfo.FromFlatJson(root, url);
                if (playlist.Entries.Count == 0) throw new InvalidOperationException(LocalizationService.Get("Error.EmptyPlaylist"));
                if (playlist.Entries.Count > 1) return new AnalyzeResult { IsPlaylist = true, Playlist = playlist };

                // A list of one is that one video (some sites wrap every video in a playlist).
                if (playlist.Entries[0].AnalyzedVideo is { } only) return new AnalyzeResult { IsPlaylist = false, Video = only };
                next = playlist.Entries[0].Url;
            }
            // --flat-playlist only stops yt-dlp from resolving *playlist entries*; on a single video
            // (TikTok, Facebook, Instagram, X, Vimeo, ...) it already ran the full extractor and the
            // probe carries the complete formats list. Reuse it instead of a second full extraction.
            else if (HasFormats(root))
            {
                return new AnalyzeResult { IsPlaylist = false, Video = VideoInfo.FromJson(flatJson, url) };
            }
            else
            {
                next = url;
            }
        }

        return new AnalyzeResult { IsPlaylist = false, Video = await AnalyzeVideoAsync(next, cookiesPath, ct) };
    }

    private static bool HasFormats(JsonElement info) =>
        info.TryGetProperty("formats", out var formats) && formats.ValueKind == JsonValueKind.Array && formats.GetArrayLength() > 0;

    /// <summary>Runs a full (non-flat) `yt-dlp --dump-single-json <url>` for one specific video, formats included.</summary>
    /// <param name="cookiesPath">Netscape cookies.txt path for login-gated sites (X/Twitter, ...). Null/empty = no cookies.</param>
    public async Task<VideoInfo> AnalyzeVideoAsync(string url, string? cookiesPath = null, CancellationToken ct = default) =>
        VideoInfo.FromJson(await DumpSingleVideoAsync(url, cookiesPath, ct), url);

    /// <summary>Info JSON of exactly one video: a site that wraps it in a playlist anyway is unwrapped to its first playable entry.</summary>
    private async Task<string> DumpSingleVideoAsync(string url, string? cookiesPath, CancellationToken ct)
    {
        var json = await RunDumpJsonAsync(url, flat: false, cookiesPath, ct);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array) return json;

        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.Object && HasFormats(entry)) return entry.GetRawText();
        }
        throw new InvalidOperationException(LocalizationService.Get("Error.EmptyPlaylist"));
    }

    /// <summary>
    /// Cheap YouTube-only title/author/thumbnail via the oEmbed endpoint (~0.2s, no yt-dlp process).
    /// Used to paint the options card while the full dump is still running. Never throws — returns null
    /// for non-YouTube URLs, HTTP errors, and unparseable/blocked responses (age-restricted, private...).
    /// </summary>
    public async Task<YouTubePreview?> FetchYouTubePreviewAsync(string url, CancellationToken ct = default)
    {
        try
        {
            if (!IsYouTubeUrl(url)) return null;

            var endpoint = $"https://www.youtube.com/oembed?url={Uri.EscapeDataString(url)}&format=json";
            var response = await MediaGalleryService.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, endpoint), ct);
            if (!response.IsSuccess) return null;

            using var doc = JsonDocument.Parse(response.Body);
            var root = doc.RootElement;
            string GetStr(string name) =>
                root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

            var title = GetStr("title");
            if (string.IsNullOrWhiteSpace(title)) return null;
            return new YouTubePreview(title, GetStr("author_name"), GetStr("thumbnail_url"));
        }
        catch
        {
            return null; // oEmbed is a best-effort nicety; the full dump paints the card anyway
        }
    }

    /// <summary>Longest one analysis may take, retries included. A hung site must not leave the page "analyzing" forever.</summary>
    private static readonly TimeSpan AnalyzeTimeout = TimeSpan.FromMinutes(3);
    private const int AnalyzeNetworkRetries = 2;

    private async Task<string> RunDumpJsonAsync(string url, bool flat, string? cookiesPath, CancellationToken ct)
    {
        url = NormalizeUrl(url);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(AnalyzeTimeout);

        var lastError = "";
        try
        {
            await ResilientDns.Shared.ProbeAsync(url, timeout.Token);
            foreach (var attemptArgs in AttemptArgs(url, cookiesPath))
            {
                var args = new StringBuilder()
                    .Append("--dump-single-json --no-warnings --socket-timeout 15 ")
                    .Append(flat ? "--flat-playlist --playlist-items 1-500 " : "--no-playlist ")
                    .Append(FfmpegLocationArg())
                    .Append(JsRuntimeArg())
                    .Append(ImpersonateArg(url))
                    .Append(attemptArgs)
                    .Append($"\"{url}\"")
                    .ToString();

                for (var retry = 0; ; retry++)
                {
                    var (stdout, stderr, exitCode) = await RunProcessAsync(args, timeout.Token);
                    lastError = stderr;
                    if (exitCode == 0 && stdout.AsSpan().TrimStart().StartsWith("{")) return stdout;
                    if (retry >= AnalyzeNetworkRetries || !NetworkErrors.IsTransient(stderr)) break;

                    if (NetworkErrors.IsDnsFailure(stderr)) ResilientDns.Shared.MarkSystemUnhealthy(); // the next run goes through the local proxy
                    await Task.Delay(TimeSpan.FromSeconds(0.5 + retry), timeout.Token);
                }
                if (!IsRetryable(url, lastError)) break;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw lastError.Length > 0 ? new YtDlpException(lastError) : new TimeoutException($"{new Uri(url).Host} did not answer in time.");
        }

        throw new YtDlpException(lastError);
    }

    /// <summary>
    /// The yt-dlp variants to try in order, each as extra CLI args (cookies / client overrides):
    /// <list type="bullet">
    /// <item>YouTube: web client, then the Android player client. The web client is increasingly
    /// bot-blocked for specific videos ("This video is not available" / "The page needs to be
    /// reloaded"); Android is far less aggressive about bot checks (trade-off: a lower format
    /// ceiling — some videos only surface 360p through it).</item>
    /// <item>Facebook with cookies: anonymous first, then with cookies. A logged-in session gets a
    /// different page layout that yt-dlp's facebook extractor can't read ("No video formats found!"),
    /// while public videos extract fine anonymously; cookies remain the fallback for videos only
    /// visible when logged in (groups, friends-only).</item>
    /// <item>Everything else: one run, with cookies when imported.</item>
    /// </list>
    /// </summary>
    private static string[] AttemptArgs(string url, string? cookiesPath)
    {
        if (IsYouTubeUrl(url)) return new[] { "", "--extractor-args \"youtube:player_client=android\" " };

        var cookies = CookiesArg(cookiesPath, url);
        if (IsFacebookUrl(url) && cookies.Length > 0) return new[] { "", cookies };
        return new[] { cookies };
    }

    /// <summary>Whether a failed attempt is worth the next one in <see cref="AttemptArgs"/>.</summary>
    private static bool IsRetryable(string url, string error) =>
        !IsYouTubeUrl(url) || IsYoutubeClientRetryable(error);

    /// <summary>
    /// Passes the imported cookie jar to yt-dlp — except for YouTube. The imported file is the
    /// browser's *whole* jar, and sending it to YouTube trips Google's bot check
    /// ("The page needs to be reloaded"); YouTube extracts fine anonymously. Cookies only matter
    /// for login-gated content (X/Twitter, Facebook private/stories, ...).
    /// </summary>
    private static string CookiesArg(string? cookiesPath, string url)
    {
        if (string.IsNullOrWhiteSpace(cookiesPath)) return "";
        if (IsYouTubeUrl(url)) return "";
        return $"--cookies \"{cookiesPath}\" ";
    }

    /// <summary>
    /// Whether yt-dlp will use the imported cookies for this URL at all. YouTube never gets them
    /// (see <see cref="CookiesArg"/>), so callers can skip decrypting and writing cookies.txt.
    /// </summary>
    public static bool NeedsCookies(string url) => !IsYouTubeUrl(NormalizeUrl(url));

    private static bool IsYouTubeUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Host.EndsWith("youtube.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith("youtube-nocookie.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "youtu.be", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// True only when the URL *definitely* points at ONE video (so the playlist probe can be skipped —
    /// it costs a full extraction on a single video and still returns full formats). Conservative by
    /// design: anything ambiguous (channels, /playlist, list= params, non-YouTube hosts) returns false
    /// and keeps the flat-probe → playlist-detection path.
    /// </summary>
    public static bool LooksLikeSingleVideoUrl(string url)
    {
        url = NormalizeUrl(url); // same normalization RunDumpJsonAsync applies
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsYouTubeUrl(url)) return false;

        var query = uri.Query.TrimStart('?');
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var key = pair.Split('=', 2)[0];
            if (string.Equals(key, "list", StringComparison.OrdinalIgnoreCase)) return false; // in a playlist / watch-later
        }

        var host = uri.Host;
        var isShortHost = string.Equals(host, "youtu.be", StringComparison.OrdinalIgnoreCase);
        var segs = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (isShortHost) return segs.Length == 1 && !string.IsNullOrWhiteSpace(segs[0]);

        if (segs.Length == 1 && string.Equals(segs[0], "watch", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = pair.Split('=', 2);
                if (parts.Length == 2
                    && string.Equals(parts[0], "v", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(parts[1]))
                {
                    return true;
                }
            }
            return false;
        }

        // /shorts/<id>, /embed/<id>, /live/<id>, /v/<id>
        return segs.Length == 2
            && segs[0] is "shorts" or "embed" or "live" or "v"
            && !string.IsNullOrWhiteSpace(segs[1]);
    }

    /// <summary>
    /// Facebook/Instagram regularly bot-blocks plain requests, which surfaces as
    /// "[facebook] ...: Cannot parse data". `--impersonate chrome` (curl_cffi TLS fingerprint)
    /// makes the request look like a real browser — the bundled yt-dlp.exe supports it.
    /// Scoped to Facebook hosts so other extractors are unaffected.
    /// </summary>
    private static string ImpersonateArg(string url) =>
        IsFacebookUrl(url) ? "--impersonate chrome " : "";

    private static bool IsFacebookUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Host.EndsWith("facebook.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith("fb.watch", StringComparison.OrdinalIgnoreCase));

    private static bool IsInstagramUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Host.EndsWith("instagram.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// yt-dlp's facebook extractor does not recognize `/stories/<id>/<token>/` URLs at all
    /// ("Unsupported URL"), even with valid cookies. But the story ID is the video ID, and the
    /// extractor *does* handle `watch/?v=&lt;id&gt;` — so rewrite story links to that form
    /// before passing them on. (Anonymous story links also just redirect to login.php.)
    /// Quotes are escaped because the result is placed inside a quoted command-line argument.
    /// </summary>
    private static string NormalizeUrl(string url)
    {
        url = url.Replace("\"", "%22").TrimEnd('\\'); // a trailing backslash would escape the closing quote
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;
        if (!uri.Host.EndsWith("facebook.com", StringComparison.OrdinalIgnoreCase)) return url;
        if (!uri.AbsolutePath.StartsWith("/stories/", StringComparison.OrdinalIgnoreCase)) return url;

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2 || !long.TryParse(segments[1], out _)) return url;

        return $"{uri.Scheme}://{uri.Host}/watch/?v={segments[1]}";
    }
}
