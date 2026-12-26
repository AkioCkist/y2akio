using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using y2akio.Models;

namespace y2akio.Services;

/// <summary>
/// Turns the downloaded tracks into the final file with a single ffmpeg run: merge or convert, metadata,
/// chapters and cover at once. yt-dlp does the same in four to six runs, each reading and writing the whole file and
/// each paying ffmpeg's start-up. Requests that need more than that (subtitles, a forced codec) and any failure go to yt-dlp.
/// </summary>
public partial class YtDlpService
{
    /// <summary>ffmpeg output options for a request this path can finish, or null.</summary>
    private static (string Extension, string Codec, bool Cover)? OnePassOutput(DownloadRequest req, JsonElement info, ResolvedDownload plan, JsonElement[] tracks)
    {
        if (WantsSubtitles(req)) return null;
        if (info.TryGetProperty("stretched_ratio", out var ratio) && ratio.ValueKind == JsonValueKind.Number && ratio.GetDouble() is not (1 or 0)) return null;

        if (req.Kind == MediaKind.Video)
        {
            if (req.VideoCodec != "auto") return null;
            return req.ContainerFormat switch
            {
                "mp4" => ("mp4", "-c copy -movflags +faststart", true),
                "mkv" => ("mkv", "-c copy", true),
                "webm" when tracks.All(t => GetString(t, "ext") == "webm") => ("webm", "-c copy", false),
                _ => null,
            };
        }

        var kbps = req.AudioBitrateKbps;
        var source = GetString(tracks[^1], "acodec") ?? "";
        return req.AudioFormat switch
        {
            "mp3" => ("mp3", (kbps is null && source == "mp3" ? "-c:a copy" : "-c:a libmp3lame " + (kbps is null ? "-q:a 0" : $"-b:a {kbps}k")) + " -id3v2_version 3 -write_id3v1 1", true),
            "m4a" when kbps is null && source.StartsWith("mp4a", StringComparison.Ordinal) => ("m4a", "-c:a copy -movflags +faststart", true),
            "m4a" when kbps is not null => ("m4a", $"-c:a aac -b:a {kbps}k -movflags +faststart", true),
            "alac" => ("m4a", "-c:a alac -movflags +faststart", true),
            "flac" => ("flac", "-c:a flac", true),
            "wav" => ("wav", "-c:a pcm_s16le", false),
            "wma" => ("wma", $"-c:a wmav2 -b:a {Math.Clamp(kbps ?? 320, 64, 320)}k", false),
            // Ogg files take a cover only in a form ffmpeg cannot write.
            "opus" when kbps is null && source == "opus" && req.ThumbnailMode != "embed" => ("opus", "-c:a copy", false),
            _ => null,
        };
    }

