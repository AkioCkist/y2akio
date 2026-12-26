using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using y2akio.Models;
using y2akio.Services.Net;

namespace y2akio.Services;

/// <summary>
/// Reads the format choice and the thumbnail straight from the analysis JSON. Asking yt-dlp costs about a
/// second per start, and it tries YouTube's possible thumbnail addresses one after another (seven misses take six
/// seconds); here they are asked all at once while the video downloads.
/// </summary>
public partial class YtDlpService
{
    /// <summary>Format ids that mean nothing else in yt-dlp's selector language ("mp4" and "best" do).</summary>
    [GeneratedRegex(@"^(?!(?:all|mergeall|(?:best|worst|b|w)(?:video|audio|v|a)?(?:\.\d+)?|mp4|flv|webm|3gp|m4a|mp3|ogg|opus|aac|flac|wav|mka|weba|alac|aiff|vorbis|mhtml)$)[A-Za-z0-9_.-]+$")]
    private static partial Regex PlainFormatIdRegex();

    /// <summary>
    /// The formats yt-dlp would pick for the request's selector (see <see cref="FormatSelector"/>), or null when
    /// that is not beyond doubt: then yt-dlp itself is asked. yt-dlp lists formats worst to best, so "best" is the last match.
    /// </summary>
    private static ResolvedDownload? PlanLocally(JsonElement info, DownloadRequest req, string work)
    {
        // "format_id" on the video itself: yt-dlp has processed, and so sorted, the list.
        if (GetString(info, "format_id") is null || !HasFormats(info)) return null;
        var formats = info.GetProperty("formats").EnumerateArray().Where(f => !IsDrm(f)).ToList();

        var tracks = PickTracks(formats, req);
        if (tracks is null || tracks.Any(t => !PlainFormatIdRegex().IsMatch(GetString(t, "format_id") ?? ""))) return null;

        // The names yt-dlp gives the files, so it finds them when it has to finish the job.
        if (tracks.Length == 1)
        {
            var single = Path.Combine(work, $"{WorkName}.{GetString(tracks[0], "ext") ?? "bin"}");
            return new ResolvedDownload(single, false, new[] { ToResolved(tracks[0], single) });
        }
        var merged = Path.Combine(work, $"{WorkName}.{(req.VideoCodec == "auto" ? req.ContainerFormat : "mkv")}");
        return new ResolvedDownload(merged, true, tracks
            .Select(t => ToResolved(t, Path.Combine(work, $"{WorkName}.f{GetString(t, "format_id")}.{GetString(t, "ext") ?? "bin"}")))
            .ToList());
    }

    private static JsonElement[]? PickTracks(List<JsonElement> formats, DownloadRequest req)
    {
        static bool None(JsonElement f, string codec) => GetString(f, codec) == "none";
        var videoOnly = formats.Where(f => None(f, "acodec") && !None(f, "vcodec")).ToList();
        var audioOnly = formats.Where(f => None(f, "vcodec") && !None(f, "acodec")).ToList();
        var complete = formats.Where(f => !None(f, "vcodec") && !None(f, "acodec")).ToList();

        if (req.Kind == MediaKind.Audio)
        {
            if (WantsNativeAac(req) && audioOnly.Where(IsAac).ToList() is { Count: > 0 } aac) return new[] { aac[^1] };
            return audioOnly.Count > 0 ? new[] { audioOnly[^1] } : complete.Count > 0 ? new[] { complete[^1] } : null;
        }

        if (req.TargetHeight is int target)
        {
            // An extractor's own preference outranks the height in yt-dlp's sorting.
            if (formats.Any(f => f.TryGetProperty("preference", out var p) && p.ValueKind == JsonValueKind.Number)) return null;
            videoOnly = ClosestHeight(videoOnly, target);
            complete = ClosestHeight(complete, target);
        }

        if (req.VideoCodec == "auto" && req.ContainerFormat == "webm")
        {
            static bool Webm(JsonElement f) => GetString(f, "ext") == "webm";
            if (req.TargetHeight is not null) return null; // the closest height among the WebM ones: leave that to yt-dlp
            if (videoOnly.Where(Webm).ToList() is { Count: > 0 } v && audioOnly.Where(Webm).ToList() is { Count: > 0 } a) return new[] { v[^1], a[^1] };
            if (complete.Any(Webm)) return null;
        }

        if (videoOnly.Count > 0 && audioOnly.Count > 0) return new[] { videoOnly[^1], audioOnly[^1] };
        return complete.Count > 0 ? new[] { complete[^1] } : null;
    }

    /// <summary>The formats of the best height up to <paramref name="target"/>, else of the lowest one above it (yt-dlp's <c>-S height:N</c>).</summary>
    private static List<JsonElement> ClosestHeight(List<JsonElement> formats, int target)
    {
        static double Height(JsonElement f) => f.TryGetProperty("height", out var h) && h.ValueKind == JsonValueKind.Number ? h.GetDouble() : 0;
        var heights = formats.Select(Height).Where(h => h > 0).ToList();
        if (heights.Count == 0) return formats;
        var best = heights.Any(h => h <= target) ? heights.Where(h => h <= target).Max() : heights.Min();
        return formats.Where(f => Height(f) == best).ToList();
    }

    private static bool IsDrm(JsonElement f) =>
        f.TryGetProperty("has_drm", out var drm) && drm.ValueKind is not (JsonValueKind.False or JsonValueKind.Null);

    private static bool IsAac(JsonElement f) => GetString(f, "acodec")?.StartsWith("mp4a", StringComparison.Ordinal) == true;

