using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using y2akio.Helpers;
using y2akio.Models;
using y2akio.Services.Downloads;
using y2akio.Services.Net;

namespace y2akio.Services;

/// <summary>
/// Downloads: command construction, progress reporting, fallbacks and publishing the result.
/// <para>
/// Every download works in its own hidden folder inside the save folder, on fixed short file names
/// (<c>media.*</c>). Only the finished file is moved out, under its real name. So a download can never
/// overwrite, reuse or clean up a file that is not its own, titles cannot break the tools (length, emoji,
/// quotes), and cancelling means deleting one folder.
/// </para>
/// </summary>
public partial class YtDlpService
{
    /// <summary>Base name of every file in the working folder.</summary>
    private const string WorkName = "media";
    private const string InfoFileName = "info.json";
    private const string DonePrefix = "Y2ADONE:";
    private const int DownloadNetworkRetries = 3;

    /// <summary>Cached info JSON older than this is not reused (YouTube's signed URLs live ~6h).</summary>
    private static readonly TimeSpan InfoJsonMaxAge = TimeSpan.FromHours(3);

    [GeneratedRegex(@"\[download\]\s+([\d.]+)%")]
    private static partial Regex PercentRegex();

    /// <summary>Where a request keeps its partial files. The same request resumes from the same folder.</summary>
    public static string WorkFolderOf(DownloadRequest req) => Path.Combine(req.SaveFolder, ".y2akio-" + req.WorkId);

    /// <summary>Deletes a request's partial files (cancelled / removed job).</summary>
    public static void DeleteWorkFolder(DownloadRequest req) => DeleteFolder(WorkFolderOf(req));

    /// <summary>What is left out when post-processing fails, so that the media itself is still saved.</summary>
    private enum Extras { All, NoEmbedding, None }