    /// <summary>Runs the single pass. Returns null (and leaves the tracks alone) when yt-dlp has to finish the job instead.</summary>
    private async Task<FinishedMedia?> FinishInOnePassAsync(
        DownloadRequest req, JsonElement info, ResolvedDownload plan, string? cover,
        IProgress<DownloadProgress> progress, Action<string>? onLogLine, CancellationToken ct)
    {
        var byId = info.GetProperty("formats").EnumerateArray().ToLookup(f => GetString(f, "format_id"));
        var tracks = plan.Formats.Select(f => byId[f.FormatId].First()).ToArray();
        if (OnePassOutput(req, info, plan, tracks) is not { } output) return null;
        if (!output.Cover) cover = null;

        var work = Path.GetDirectoryName(plan.FinalPath)!;
        var target = Path.Combine(work, "done." + output.Extension);
        var args = new StringBuilder("-hide_banner -loglevel error -nostdin -y -progress pipe:1 ");
        foreach (var f in plan.Formats) args.Append($"-i \"{f.TargetPath}\" ");
        var inputs = plan.Formats.Count;

        // Only the first picture and sound of each file, as yt-dlp maps them.
        var maps = req.Kind == MediaKind.Audio ? "-map 0:a:0 " : inputs == 1 ? "-map 0:v:0 -map 0:a? " : "-map 0:v:0 -map 1:a:0 ";
        var codecs = output.Codec + " ";
        if (cover is not null && output.Extension == "mkv")
        {
            // Matroska keeps covers as attached files, under this name.
            var type = Path.GetExtension(cover)[1..];
            codecs += $"-attach \"{cover}\" -metadata:s:t mimetype=image/{(type == "jpg" ? "jpeg" : type)} -metadata:s:t filename=cover.{type} ";
        }
        else if (cover is not null)
        {
            args.Append($"-i \"{cover}\" ");
            maps += $"-map {inputs++}:v:0 ";
            var index = req.Kind == MediaKind.Audio ? 0 : 1; // the cover is the first / second picture stream
            codecs += $"-c:v:{index} copy -disposition:v:{index} attached_pic "
                + $"-metadata:s:v:{index} title=\"Album cover\" -metadata:s:v:{index} comment=\"Cover (front)\" ";
        }
        if (req.EmbedMetadata)
        {
            var metadata = Path.Combine(work, "metadata.txt"); // a file: descriptions exceed what a command line can hold
            await File.WriteAllTextAsync(metadata, BuildMetadata(info), new UTF8Encoding(false), ct);
            args.Append($"-f ffmetadata -i \"{metadata}\" ");
            maps += $"-map_metadata {inputs} -map_chapters {inputs} ";
        }

        var encodes = req.Kind == MediaKind.Audio && !output.Codec.Contains("copy", StringComparison.Ordinal);
        var phase = LocalizationService.Get("Downloads.Phase." + (encodes ? "Audio" : "Merging"));
        var seconds = info.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() : 0;
        progress.Report(new DownloadProgress { Percent = 99.9, StatusText = phase });
        onLogLine?.Invoke($"[ffmpeg] {(encodes ? "converting" : "assembling")} → {output.Extension}{(cover is null ? "" : " + cover")}{(req.EmbedMetadata ? " + metadata" : "")}");

        var (_, stderr, exitCode) = await RunAsync(FfmpegExecutable() ?? "ffmpeg.exe", args.Append(maps).Append(codecs).Append($"\"{target}\"").ToString(), ct, line =>
        {
            if (encodes && seconds > 0 && line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(12), out var us))
                progress.Report(new DownloadProgress { Percent = 99.9, StatusText = $"{phase} {Math.Clamp(us / 1e4 / seconds, 0, 100):0}%" });
        });
        if (exitCode != 0 || !File.Exists(target))
        {
            onLogLine?.Invoke($"[ffmpeg] could not finish in one pass ({Net.NetworkErrors.MainLine(stderr, 200)}); yt-dlp takes over.");
            try { File.Delete(target); } catch { /* deleted with the folder */ }
            return null;
        }
        return new FinishedMedia(target, GetString(info, "id") ?? "", GetString(info, "title") ?? "",
            GetString(info, "uploader") is { Length: > 0 } uploader ? uploader : GetString(info, "channel") ?? "");
    }

    /// <summary>The same tags yt-dlp's <c>--embed-metadata</c> writes, plus chapters, in ffmpeg's metadata file format.</summary>
    private static string BuildMetadata(JsonElement info)
    {
        var sb = new StringBuilder(";FFMETADATA1\n");
        void Add(string tag, params string[] fields)
        {
            foreach (var field in fields)
            {
                if (Text(info, field) is not { Length: > 0 } value) continue;
                sb.Append(tag).Append('=').Append(Escape(value)).Append('\n');
                return;
            }
        }

        Add("title", "track", "title");
        Add("date", "upload_date");
        Add("description", "description");
        Add("synopsis", "description");
        Add("purl", "webpage_url");
        Add("comment", "webpage_url");
        Add("track", "track_number");
        Add("artist", "artist", "artists", "creator", "creators", "uploader", "uploader_id");
        Add("composer", "composer", "composers");
        Add("genre", "genre", "genres", "categories", "tags");
        Add("album", "album", "series");
        Add("album_artist", "album_artist", "album_artists");
        Add("disc", "disc_number");
        Add("show", "series");
        Add("season_number", "season_number");
        Add("episode_id", "episode", "episode_id");
        Add("episode_sort", "episode_number");

        if (info.TryGetProperty("chapters", out var chapters) && chapters.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in chapters.EnumerateArray())
            {
                if (!c.TryGetProperty("start_time", out var start) || !c.TryGetProperty("end_time", out var end)
                    || start.ValueKind != JsonValueKind.Number || end.ValueKind != JsonValueKind.Number) continue;
                sb.Append(CultureInfo.InvariantCulture, $"[CHAPTER]\nTIMEBASE=1/1000\nSTART={start.GetDouble() * 1000:0}\nEND={end.GetDouble() * 1000:0}\ntitle={Escape(GetString(c, "title") ?? "")}\n");
            }
        }
        return sb.ToString();

        static string? Text(JsonElement el, string name) => !el.TryGetProperty(name, out var v) ? null : v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            JsonValueKind.Array => string.Join(", ", v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString())),
            _ => null,
        };

        static string Escape(string value)
        {
            var escaped = new StringBuilder(value.Length + 16);
            foreach (var ch in value.Replace("\r\n", "\n").Replace("\0", ""))
            {
                if (ch is '=' or ';' or '#' or '\\' or '\n') escaped.Append('\\');
                escaped.Append(ch);
            }
            return escaped.ToString();
        }
    }
}
