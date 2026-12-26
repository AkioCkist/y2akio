using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using y2akio.Models;
using y2akio.Services.Downloads;

namespace y2akio.Services;

/// <summary>
/// Hands plain-HTTP formats to the multi-connection <see cref="SegmentedDownloader"/>. What it cannot fetch
/// (HLS / DASH fragments, cookie-bound files) is left to yt-dlp, which skips any format file that already exists.
/// </summary>
public partial class YtDlpService
{
    /// <summary>One file yt-dlp would download for the request, from the analysis or as resolved by <c>yt-dlp -j</c>.</summary>
    private sealed record ResolvedFormat(
        string FormatId,
        string Url,
        string Protocol,
        IReadOnlyDictionary<string, string> Headers,
        long SizeHint,
        bool HasFragments,
        bool NeedsCookies,
        string TargetPath,
        DateTime AvailableAtUtc);

    private sealed record ResolvedDownload(string FinalPath, bool Merged, IReadOnlyList<ResolvedFormat> Formats);

    /// <summary>
    /// Downloads the request's tracks and, when all of them are plain files, assembles the final file.
    /// Returns the chosen formats, and the result (null = yt-dlp has to finish).
    /// </summary>
    private async Task<(ResolvedDownload Plan, FinishedMedia? Done)> FetchWithEngineAsync(
        DownloadRequest req,
        string url,
        string infoPath,
        string transcodeArgs,
        DownloadEngineOptions engine,
        IProgress<DownloadProgress> progress,
        Action<string>? onLogLine,
        CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(infoPath, ct));
        var info = doc.RootElement;
        var work = Path.GetDirectoryName(infoPath)!;

        var local = PlanLocally(info, req, work);
        var plan = local ?? await ResolveDownloadAsync(req, url, infoPath, transcodeArgs, ct);
        var embed = req.ThumbnailMode == "embed" && CanHoldThumbnail(req);
        var thumbnail = embed || req.ThumbnailMode == "save"
            ? FetchThumbnailAsync(info, work, ct)
            : Task.FromResult<(string Path, string Url)?>(null);
        // Converted while the tracks are still downloading, so it costs no extra time.
        var cover = embed ? PrepareCoverAsync(thumbnail, work, ct) : Task.FromResult<string?>(null);