    /// <summary>
    /// Downloads according to the given request and returns the saved file's path. Cancelling keeps the partial
    /// files; the next call with the same request continues from them.
    /// </summary>
    /// <param name="onLogLine">Receives every raw stdout/stderr line (progress, ffmpeg, errors) for a debug log.</param>
    /// <param name="engine">Multi-connection engine settings; null = yt-dlp downloads everything itself.</param>
    public async Task<string> DownloadAsync(
        DownloadRequest req,
        IProgress<DownloadProgress> progress,
        CancellationToken ct = default,
        Action<string>? onLogLine = null,
        DownloadEngineOptions? engine = null)
    {
        var url = NormalizeUrl(req.Url);
        var work = WorkFolderOf(req);
        Directory.CreateDirectory(req.SaveFolder);
        new DirectoryInfo(work).Create();
        try { File.SetAttributes(work, FileAttributes.Directory | FileAttributes.Hidden); } catch { /* cosmetic */ }

        var transcodeArgs = req.Kind == MediaKind.Video && req.VideoCodec != "auto"
            ? await ResolveTranscodeArgsAsync(req.VideoCodec)
            : "";

        // The info JSON lets yt-dlp skip the page/player extraction and JS challenge (~0.6s vs 2-4s before
        // the first byte) and gives the engine its media URLs. Playlist entries and stale analyses have none
        // yet and get one extraction here.
        var infoPath = Path.Combine(work, InfoFileName);
        var hasInfo = await PrepareInfoAsync(req, infoPath, onLogLine, ct);

        // Step 1: the multi-connection engine fetches every plain-HTTP format to the exact file name yt-dlp
        // would use, and one ffmpeg run assembles them. Where that is not possible, yt-dlp finds the files
        // "already downloaded" and does the rest.
        FinishedMedia? done = null;
        ResolvedDownload? plan = null;
        if (hasInfo && engine?.Enabled == true)
        {
            try
            {
                (plan, done) = await FetchWithEngineAsync(req, url, infoPath, transcodeArgs, engine, progress, onLogLine, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            // When the network goes away halfway, the partial file is worth more than a second download from
            // zero by yt-dlp: the error goes to the queue, which continues from it later.
            catch (Exception ex) when (!NetworkErrors.IsDiskFull(ex) && !(ErrorMessages.IsRetryable(ex) && HasPartialData(work)))
            {
                onLogLine?.Invoke($"Multi-connection download stopped ({NetworkErrors.MainLine(ex.Message, 200)}); yt-dlp takes over.");
            }
        }

        // Step 2: yt-dlp downloads what is missing, merges and converts.
        done ??= await RunYtDlpDownloadAsync(req, url, hasInfo ? infoPath : null, plan, transcodeArgs, progress, onLogLine, engine, ct);

        var media = done.Path is { } printed && File.Exists(printed) ? printed : FindMedia(work)
            ?? throw new YtDlpException("ERROR: yt-dlp finished without producing a file.");
        if (req.Kind == MediaKind.Audio && req.AudioFormat == "wma" && Path.GetExtension(media) != ".wma")
            media = await ConvertToWmaAsync(media, req.AudioBitrateKbps, ct);

        var saved = Publish(req, media, done);
        DeleteFolder(work);
        progress.Report(new DownloadProgress { Percent = 100, StatusText = "" });
        return saved;
    }

    /// <summary>Whether the engine left enough in the working folder to be worth resuming.</summary>
    private static bool HasPartialData(string work)
    {
        var suffix = DownloadState.PartPath("");
        return Directory.EnumerateFiles(work, "*" + suffix)
            .Sum(part => DownloadState.TryLoad(part[..^suffix.Length])?.DownloadedBytes ?? 0) > 4 << 20;
    }

    /// <summary>Puts an info JSON into the working folder: this session's analysis, the one a paused run left, or a new extraction.</summary>
    private async Task<bool> PrepareInfoAsync(DownloadRequest req, string infoPath, Action<string>? onLogLine, CancellationToken ct)
    {
        var onDisk = File.Exists(infoPath) ? File.GetLastWriteTimeUtc(infoPath) : DateTime.MinValue;
        if (!string.IsNullOrWhiteSpace(req.InfoJson) && req.InfoJsonAnalyzedAtUtc >= onDisk && DateTime.UtcNow - req.InfoJsonAnalyzedAtUtc < InfoJsonMaxAge)
        {
            await WriteInfoAsync(infoPath, req.InfoJson, ct);
            File.SetLastWriteTimeUtc(infoPath, req.InfoJsonAnalyzedAtUtc);
            return true;
        }
        if (DateTime.UtcNow - onDisk < InfoJsonMaxAge) return true;

        try
        {
            onLogLine?.Invoke("Extracting media links...");
            await WriteInfoAsync(infoPath, await DumpSingleVideoAsync(req.Url, req.CookiesPath, ct), ct);
            return true;
        }
        catch (YtDlpException ex) when (!ErrorMessages.IsRetryable(ex) && NetworkErrors.Classify(ex.Message) is FailureKind.Unknown or FailureKind.Forbidden)
        {
            // Not a clear answer such as "private video": yt-dlp's own download run may still manage.
            onLogLine?.Invoke($"Could not extract media links ({NetworkErrors.MainLine(ex.Message, 200)}); yt-dlp will download instead.");
            try { File.Delete(infoPath); } catch { /* unused */ }
            return false;
        }
    }

    private static Task WriteInfoAsync(string path, string json, CancellationToken ct) =>
        File.WriteAllTextAsync(path, json, new UTF8Encoding(false), ct);

    // ─── yt-dlp run with fallbacks ───────────────────────────────────────────

    /// <summary>The line yt-dlp prints when a file is final (see <see cref="DonePrefix"/>).</summary>
    private sealed record FinishedMedia(string? Path, string Id, string Title, string Uploader);

    private async Task<FinishedMedia> RunYtDlpDownloadAsync(
        DownloadRequest req, string url, string? infoPath, ResolvedDownload? plan, string transcodeArgs,
        IProgress<DownloadProgress> progress, Action<string>? onLogLine, DownloadEngineOptions? engine, CancellationToken ct)
    {
        FinishedMedia? finished = null;
        void OnLine(string line)
        {
            if (line.StartsWith(DonePrefix, StringComparison.Ordinal)) { finished = ParseFinished(line[DonePrefix.Length..]); return; }
            onLogLine?.Invoke(line);

            if (PercentRegex().Match(line) is { Success: true } p
                && double.TryParse(p.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent))
                progress.Report(new DownloadProgress { Percent = percent, StatusText = FriendlyProgressText(line, percent) });
            // Post-processing steps ([Merger], [EmbedThumbnail], ...): a readable phase instead of the raw line.
            else if (PhaseText(line) is { } phase)
                progress.Report(new DownloadProgress { Percent = 100, StatusText = phase });
        }

        // The cached info JSON first, then the same fallback chain as analyze (YouTube Android client /
        // Facebook anonymous-then-cookies).
        var sources = new List<(string Source, string Extra, bool FromInfo)>();
        if (infoPath is not null) sources.Add(($"--load-info-json \"{InfoFileName}\"", CookiesArg(req.CookiesPath, url), true));
        sources.AddRange(AttemptArgs(url, req.CookiesPath).Select(a => ($"\"{url}\"", a, false)));

        var work = WorkFolderOf(req);
        var extras = Extras.All;
        var cpuTranscodeArgs = CodecTranscodeArgs(req.VideoCodec);
        var lastError = "";
        foreach (var (source, extra, fromInfo) in sources)
        {
            var networkRetries = 0;
            while (true)
            {
                finished = null;
                var args = $"--no-quiet --print \"after_move:{DonePrefix}%(.{{filepath,id,title,uploader,channel}})j\" "
                    + BuildDownloadArgs(req, source, extra, fromInfo ? plan : null, transcodeArgs, engine, extras);
                var (_, stderr, exitCode) = await RunProcessAsync(args, ct, OnLine, work);
                if (exitCode == 0) return finished ?? new FinishedMedia(null, "", "", "");
                lastError = stderr;

                if (networkRetries < DownloadNetworkRetries && NetworkErrors.IsTransient(stderr))
                {
                    // yt-dlp resumes its .part file / fragments, so the same run simply goes again.
                    if (NetworkErrors.IsDnsFailure(stderr)) ResilientDns.Shared.MarkSystemUnhealthy();
                    var wait = TimeSpan.FromSeconds(1 << ++networkRetries);
                    onLogLine?.Invoke($"Network error; resuming in {wait.TotalSeconds:0}s (retry {networkRetries}/{DownloadNetworkRetries})...");
                    await Task.Delay(wait, ct);
                }
                else if (IsPostProcessingError(stderr) && transcodeArgs.Length > 0 && transcodeArgs != cpuTranscodeArgs)
                {
                    onLogLine?.Invoke("The graphics card could not convert this video; converting on the CPU...");
                    transcodeArgs = cpuTranscodeArgs;
                }
                else if (extras != Extras.None && IsPostProcessingError(stderr))
                {
                    // The media is on disk; only a finishing step failed (a cover the container cannot hold,
                    // odd subtitles, ...). Better the video without its cover than no video.
                    extras++;
                    onLogLine?.Invoke(extras == Extras.NoEmbedding
                        ? "A finishing step failed; saving without embedded thumbnail and subtitles..."
                        : "A finishing step failed again; saving the media as it is...");
                }
                else
                {
                    break;
                }
            }

            // Expired links, a 403 from the CDN, ... : a fresh extraction usually fixes it.
            if (fromInfo) onLogLine?.Invoke("Cached analysis could not be used; extracting the link again...");
            else if (!IsRetryable(url, lastError)) break;
        }
        throw new YtDlpException(lastError);
    }

    private static bool IsPostProcessingError(string stderr) =>
        stderr.Contains("ERROR: Postprocessing:", StringComparison.Ordinal)
        || stderr.Contains("ERROR: Conversion failed", StringComparison.Ordinal)
        || stderr.Contains("ERROR: Preprocessing:", StringComparison.Ordinal);

    private static FinishedMedia? ParseFinished(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return new FinishedMedia(
                GetString(root, "filepath"), GetString(root, "id") ?? "", GetString(root, "title") ?? "",
                GetString(root, "uploader") is { Length: > 0 } uploader ? uploader : GetString(root, "channel") ?? "");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Builds the full yt-dlp command line for a download request. Runs in the working folder, so file names are relative.</summary>
    /// <param name="source">The quoted URL, or a <c>--load-info-json "path"</c> argument.</param>
    /// <param name="attemptArgs">This attempt's cookies / extractor-args from <see cref="AttemptArgs"/>.</param>
    /// <param name="plan">Formats that are already chosen; null = yt-dlp chooses.</param>
    /// <param name="transcodeArgs">ffmpeg encoder flags for a forced codec (from <see cref="ResolveTranscodeArgsAsync"/>).</param>
    private string BuildDownloadArgs(DownloadRequest req, string source, string attemptArgs, ResolvedDownload? plan, string transcodeArgs,
        DownloadEngineOptions? engine, Extras extras)
    {
        var args = new StringBuilder();
        args.Append("--newline --progress-delta 0.3 --no-playlist "); // one progress line per update, a few per second
        // HLS / DASH fragments (Facebook, X, TikTok, livestreams...) download several at a time instead
        // of one by one — as many as the engine's connection setting. Plain HTTP formats are unaffected.
        args.Append($"--concurrent-fragments {Math.Clamp(engine?.MaxConnections ?? 4, 1, 16)} ");
        // Ride out flaky networks: per-request and per-fragment retries with exponential backoff, and
        // a socket timeout so a stalled connection is retried instead of hanging forever.
        args.Append("--retries 10 --fragment-retries 20 --retry-sleep http:exp=1:30 --retry-sleep fragment:exp=1:30 --socket-timeout 20 ");
        if (engine?.CurrentRateLimitBytes() is long limit and > 0)
            args.Append($"--limit-rate {Math.Max(1, limit / 1024)}K ");
        args.Append(FfmpegLocationArg());
        args.Append(JsRuntimeArg());
        args.Append(ImpersonateArg(req.Url));
        args.Append(attemptArgs);
        args.Append($"-o \"{WorkName}.%(ext)s\" ");
        args.Append($"-f \"{FormatSelector(req, plan)}\" ");
        AppendFormatArgs(args, req, transcodeArgs, extras);

        if (req.EmbedMetadata && extras != Extras.None) args.Append("--embed-metadata ");
        if (req.ThumbnailMode == "embed" && extras == Extras.All && CanHoldThumbnail(req)) args.Append("--embed-thumbnail ");
        else if (req.ThumbnailMode == "save") args.Append("--write-thumbnail ");

        if (WantsSubtitles(req))
        {
            if (req.SubtitleManual) args.Append("--write-subs ");
            if (req.SubtitleAuto) args.Append("--write-auto-subs ");
            // A live chat replay counts as a "subtitle" and can be larger than the video.
            args.Append($"--sub-langs \"{req.SubtitleLangCode},-live_chat\" ");
            // WebM can only carry WebVTT.
            if (extras != Extras.None) args.Append($"--convert-subs {(req.EmbedSubtitles && req.ContainerFormat == "webm" ? "vtt" : req.SubtitleFormat)} ");
            if (req.EmbedSubtitles && extras == Extras.All) args.Append("--embed-subs --compat-options no-keep-subs "); // no copy next to the video
            // One missing or rate-limited language must not fail the video. A failed video still exits non-zero.
            args.Append("--ignore-errors ");
        }

        return args.Append(source).ToString();
    }

    private static void AppendFormatArgs(StringBuilder args, DownloadRequest req, string transcodeArgs, Extras extras)
    {
        if (req.Kind == MediaKind.Audio)
        {
            // yt-dlp cannot write WMA: it extracts losslessly and ConvertToWmaAsync does the rest.
            args.Append($"-x --audio-format {(req.AudioFormat == "wma" ? "flac" : req.AudioFormat)} ");
            args.Append(req.AudioBitrateKbps is int kbps && req.AudioFormat != "wma"
                ? $"--audio-quality {kbps}k "
                : "--audio-quality 0 "); // 0 = best (lossless formats ignore this anyway)
            // Without this yt-dlp writes a lossy AAC file: it names the ALAC encoder only when no quality is set.
            if (req.AudioFormat == "alac") args.Append("--postprocessor-args \"ExtractAudio+ffmpeg_o:-acodec alac\" ");
            return;
        }

        // A preference, not a filter: the best up to this height, else the closest above it.
        if (req.TargetHeight is int height) args.Append($"-S \"height:{height}\" ");

        if (req.VideoCodec != "auto")
        {
            // Force transcode: everything goes through mkv first (--recode-video mp4 SKIPS a file that
            // already is mp4), then becomes the chosen codec in MP4, whatever the source was.
            args.Append("--merge-output-format mkv --use-postprocessor \"FFmpegVideoRemuxer:preferedformat=mkv\" --recode-video mp4 ");
            args.Append($"--postprocessor-args \"VideoConvertor:{transcodeArgs} -c:a aac -c:s mov_text\" ");
            return;
        }
        args.Append((extras == Extras.None ? "mkv" : req.ContainerFormat) switch
        {
            // mkv takes any codec: the way out when the wanted container refuses this combination.
            "webm" => "--merge-output-format webm/mkv ",
            "mkv" => "--merge-output-format mkv --remux-video mkv ",
            _ => "--merge-output-format mp4 ",
        });
    }

    private static bool WantsSubtitles(DownloadRequest req) =>
        req.Kind == MediaKind.Video && req.SubtitlesEnabled && (req.SubtitleManual || req.SubtitleAuto);

    /// <summary>yt-dlp fails the whole download when asked to put a cover into a container that has no place for one.</summary>
    private static bool CanHoldThumbnail(DownloadRequest req) => req.Kind == MediaKind.Audio
        ? req.AudioFormat is not ("wav" or "wma")
        : req.VideoCodec != "auto" || req.ContainerFormat != "webm";

    /// <summary>
    /// True when a YouTube failure looks like the web-client bot-check (worth retrying via the
    /// Android client) rather than a definitive problem (private/region-locked video, bad ID, ...).
    /// </summary>
    private static bool IsYoutubeClientRetryable(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return false;
        string[] markers =
        {
            "This video is not available", "Video unavailable", "needs to be reloaded", "Requested format is not available",
            "Sign in to confirm", "HTTP Error 403", "No video formats found", "Only images are available",
        };
        return markers.Any(m => error.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// ffmpeg encoder + quality flags for a forced codec transcode. AV1 uses SVT-AV1
    /// (<c>libsvtav1</c>) rather than the reference libaom encoder — libaom is several times slower
    /// for the same quality, far too slow for an interactive download. VP9 needs <c>-b:v 0</c> so
    /// the CRF actually governs bitrate. MPEG-4 uses the part-2 quality scale (<c>-q:v</c>, lower = better).
    /// </summary>
    private static string CodecTranscodeArgs(string codec) => codec switch
    {
        "h264" => "-c:v libx264 -preset medium -crf 18 -pix_fmt yuv420p", // 10-bit H.264 plays almost nowhere
        "hevc" => "-c:v libx265 -preset medium -crf 23",
        "av1" => "-c:v libsvtav1 -preset 6 -crf 30",
        "vp9" => "-c:v libvpx-vp9 -crf 31 -b:v 0 -row-mt 1",
        "mpeg4" => "-c:v mpeg4 -q:v 3",
        _ => "",
    };

    private async Task<string> ConvertToWmaAsync(string source, int? kbps, CancellationToken ct)
    {
        var target = Path.ChangeExtension(source, ".wma");
        var (_, stderr, exitCode) = await RunAsync(
            FfmpegExecutable() ?? "ffmpeg.exe",
            $"-hide_banner -loglevel error -y -i \"{source}\" -map 0:a:0 -map_metadata 0 -c:a wmav2 -b:a {Math.Clamp(kbps ?? 320, 64, 320)}k \"{target}\"", ct);
        if (exitCode != 0) throw new YtDlpException("ERROR: Conversion to WMA failed: " + stderr);
        return target;
    }

    // ─── Publishing ──────────────────────────────────────────────────────────

    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase) { ".srt", ".vtt", ".ass", ".ssa", ".lrc", ".ttml", ".json3", ".srv3" };
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".webp" };

    /// <summary>The result when yt-dlp's own report is missing: the largest finished media file of this run.</summary>
    private static string? FindMedia(string work) =>
        new DirectoryInfo(work).EnumerateFiles(WorkName + ".*")
            .Where(f => !SubtitleExtensions.Contains(f.Extension) && !ImageExtensions.Contains(f.Extension)
                        && f.Extension is not (".part" or ".ytdl" or ".json" or ".tmp" or ".y2apart")
                        && !Regex.IsMatch(f.Name, @"^media\.(f[^.]+|temp)\."))
            .OrderByDescending(f => f.Length)
            .FirstOrDefault()?.FullName;

    /// <summary>
    /// Moves the finished file, plus separately saved subtitles / thumbnail, into the save folder under the
    /// title-based name. An existing file is never replaced: the new one becomes "name (2).mp4".
    /// </summary>
    private static string Publish(DownloadRequest req, string media, FinishedMedia info)
    {
        var name = FileNames.Sanitize(BuildFileName(req, info), FileNames.MaxStemLength(req.SaveFolder));
        var work = Path.GetDirectoryName(media)!;
        var saved = FileNames.MoveToFree(media, Path.Combine(req.SaveFolder, name + Path.GetExtension(media)));

        // Subtitles that could not be embedded are still what the user asked for, so they stay next to the video.
        var keepImage = req.ThumbnailMode == "save";
        var savedStem = Path.GetFileNameWithoutExtension(saved);
        foreach (var file in Directory.EnumerateFiles(work, WorkName + ".*").ToList())
        {
            var ext = Path.GetExtension(file);
            var wanted = SubtitleExtensions.Contains(ext) ? WantsSubtitles(req) : keepImage && ImageExtensions.Contains(ext);
            if (!wanted) continue;
            // "media.en.srt" → "<title>.en.srt"
            try { FileNames.MoveToFree(file, Path.Combine(req.SaveFolder, savedStem + Path.GetFileName(file)[WorkName.Length..])); }
            catch (IOException) { /* the video itself is saved */ }
        }
        return saved;
    }

    private static string BuildFileName(DownloadRequest req, FinishedMedia info)
    {
        var title = info.Title.Length > 0 ? info.Title : info.Id;
        // Facebook / Instagram titles are often generic ("Facebook", "Video by …"): the id tells the files apart.
        if ((IsFacebookUrl(req.Url) || IsInstagramUrl(req.Url)) && info.Id.Length > 0) title = $"{title} [{info.Id}]";

        var parts = new List<string>();
        // RequestedAt, not "now": a paused and resumed job keeps its name.
        if (req.PrefixDateTime) parts.Add(req.RequestedAt.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture));
        if (req.PrefixChannel && info.Uploader.Length > 0) parts.Add(info.Uploader);
        if (req.IncludeTitle || parts.Count == 0) parts.Add(title);
        return string.Join(" - ", parts);
    }

    private static void DeleteFolder(string folder)
    {
        for (var attempt = 0; attempt < 5 && Directory.Exists(folder); attempt++)
        {
            try { Directory.Delete(folder, recursive: true); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(100 << attempt); } // scanner / indexer still reading
        }
    }

    private string FfmpegLocationArg() =>
        string.IsNullOrWhiteSpace(_ffmpegDirectory) ? "" : $"--ffmpeg-location \"{_ffmpegDirectory}\" ";

    /// <summary>
    /// Points yt-dlp at the bundled deno for YouTube's JS challenges. Without a JS runtime yt-dlp
    /// falls back to degraded clients (missing formats, more bot checks, slower analyze), and it
    /// only auto-detects deno on PATH — so a clean machine would silently run without one.
    /// </summary>
    private string JsRuntimeArg() =>
        string.IsNullOrWhiteSpace(_denoPath) ? "" : $"--js-runtimes \"deno:{_denoPath}\" ";
}
