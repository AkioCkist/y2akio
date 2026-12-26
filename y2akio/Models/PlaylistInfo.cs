using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace y2akio.Models;

/// <summary>ComboBox item for a subtitle language: display name + language code to pass to yt-dlp.</summary>
public record SubtitleLanguage(string Code, string Name)
{
    public override string ToString() => Name;
}

/// <summary>Checklist item for auto-generated subtitle languages: tick to select, plus the code for yt-dlp.</summary>
public class SubtitleSelection : INotifyPropertyChanged
{
    public string Code { get; }
    public string Name { get; }
    public string Display => $"{Name} ({Code})";

    public SubtitleSelection(string code, string name, bool selected = true)
    {
        Code = code;
        Name = name;
        _selected = selected;
    }

    private bool _selected;
    public bool Selected
    {
        get => _selected;
        set { if (_selected == value) return; _selected = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Result of analyzing a link: either a single video or a playlist.</summary>
public class AnalyzeResult
{
    public bool IsPlaylist { get; init; }
    public PlaylistInfo? Playlist { get; init; }
    public VideoInfo? Video { get; init; }
}

/// <summary>
/// A parsed playlist, produced from a `--flat-playlist --dump-single-json` run.
/// Entries carry only basic metadata — per-video formats are fetched lazily
/// (see <see cref="YtDlpService.AnalyzeVideoAsync"/>) when a track is clicked.
/// </summary>
public class PlaylistInfo
{
    public string Title { get; init; } = "";
    public string Uploader { get; init; } = "";
    public int Count { get; init; }
    public string OriginalUrl { get; init; } = "";
    public List<PlaylistEntry> Entries { get; init; } = new();

    public static PlaylistInfo FromFlatJson(JsonElement root, string originalUrl)
    {
        string GetStr(string name) =>
            root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

        var entries = new List<PlaylistEntry>();
        if (root.TryGetProperty("entries", out var entriesEl) && entriesEl.ValueKind == JsonValueKind.Array)
        {
            var position = 0;
            foreach (var e in entriesEl.EnumerateArray())
            {
                position++;
                if (e.ValueKind != JsonValueKind.Object) continue; // null = private / deleted video
                var entry = PlaylistEntry.FromFlatJson(e, originalUrl, position);
                if (!string.IsNullOrWhiteSpace(entry.Url)) entries.Add(entry);
            }
        }

        return new PlaylistInfo
        {
            Title = GetStr("title"),
            Uploader = string.IsNullOrEmpty(GetStr("uploader")) ? GetStr("channel") : GetStr("uploader"),
            Count = entries.Count,
            OriginalUrl = originalUrl,
            Entries = entries,
        };
    }
}

/// <summary>One track in a playlist, parsed from flat-playlist mode (no formats yet).</summary>
public class PlaylistEntry : INotifyPropertyChanged
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Url { get; init; } = "";
    public string ThumbnailUrl { get; init; } = "";
    public double DurationSeconds { get; init; }

    /// <summary>
    /// The complete analysis, when the playlist already contained it (an X post with several videos does):
    /// no second extraction is needed. Null for ordinary playlists.
    /// </summary>
    public VideoInfo? AnalyzedVideo { get; init; }

    private bool _selected = true;
    /// <summary>Whether this track should be included in a batch playlist download.</summary>
    public bool Selected
    {
        get => _selected;
        set { if (_selected == value) return; _selected = value; OnPropertyChanged(); }
    }

    public string DurationDisplay
    {
        get
        {
            if (DurationSeconds <= 0) return "—";
            var t = System.TimeSpan.FromSeconds(DurationSeconds);
            return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
        }
    }

    public static PlaylistEntry FromFlatJson(JsonElement el, string playlistUrl, int position = 1)
    {
        string GetStr(string name) =>
            el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

        double duration = el.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number
            ? d.GetDouble()
            : 0;

        var id = GetStr("id");
        // A fully extracted entry's "url" is a signed media file that expires, not a page to come back to.
        var analyzed = el.TryGetProperty("formats", out var formats) && formats.ValueKind == JsonValueKind.Array && formats.GetArrayLength() > 0;
        var url = analyzed ? PageUrl(playlistUrl, GetStr("webpage_url"), position) : GetStr("url");
        if (string.IsNullOrWhiteSpace(url)) url = GetStr("webpage_url");
        if (string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(id))
        {
            // Best-effort reconstruction: YouTube always accepts the watch URL form.
            url = playlistUrl.Contains("youtube.com") || playlistUrl.Contains("youtu.be")
                ? $"https://www.youtube.com/watch?v={id}"
                : $"{playlistUrl}?v={id}";
        }

        var thumb = GetStr("thumbnail");
        if (string.IsNullOrWhiteSpace(thumb)
            && el.TryGetProperty("thumbnails", out var thumbs)
            && thumbs.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in thumbs.EnumerateArray())
            {
                if (t.ValueKind == JsonValueKind.Object
                    && t.TryGetProperty("url", out var tu)
                    && tu.ValueKind == JsonValueKind.String)
                {
                    thumb = tu.GetString() ?? "";
                }
            }
        }

        var title = GetStr("title");
        return new PlaylistEntry
        {
            Id = id,
            Title = string.IsNullOrWhiteSpace(title) ? $"(untitled {id})" : title,
            Url = url,
            ThumbnailUrl = thumb,
            DurationSeconds = duration,
            AnalyzedVideo = analyzed ? VideoInfo.FromJson(el.GetRawText(), url) : null,
        };
    }

    /// <summary>The videos of one X post share the post's address; <c>/video/N</c> tells them apart.</summary>
    private static string PageUrl(string playlistUrl, string webpageUrl, int position) =>
        Services.XPostService.IsPostUrl(playlistUrl)
            ? $"{System.Text.RegularExpressions.Regex.Match(playlistUrl, @"^.*?/status(?:es)?/\d+").Value}/video/{position}"
            : webpageUrl;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