        var complete = await FetchTracksAsync(plan, req, url, infoPath, transcodeArgs, engine, progress, onLogLine, ct);
        var found = await thumbnail;
        if (found is null && (embed || req.ThumbnailMode == "save")) onLogLine?.Invoke("[engine] no thumbnail could be loaded.");
        var done = complete && local is not null
            ? await FinishInOnePassAsync(req, info, plan, await cover, progress, onLogLine, ct)
            : null;
        if (done is null && found is not null)
            await KeepOnlyThumbnailAsync(infoPath, found.Value.Url, ct);
        return (plan, done);
    }

    /// <summary>Fetches the plan's plain-HTTP files side by side. True when that was all of them.</summary>
    private async Task<bool> FetchTracksAsync(
        ResolvedDownload plan, DownloadRequest req, string url, string infoPath, string transcodeArgs,
        DownloadEngineOptions engine, IProgress<DownloadProgress> progress, Action<string>? onLogLine, CancellationToken ct)
    {
        if (plan.Merged && File.Exists(plan.FinalPath))
            return false; // merged by an earlier run; yt-dlp only repeats the post-processing

        var eligible = plan.Formats.Where(f => IsEngineEligible(f, out _)).ToList();
        foreach (var f in plan.Formats.Except(eligible))
        {
            IsEngineEligible(f, out var why);
            onLogLine?.Invoke($"[engine] format {f.FormatId}: {why} — yt-dlp downloads it.");
        }
        if (eligible.Count == 0) return false;

        // Overall progress across the files (video + audio), weighted by size when yt-dlp knows it.
        var main = eligible.MaxBy(f => f.SizeHint)!;
        var latest = eligible.ToDictionary(f => f, f => Sized(0, Math.Max(f.SizeHint, 0)));
        var gate = new object();
        // Google's limit counts for all files together.
        var limit = eligible.Any(f => IsGoogleVideo(f.Url)) ? Math.Min(engine.MaxConnections, MaxGoogleVideoConnections) : engine.MaxConnections;
        var pool = new ConnectionPool(Math.Max(1, limit));
        using var refreshing = new SemaphoreSlim(1, 1);
        var refreshedAt = DateTime.MinValue;

        await Task.WhenAll(eligible.Select(FetchAsync));

        // Bytes are in; what follows is merging / converting. Say so instead of a frozen "100%".
        progress.Report(new DownloadProgress { Percent = 99.9, StatusText = LocalizationService.Get("Downloads.Phase.Processing") });
        return eligible.Count == plan.Formats.Count;

        static SegmentedProgress Sized(long downloaded, long total) => new(downloaded, total, 0, null, 0, Array.Empty<SegmentSnapshot>());

        async Task FetchAsync(ResolvedFormat format)
        {
            if (File.Exists(format.TargetPath) && !DownloadState.Exists(format.TargetPath)
                && (format.SizeHint <= 0 || new FileInfo(format.TargetPath).Length == format.SizeHint))
            {
                onLogLine?.Invoke($"[engine] format {format.FormatId}: already on disk.");
                lock (gate) latest[format] = Sized(format.SizeHint, format.SizeHint);
                return;
            }

            // The sound is a tenth of the picture: it gets a small share, and the picture takes that over afterwards.
            var connections = format == main ? limit : Math.Max(1, limit / 3);
            var resuming = DownloadState.Exists(format.TargetPath);
            onLogLine?.Invoke($"[engine] format {format.FormatId}: {(resuming ? "resuming" : "downloading")} with up to {connections} connections → {Path.GetFileName(format.TargetPath)}");

            var downloader = new SegmentedDownloader(new SegmentedDownloadOptions
            {
                MaxConnections = connections,
                Pool = pool,
                RateLimiters = engine.RateLimiters,
            });
            await downloader.DownloadAsync(
                new DownloadSource(format.Url, format.Headers),
                format.TargetPath,
                new DirectProgress<SegmentedProgress>(p => Report(format, p)),
                refreshSource: token => RefreshAsync(format, token),
                ct);
            onLogLine?.Invoke($"[engine] format {format.FormatId}: done.");
        }

        void Report(ResolvedFormat format, SegmentedProgress p)
        {
            DownloadProgress report;
            lock (gate)
            {
                latest[format] = p;
                var all = latest.Values;
                var total = all.Sum(x => Math.Max(x.Total, 0));
                var downloaded = all.Sum(x => x.Downloaded);
                var speed = all.Where(x => x.ActiveConnections > 0).Sum(x => x.BytesPerSecond);
                TimeSpan? eta = speed > 0 && total > downloaded ? TimeSpan.FromSeconds((total - downloaded) / speed) : null;
                var sum = new SegmentedProgress(downloaded, total, speed, eta, all.Sum(x => x.ActiveConnections), latest[main].Segments);
                report = new DownloadProgress
                {
                    Percent = total > 0 ? Math.Min(99.9, downloaded * 100.0 / total) : 0,
                    StatusText = FormatEngineStatus(downloaded, total, sum),
                    BytesPerSecond = speed,
                    DownloadedBytes = downloaded,
                    TotalBytes = total,
                    Eta = eta,
                    Connections = sum.ActiveConnections,
                    Segments = sum.Segments, // the bar shows the largest file
                    SegmentsTotal = latest[main].Total,
                };
            }
            progress.Report(report);
        }

        // Both files' links expire together: the second one waits and uses the first one's result.
        async Task<DownloadSource?> RefreshAsync(ResolvedFormat format, CancellationToken token)
        {
            if (refreshedAt == DateTime.MinValue && await WaitUntilUsableAsync(format, File.GetLastWriteTimeUtc(infoPath), token))
                return new DownloadSource(format.Url, format.Headers);

            await refreshing.WaitAsync(token);
            try
            {
                var extract = DateTime.UtcNow - refreshedAt > TimeSpan.FromMinutes(1);
                if (extract) onLogLine?.Invoke("[engine] links expired, fetching fresh ones...");
                var source = await RefreshFormatSourceAsync(req, url, infoPath, transcodeArgs, format.FormatId, extract, token);
                if (extract) refreshedAt = DateTime.UtcNow;
                return source;
            }
            finally
            {
                refreshing.Release();
            }
        }
    }

    /// <summary>
    /// YouTube's links answer 403 for the first seconds after the analysis (the time an ad would take). Extracting
    /// the link again takes longer than waiting for them. False = the link really does not work.
    /// </summary>
    private static async Task<bool> WaitUntilUsableAsync(ResolvedFormat format, DateTime analyzedAtUtc, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (now - analyzedAtUtc > TimeSpan.FromMinutes(1)) return false;
        var announced = format.AvailableAtUtc + TimeSpan.FromSeconds(1);
        var deadline = announced > now + TimeSpan.FromSeconds(20) || announced < now + TimeSpan.FromSeconds(2) ? now + TimeSpan.FromSeconds(2) : announced;
        while (true)
        {
            await Task.Delay(400, ct);
            if (await SegmentedDownloader.IsReachableAsync(new DownloadSource(format.Url, format.Headers), ct)) return true;
            if (DateTime.UtcNow >= deadline) return false;
        }
    }

    /// <summary>googlevideo answers 403 when one client opens too many parallel connections.</summary>
    private const int MaxGoogleVideoConnections = 6;

    private static bool IsGoogleVideo(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Host.EndsWith("googlevideo.com", StringComparison.OrdinalIgnoreCase);

    private static bool IsEngineEligible(ResolvedFormat f, out string reason)
    {
        if (f.Protocol is not ("https" or "http")) { reason = $"{f.Protocol} stream (fragments)"; return false; }
        if (f.HasFragments) { reason = "fragmented"; return false; }
        if (f.NeedsCookies) { reason = "needs site cookies"; return false; }
        if (string.IsNullOrWhiteSpace(f.Url)) { reason = "no direct URL"; return false; }
        reason = "";
        return true;
    }

    /// <summary>
    /// Asks yt-dlp which formats it would download for this request and under which file names
    /// (<c>-j</c> on the cached info JSON: no network, ~0.6s). Merged downloads store each format as
    /// <c>&lt;name&gt;.f&lt;id&gt;.&lt;ext&gt;</c> before merging, exactly like yt-dlp itself.
    /// </summary>
    private async Task<ResolvedDownload> ResolveDownloadAsync(
        DownloadRequest req, string url, string infoPath, string transcodeArgs, CancellationToken ct)
    {
        var work = Path.GetDirectoryName(infoPath)!;
        var args = "-j --no-warnings " + BuildDownloadArgs(
            req, $"--load-info-json \"{InfoFileName}\"", CookiesArg(req.CookiesPath, url), plan: null, transcodeArgs, engine: null, Extras.All);
        var (stdout, stderr, exitCode) = await RunProcessAsync(args, ct, workingDirectory: work);
        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            throw new YtDlpException(stderr);

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        var finalPath = Path.Combine(work, GetString(root, "filename") ?? GetString(root, "_filename")
            ?? throw new InvalidOperationException("yt-dlp did not report a file name."));

        var formats = new List<ResolvedFormat>();
        if (root.TryGetProperty("requested_formats", out var requested) && requested.ValueKind == JsonValueKind.Array)
        {
            // Same rule as yt-dlp: strip the merged extension, then ".f<id>.<format ext>".
            var stem = Path.Combine(Path.GetDirectoryName(finalPath) ?? "", Path.GetFileNameWithoutExtension(finalPath));
            foreach (var f in requested.EnumerateArray())
            {
                var id = GetString(f, "format_id") ?? "";
                var ext = GetString(f, "ext") ?? "bin";
                formats.Add(ToResolved(f, $"{stem}.f{id}.{ext}"));
            }
            return new ResolvedDownload(finalPath, true, formats);
        }

        formats.Add(ToResolved(root, finalPath));
        return new ResolvedDownload(finalPath, false, formats);
    }

    private static Dictionary<string, string> ReadHeaders(JsonElement f)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (f.TryGetProperty("http_headers", out var h) && h.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in h.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.String) headers[p.Name] = p.Value.GetString() ?? "";
            }
        }
        return headers;
    }

    private static ResolvedFormat ToResolved(JsonElement f, string target)
    {
        // Exact size only: filesize_approx is not good enough to tell a complete file from a truncated one.
        long size = 0;
        if (f.TryGetProperty("filesize", out var fs) && fs.ValueKind == JsonValueKind.Number) size = (long)fs.GetDouble();

        return new ResolvedFormat(
            GetString(f, "format_id") ?? "",
            GetString(f, "url") ?? "",
            GetString(f, "protocol") ?? "",
            ReadHeaders(f),
            size,
            f.TryGetProperty("fragments", out var frags) && frags.ValueKind == JsonValueKind.Array,
            !string.IsNullOrWhiteSpace(GetString(f, "cookies")),
            target,
            f.TryGetProperty("available_at", out var at) && at.ValueKind == JsonValueKind.Number
                ? DateTime.UnixEpoch.AddSeconds(at.GetDouble()) : DateTime.MinValue);
    }

    /// <summary>
    /// Returns the format's URL from the info JSON, after extracting the link again and refreshing that file when
    /// <paramref name="extract"/> is set (signed URLs expired).
    /// </summary>
    private async Task<DownloadSource?> RefreshFormatSourceAsync(
        DownloadRequest req, string url, string infoPath, string transcodeArgs, string formatId, bool extract, CancellationToken ct)
    {
        try
        {
            if (extract) await WriteInfoAsync(infoPath, await DumpSingleVideoAsync(req.Url, req.CookiesPath, ct), ct);
            using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(infoPath, ct));
            var resolved = PlanLocally(doc.RootElement, req, Path.GetDirectoryName(infoPath)!)
                ?? await ResolveDownloadAsync(req, url, infoPath, transcodeArgs, ct);
            var match = resolved.Formats.FirstOrDefault(f => f.FormatId == formatId);
            return match is null ? null : new DownloadSource(match.Url, match.Headers);
        }
        catch (Exception ex) when (ex is InvalidOperationException && !ErrorMessages.IsRetryable(ex))
        {
            return null;
        }
    }

    private static string FormatEngineStatus(long downloaded, long total, SegmentedProgress p)
    {
        var sb = new StringBuilder();
        sb.Append(SegmentedDownloader.FormatBytes(downloaded));
        if (total > 0) sb.Append(" / ").Append(SegmentedDownloader.FormatBytes(total));
        if (p.BytesPerSecond > 0) sb.Append(" · ").Append(SegmentedDownloader.FormatBytes(p.BytesPerSecond)).Append("/s");
        if (p.ActiveConnections > 0)
            sb.Append(" · ").Append(p.ActiveConnections).Append(p.ActiveConnections == 1 ? " connection" : " connections");
        if (p.Eta is { } eta) sb.Append(" · ETA ").Append(eta.TotalHours >= 1 ? eta.ToString(@"h\:mm\:ss") : eta.ToString(@"m\:ss"));
        return sb.ToString();
    }

    private static readonly System.Text.RegularExpressions.Regex YtDlpProgressRegex = new(
        @"\[download\]\s+[\d.]+% of\s+~?\s*(?<size>[\d.]+\s*\w+)(?:\s+at\s+(?<speed>[\d.]+\s*\w+/s))?(?:\s+ETA\s+(?<eta>[\d:]+))?(?:\s+\(frag (?<frag>\d+)/(?<frags>\d+)\))?",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>"[download]  45.3% of ~12.34MiB at 2.50MiB/s ETA 00:05 (frag 3/120)" → "12.34 MiB · 2.50 MiB/s · ETA 00:05 · 3/120".</summary>
    private static string FriendlyProgressText(string line, double percent)
    {
        var m = YtDlpProgressRegex.Match(line);
        if (!m.Success) return line.Trim();

        // "100% of X" without a speed is yt-dlp confirming a file that is already complete
        // (fetched by the engine): the next step is post-processing.
        if (percent >= 100 && !m.Groups["speed"].Success)
            return LocalizationService.Get("Downloads.Phase.Processing");

        static string Unit(string s) => System.Text.RegularExpressions.Regex.Replace(s.Trim(), @"(?<=\d)(?=[A-Za-z])", " ");
        var parts = new List<string> { Unit(m.Groups["size"].Value) };
        if (m.Groups["speed"].Success) parts.Add(Unit(m.Groups["speed"].Value));
        if (m.Groups["eta"].Success) parts.Add("ETA " + m.Groups["eta"].Value);
        if (m.Groups["frag"].Success) parts.Add($"{m.Groups["frag"].Value}/{m.Groups["frags"].Value}");
        return $"{percent:0.#}% · " + string.Join(" · ", parts);
    }

    /// <summary>Readable text for a yt-dlp post-processor line, or null for any other line.</summary>
    private static string? PhaseText(string line)
    {
        var m = System.Text.RegularExpressions.Regex.Match(line, @"^\[(\w+)\]");
        if (!m.Success) return null;
        var key = m.Groups[1].Value switch
        {
            "Merger" => "Merging",
            "Metadata" => "Metadata",
            "ThumbnailsConvertor" or "EmbedThumbnail" => "Thumbnail",
            "ExtractAudio" => "Audio",
            "VideoConvertor" or "VideoRemuxer" => "Video",
            "EmbedSubtitle" or "SubtitlesConvertor" => "Subtitles",
            var t when t.StartsWith("Fixup", StringComparison.Ordinal) => "Fixup",
            _ => null,
        };
        return key is null ? null : LocalizationService.Get("Downloads.Phase." + key);
    }

    private static string? GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