    /// <summary>For M4A / AAC at best quality the site's own AAC track is copied as it is, not re-encoded from another codec.</summary>
    private static bool WantsNativeAac(DownloadRequest req) =>
        req.Kind == MediaKind.Audio && req.AudioFormat is "m4a" or "aac" && req.AudioBitrateKbps is null;

    /// <summary>yt-dlp's <c>-f</c> for the request. <paramref name="plan"/> pins what is already chosen (and maybe downloaded).</summary>
    private static string FormatSelector(DownloadRequest req, ResolvedDownload? plan)
    {
        string wanted;
        if (req.Kind == MediaKind.Audio)
            wanted = (WantsNativeAac(req) ? "bestaudio[acodec^=mp4a]/" : "") + "bestaudio/best";
        else
            // Video-only and unlabeled sources come last instead of failing with "Requested format is not available".
            wanted = (req.VideoCodec == "auto" && req.ContainerFormat == "webm" ? "bv[ext=webm]+ba[ext=webm]/b[ext=webm]/" : "")
                + "bestvideo+bestaudio/best/bv*+ba/b*";
        return plan is null ? wanted : string.Join('+', plan.Formats.Select(f => f.FormatId)) + "/" + wanted;
    }

    // ─── Thumbnail ───────────────────────────────────────────────────────────

    private const int ThumbnailCandidates = 8;
    private static readonly HttpRetryPolicy ThumbnailPolicy = new() { Attempts = 2, HeaderTimeout = TimeSpan.FromSeconds(6) };

    /// <summary>
    /// Saves the best thumbnail that exists into the working folder under the name yt-dlp uses. Returns null when
    /// there is none. Never throws, except on cancellation.
    /// </summary>
    private static async Task<(string Path, string Url)?> FetchThumbnailAsync(JsonElement info, string work, CancellationToken ct)
    {
        var urls = new List<string>();
        var headers = new Dictionary<string, IReadOnlyDictionary<string, string>>();
        if (info.TryGetProperty("thumbnails", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in list.EnumerateArray().Reverse()) // listed worst to best
            {
                var address = GetString(t, "url") ?? "";
                urls.Add(address);
                headers[address] = ReadHeaders(t); // some sites want a Referer
            }
        }
        if (GetString(info, "thumbnail") is { } main) urls.Insert(Math.Min(urls.Count, ThumbnailCandidates - 1), main);
        urls = urls.Where(u => u.StartsWith("http", StringComparison.OrdinalIgnoreCase)).Distinct().Take(ThumbnailCandidates).ToList();

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var requests = urls.Select(url => TryGetImageAsync(url, headers.GetValueOrDefault(url), stop.Token)).ToList();
        try
        {
            for (var i = 0; i < requests.Count; i++)
            {
                if (await requests[i].WaitAsync(ct) is not { } image) continue;
                var path = Path.Combine(work, $"{WorkName}.{image.Extension}");
                await File.WriteAllBytesAsync(path, image.Bytes, ct);
                return (path, urls[i]);
            }
        }
        catch (IOException) { /* a video without cover is still a video */ }
        finally
        {
            stop.Cancel();
        }
        return null;
    }

    /// <summary>The thumbnail as JPEG or PNG, the only kinds every container and player takes. Null = no cover.</summary>
    private async Task<string?> PrepareCoverAsync(Task<(string Path, string Url)?> thumbnail, string work, CancellationToken ct)
    {
        if (await thumbnail is not { } image) return null;
        if (!image.Path.EndsWith(".webp", StringComparison.Ordinal)) return image.Path;
        var cover = Path.Combine(work, "cover.jpg");
        var (_, _, exitCode) = await RunAsync(FfmpegExecutable() ?? "ffmpeg.exe",
            $"-hide_banner -loglevel error -nostdin -y -i \"{image.Path}\" -frames:v 1 -q:v 2 -pix_fmt yuvj420p \"{cover}\"", ct);
        return exitCode == 0 && File.Exists(cover) ? cover : null;
    }

    private static async Task<(byte[] Bytes, string Extension)?> TryGetImageAsync(string url, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        try
        {
            var result = await MediaGalleryService.SendAsync(() =>
            {
                var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, url);
                foreach (var (name, value) in headers ?? new Dictionary<string, string>()) request.Headers.TryAddWithoutValidation(name, value);
                return request;
            }, ct, ThumbnailPolicy);
            if (!result.IsSuccess || result.Body.Length < 12) return null;
            var b = result.Body;
            var extension = b[0] == 0xFF && b[1] == 0xD8 ? "jpg"
                : b[0] == 0x89 && b[1] == 'P' ? "png"
                : b[0] == 'R' && b[8] == 'W' && b[9] == 'E' ? "webp"
                : null; // AVIF, SVG, an error page...
            return extension is null ? null : (b, extension);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Leaves only the thumbnail that was found in the info JSON, so yt-dlp does not try the others again.</summary>
    private static async Task KeepOnlyThumbnailAsync(string infoPath, string url, CancellationToken ct)
    {
        try
        {
            var info = JsonNode.Parse(await File.ReadAllTextAsync(infoPath, ct))!.AsObject();
            info["thumbnail"] = url;
            info["thumbnails"] = new JsonArray(new JsonObject { ["id"] = "0", ["url"] = url });
            var written = File.GetLastWriteTimeUtc(infoPath);
            await WriteInfoAsync(infoPath, info.ToJsonString(), ct);
            File.SetLastWriteTimeUtc(infoPath, written); // its age decides whether the media links are still good
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException) { /* only slower */ }
    }
}
