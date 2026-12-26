using System.Diagnostics;
using System.Text.Json.Nodes;
using y2akio.Models;
using y2akio.Services;
using y2akio.Services.Net;

namespace y2akio.Tests;

/// <summary>Small real media files, made once with the bundled ffmpeg, on a local server.</summary>
public sealed class MediaFixture : IAsyncLifetime
{
    public static bool Available => TestEnvironment.BinFolder is not null;
    public static string Tool(params string[] path) => Path.Combine(path.Prepend(TestEnvironment.BinFolder!).ToArray());
    public static string FfmpegFolder => Tool("ffmpeg-9.0.1-full_build", "bin");

    public TempFolder Folder { get; } = new();
    public TestFileServer Server { get; } = new(new byte[] { 1 });

    /// <summary>Limits how many yt-dlp / ffmpeg runs the tests start at once.</summary>
    public SemaphoreSlim Slots { get; } = new(Math.Clamp(Environment.ProcessorCount / 2, 2, 6));

    public static YtDlpService Service => new(Tool("yt-dlp", "yt-dlp.exe"), FfmpegFolder, Tool("deno", "deno.exe"));

    public async Task InitializeAsync()
    {
        if (!Available) return;
        const string video = "-f lavfi -i testsrc2=size=640x360:rate=25:duration=2";
        const string audio = "-f lavfi -i sine=frequency=440:duration=2";
        await RunAsync($"{video} {audio} " +
            "-map 0 -c:v libx264 -preset ultrafast -pix_fmt yuv420p v.mp4 -map 1 -c:a aac a.m4a " +
            "-map 0 -c:v libvpx-vp9 -deadline realtime -cpu-used 8 v.webm -map 1 -c:a libopus a.webm " +
            "-map 0 -map 1 -c:v libx264 -preset ultrafast -pix_fmt yuv420p -c:a aac av.mp4 -map 0 -frames:v 1 t.jpg -map 0 -frames:v 1 -c:v libwebp w.webp");
        File.WriteAllText(Folder.File("s.srt"), "1\n00:00:00,000 --> 00:00:01,500\nXin chào\n");
        foreach (var file in Directory.GetFiles(Folder.Path)) Server.Files["/" + Path.GetFileName(file)] = File.ReadAllBytes(file);
        foreach (var (name, type) in new[] { ("av.mp4", "video/mp4"), ("t.jpg", "image/jpeg"), ("w.webp", "image/webp") }) Server.ContentTypes["/" + name] = type;
    }

    public Task DisposeAsync() { Server.Dispose(); Folder.Dispose(); return Task.CompletedTask; }

    private Task<string> RunAsync(string arguments) => ExecAsync(Path.Combine(FfmpegFolder, "ffmpeg.exe"), "-hide_banner -y " + arguments, Folder.Path);

    public static async Task<string> ExecAsync(string exe, string arguments, string folder = "", Action<ProcessStartInfo>? configure = null)
    {
        var info = new ProcessStartInfo(exe, arguments)
        {
            WorkingDirectory = folder, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        configure?.Invoke(info);
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return await stdout + stderr;
    }

    /// <summary>What ffmpeg says about a file ("Stream #0:0: Video: h264 ...").</summary>
    public static Task<string> InspectAsync(string file) => ExecAsync(Path.Combine(FfmpegFolder, "ffmpeg.exe"), $"-hide_banner -i \"{file}\"");
}

/// <summary>The complete download path (analysis JSON → engine → yt-dlp → ffmpeg → saved file) with the bundled tools.</summary>
public class DownloadTests : IClassFixture<MediaFixture>, IDisposable
{
    private readonly MediaFixture _media;
    private readonly TempFolder _out = new();

    public DownloadTests(MediaFixture media) => _media = media;
    public void Dispose() => _out.Dispose();

    private string Url(string file) => _media.Server.BaseUrl + file;

    private JsonObject Format(string id, string file, string? video, string? audio) => new()
    {
        ["format_id"] = id, ["url"] = Url(file), ["ext"] = Path.GetExtension(file)[1..], ["protocol"] = "http",
        ["vcodec"] = video ?? "none", ["acodec"] = audio ?? "none", ["height"] = video is null ? null : 360, ["width"] = video is null ? null : 640,
        ["filesize"] = _media.Server.Files["/" + file].Length, ["tbr"] = video is null ? 100 : 900,
    };

    /// <param name="processed">False = without the mark of a finished yt-dlp analysis: yt-dlp then chooses the formats and finishes the file.</param>
    private string Info(string source, string title = "Clip", string subtitle = "s.srt", bool processed = true) => new JsonObject
    {
        ["format_id"] = processed ? "x" : null, ["id"] = "abc123", ["title"] = title, ["uploader"] = "Someone", ["duration"] = 2, ["extractor"] = "generic", ["extractor_key"] = "Generic",
        ["webpage_url"] = Url("av.mp4"), ["original_url"] = Url("av.mp4"),
        ["thumbnails"] = new JsonArray(new JsonObject { ["url"] = Url("t.jpg"), ["id"] = "0" }),
        ["subtitles"] = new JsonObject
        {
            ["vi"] = new JsonArray(new JsonObject { ["ext"] = "srt", ["url"] = Url("s.srt") }),
            ["xx"] = new JsonArray(new JsonObject { ["ext"] = "srt", ["url"] = Url(subtitle) }),
        },
        ["formats"] = source switch
        {
            "webm" => new JsonArray(Format("a", "a.webm", null, "opus"), Format("v", "v.webm", "vp9", null)),
            "single" => new JsonArray(Format("av", "av.mp4", "avc1", "mp4a")),
            "videoonly" => new JsonArray(Format("v", "v.mp4", "avc1", null)),
            _ => new JsonArray(Format("a", "a.m4a", null, "mp4a"), Format("v", "v.mp4", "avc1", null)),
        },
    }.ToJsonString();

    private DownloadRequest Request(string info, string folder, MediaKind kind = MediaKind.Video, string container = "mp4", string codec = "auto",
        string audio = "mp3", string thumbnail = "embed", bool subs = false, bool embedSubs = true) => new()
    {
        Url = Url("av.mp4"), SaveFolder = folder, Kind = kind, ContainerFormat = container, VideoCodec = codec, AudioFormat = audio,
        ThumbnailMode = thumbnail, InfoJson = info, InfoJsonAnalyzedAtUtc = DateTime.UtcNow,
        SubtitlesEnabled = subs, SubtitleManual = subs, SubtitleLangCode = "all", EmbedSubtitles = embedSubs,
    };

    private async Task<string> DownloadAsync(DownloadRequest request, List<string>? log = null, CancellationToken ct = default, bool engine = true)
    {
        await _media.Slots.WaitAsync(ct);
        try
        {
            return await MediaFixture.Service.DownloadAsync(request, new Progress<DownloadProgress>(), ct,
                line => { if (log is not null) lock (log) log.Add(line); }, new DownloadEngineOptions { Enabled = engine, MaxConnections = 4 });
        }
        finally
        {
            _media.Slots.Release();
        }
    }

    /// <summary>Nothing but the expected files may be left in the save folder, hidden ones included.</summary>
    private static void AssertOnly(string folder, params string[] names) =>
        Assert.Equal(names.Order(), new DirectoryInfo(folder).GetFileSystemInfos().Select(f => f.Name).Order());

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Every_container_works_with_every_kind_of_source(bool onePass)
    {
        if (!MediaFixture.Available) return;
        await Task.WhenAll(
            from source in new[] { "mp4", "webm", "single", "videoonly" }
            from container in new[] { "mp4", "mkv", "webm" }
            select CheckAsync(source, container));

        async Task CheckAsync(string source, string container)
        {
            var folder = _out.File($"{source}-{container}");
            var log = new List<string>();
            var saved = await DownloadAsync(Request(Info(source, processed: onePass), folder, container: container), log);
            var streams = await MediaFixture.InspectAsync(saved);
            Assert.True(streams.Contains("Video:") && (source == "videoonly" || streams.Contains("Audio:")), $"{source}→{container}: {streams}\n{string.Join('\n', log)}");
            if (container != "webm") Assert.Equal("." + container, Path.GetExtension(saved)); // H.264 does not fit in WebM: mkv instead
            AssertOnly(folder, Path.GetFileName(saved));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Every_audio_format_works(bool onePass)
    {
        if (!MediaFixture.Available) return;
        await Task.WhenAll(new[] { "mp3", "m4a", "aac", "flac", "opus", "vorbis", "wav", "alac", "wma" }.Select(async format =>
        {
            var folder = _out.File(format);
            var saved = await DownloadAsync(Request(Info("mp4", processed: onePass), folder, MediaKind.Audio, audio: format));
            var expected = format switch { "vorbis" => ".ogg", "alac" => ".m4a", "aac" => null, _ => "." + format };
            if (expected is not null) Assert.Equal(expected, Path.GetExtension(saved));
            Assert.Contains("Audio: " + (format switch { "m4a" => "aac", "wma" => "wmav2", "wav" => "pcm", _ => format }), await MediaFixture.InspectAsync(saved));
            AssertOnly(folder, Path.GetFileName(saved));
        }));
    }

    [Fact]
    public async Task Usual_downloads_are_finished_in_one_pass_with_cover_tags_and_chapters()
    {
        if (!MediaFixture.Available) return;
        var info = JsonNode.Parse(Info("mp4", "Tên; có = ký # tự \\ lạ"))!.AsObject();
        info["description"] = "dòng 1\ndòng 2 = \"x\"";
        info["chapters"] = new JsonArray(
            new JsonObject { ["start_time"] = 0, ["end_time"] = 1.0, ["title"] = "Mở đầu" }, new JsonObject { ["start_time"] = 1.0, ["end_time"] = 2, ["title"] = "Kết" });
        // The first candidates do not exist, as with YouTube's maxresdefault.
        info["thumbnails"] = new JsonArray(new JsonObject { ["url"] = Url("t.jpg") }, new JsonObject { ["url"] = Url("none1.jpg") }, new JsonObject { ["url"] = Url("none2.webp") });
        _media.Server.Faults = r => r.PathAndQuery.Contains("none") ? new Fault(Status: 404) : null;

        await Task.WhenAll(new[] { ("mp4", MediaKind.Video), ("mkv", MediaKind.Video), ("mp3", MediaKind.Audio), ("m4a", MediaKind.Audio), ("flac", MediaKind.Audio) }.Select(async x =>
        {
            var (format, kind) = x;
            var log = new List<string>();
            var saved = await DownloadAsync(Request(info.ToJsonString(), _out.File(format), kind, container: format, audio: format), log);
            Assert.DoesNotContain(log, l => l.Contains("yt-dlp takes over"));
            Assert.DoesNotContain(log, l => l.StartsWith("[download]") || l.StartsWith("[info]")); // yt-dlp never ran
            var found = await MediaFixture.InspectAsync(saved);
            Assert.Contains("Tên; có = ký # tự \\ lạ", found);
            Assert.Contains("attached pic", found);
            Assert.Contains("dòng 2 = \"x\"", found);
            if (format is "mp4" or "mkv") Assert.Contains("Mở đầu", found);
        }));
    }

    [Fact]
    public async Task WebP_covers_and_separately_saved_thumbnails_work_in_one_pass()
    {
        if (!MediaFixture.Available) return;
        JsonObject InfoWith(string source, string image)
        {
            var info = JsonNode.Parse(Info(source))!.AsObject();
            info["thumbnails"] = new JsonArray(new JsonObject { ["url"] = Url(image) });
            return info;
        }
        async Task CheckAsync(string name, DownloadRequest request, bool cover, params string[] files)
        {
            var log = new List<string>();
            var saved = await DownloadAsync(request, log);
            Assert.DoesNotContain(log, l => l.StartsWith("[download]") || l.StartsWith("[info]")); // yt-dlp never ran
            Assert.Equal(cover, (await MediaFixture.InspectAsync(saved)).Contains("attached pic"));
            AssertOnly(_out.File(name), files);
        }
        var webp = InfoWith("mp4", "w.webp").ToJsonString();
        await Task.WhenAll(
            CheckAsync("mkv", Request(webp, _out.File("mkv"), container: "mkv"), true, "Clip.mkv"),
            CheckAsync("mp4", Request(webp, _out.File("mp4")), true, "Clip.mp4"),
            CheckAsync("mp3", Request(webp, _out.File("mp3"), MediaKind.Audio), true, "Clip.mp3"),
            CheckAsync("wav", Request(webp, _out.File("wav"), MediaKind.Audio, audio: "wav", thumbnail: "save"), false, "Clip.wav", "Clip.webp"),
            CheckAsync("webm", Request(InfoWith("webm", "t.jpg").ToJsonString(), _out.File("webm"), container: "webm", thumbnail: "save"), false, "Clip.webm", "Clip.jpg"));
    }

    [Fact]
    public async Task Links_that_only_work_a_moment_after_the_analysis_are_waited_for()
    {
        if (!MediaFixture.Available) return;
        var start = DateTime.UtcNow;
        _media.Server.Faults = r => r.PathAndQuery.EndsWith(".mp4") && DateTime.UtcNow - start < TimeSpan.FromSeconds(1.5) ? new Fault(Status: 403) : null;
        var log = new List<string>();
        var saved = await DownloadAsync(Request(Info("mp4"), _out.Path), log);
        Assert.Contains("Video:", await MediaFixture.InspectAsync(saved));
        Assert.DoesNotContain(log, l => l.Contains("fetching fresh ones") || l.Contains("takes over"));
    }

    [Theory]
    [InlineData(null, "v1080", "a2")]
    [InlineData(720, "v720b", "a2")]  // the later of two 720p formats
    [InlineData(500, "v360", "a2")]   // nothing at 500p: next lower
    [InlineData(144, "v360", "a2")]   // nothing that low: the lowest there is
    public async Task The_app_picks_the_same_formats_as_yt_dlp(int? height, string video, string audio)
    {
        if (!MediaFixture.Available) return;
        JsonObject V(string id, int h, double tbr) { var f = Format(id, "v.mp4", "avc1", null); f["height"] = h; f["width"] = h * 16 / 9; f["tbr"] = tbr; return f; }
        JsonObject A(string id, double tbr) { var f = Format(id, "a.m4a", null, "mp4a"); f["tbr"] = tbr; f["abr"] = tbr; return f; }
        var drm = V("drm", 2160, 9000); drm["has_drm"] = true;
        var info = JsonNode.Parse(Info("mp4"))!.AsObject();
        info["formats"] = new JsonArray(A("a1", 48), A("a2", 128), Format("both", "av.mp4", "avc1", "mp4a"), V("v360", 360, 500), V("v720a", 720, 1000), V("v720b", 720, 1500), V("v1080", 1080, 3000), drm);

        var sorted = JsonNode.Parse(await YtDlpJsonAsync(info, ""))!.AsObject(); // as an analysis returns it
        var request = Request(sorted.ToJsonString(), _out.Path);
        var picked = await YtDlpJsonAsync(sorted, $"-f \"bestvideo+bestaudio/best\" {(height is null ? "" : $"-S height:{height}")}");
        Assert.Equal($"{video}+{audio}", JsonNode.Parse(picked)!["format_id"]!.GetValue<string>());

        var log = new List<string>();
        await DownloadAsync(new DownloadRequest
        {
            Url = request.Url, Kind = MediaKind.Video, SaveFolder = _out.Path, TargetHeight = height, InfoJson = request.InfoJson, InfoJsonAnalyzedAtUtc = DateTime.UtcNow,
        }, log);
        Assert.Contains(log, l => l.Contains($"[engine] format {video}:"));
        Assert.Contains(log, l => l.Contains($"[engine] format {audio}:"));
    }

    private async Task<string> YtDlpJsonAsync(JsonObject info, string arguments)
    {
        var file = _out.File(Guid.NewGuid().ToString("N"));
        File.WriteAllText(file, info.ToJsonString());
        var output = await MediaFixture.ExecAsync(MediaFixture.Tool("yt-dlp", "yt-dlp.exe"), $"-j --no-warnings {arguments} --load-info-json \"{file}\"");
        File.Delete(file);
        return output;
    }

    [Fact]
    public async Task Forced_codecs_are_really_used()
    {
        if (!MediaFixture.Available) return;
        await Task.WhenAll(new[] { "h264", "hevc", "av1", "vp9", "mpeg4" }.Select(async codec =>
        {
            // From WebM for H.264, or nothing would prove that a conversion happened.
            var saved = await DownloadAsync(Request(Info(codec == "h264" ? "webm" : "mp4"), _out.File(codec), codec: codec));
            Assert.Equal(".mp4", Path.GetExtension(saved));
            Assert.Contains("Video: " + codec, await MediaFixture.InspectAsync(saved));
        }));
    }

    [Fact]
    public async Task Subtitles_are_embedded_or_saved_and_a_missing_language_is_skipped()
    {
        if (!MediaFixture.Available) return;
        _media.Server.Faults = r => r.PathAndQuery.Contains("missing") ? new Fault(Status: 404) : null;
        var info = Info("mp4", subtitle: "missing.srt");
        await Task.WhenAll(
            Task.Run(async () =>
            {
                var saved = await DownloadAsync(Request(info, _out.File("embed"), subs: true));
                Assert.Contains("Subtitle:", await MediaFixture.InspectAsync(saved));
                AssertOnly(_out.File("embed"), "Clip.mp4");
            }),
            Task.Run(async () =>
            {
                await DownloadAsync(Request(info, _out.File("separate"), subs: true, embedSubs: false, thumbnail: "save"));
                AssertOnly(_out.File("separate"), "Clip.mp4", "Clip.vi.srt", "Clip.jpg");
            }),
            Task.Run(async () =>
            {
                var saved = await DownloadAsync(Request(Info("webm"), _out.File("webm"), container: "webm", subs: true));
                Assert.Equal(".webm", Path.GetExtension(saved));
                Assert.Contains("Subtitle:", await MediaFixture.InspectAsync(saved));
            }));
    }

    [Fact]
    public async Task Difficult_titles_are_saved_and_found()
    {
        if (!MediaFixture.Available) return;
        var titles = new[] { "What? 1/2: \"yes\" | <no> *", "Đường về nhà 🍬 100% %(id)s", new string('d', 400) + " 🍬", "CON", "...", "-rf --exec calc" };
        await Task.WhenAll(titles.Select(async (title, i) =>
        {
            var folder = _out.File("title" + i);
            var saved = await DownloadAsync(Request(Info("single", title), folder));
            Assert.True(File.Exists(saved), saved);
            Assert.True(saved.Length < 260);
            AssertOnly(folder, Path.GetFileName(saved));
        }));
    }

    [Fact]
    public async Task Existing_files_are_never_touched()
    {
        if (!MediaFixture.Available) return;
        File.WriteAllText(_out.File("Clip.mp4"), "my own file");
        File.WriteAllText(_out.File("Clip.jpg"), "my own picture");
        var info = Info("mp4");
        var saved = await Task.WhenAll( // the same title four times at once, as a playlist can have
            DownloadAsync(Request(info, _out.Path)), DownloadAsync(Request(info, _out.Path)),
            DownloadAsync(Request(info, _out.Path, MediaKind.Audio)), DownloadAsync(Request(info, _out.Path, MediaKind.Audio, audio: "m4a")));
        Assert.Equal(4, saved.Distinct().Count());
        Assert.Equal("my own file", File.ReadAllText(_out.File("Clip.mp4")));
        Assert.Equal("my own picture", File.ReadAllText(_out.File("Clip.jpg")));
        AssertOnly(_out.Path, "Clip.mp4", "Clip.jpg", "Clip (2).mp4", "Clip (3).mp4", "Clip.mp3", "Clip.m4a");
    }

    [Fact]
    public async Task Works_without_the_engine_and_without_an_analysis()
    {
        if (!MediaFixture.Available) return;
        var request = Request("", _out.Path);
        Assert.True(File.Exists(await DownloadAsync(request, engine: false)));
    }

    [Fact]
    public async Task Expired_links_are_extracted_again()
    {
        if (!MediaFixture.Available) return;
        var info = Info("mp4").Replace("v.mp4\"", "v.mp4?expired\"").Replace("a.m4a\"", "a.m4a?expired\"");
        _media.Server.Faults = r => r.PathAndQuery.Contains("expired") ? new Fault(Status: 403) : null;
        var log = new List<string>();
        var saved = await DownloadAsync(Request(info, _out.Path), log); // the page itself (av.mp4) still answers
        Assert.True(File.Exists(saved), string.Join('\n', log));
    }

    [Fact]
    public async Task Cancelled_download_resumes_and_then_leaves_nothing_behind()
    {
        if (!MediaFixture.Available) return;
        using var server = new TestFileServer(new byte[] { 1 }) { Faults = _ => new Fault(DelayPerChunkMs: 20) };
        var big = _media.Server.Files["/av.mp4"].Concat(new byte[6_000_000]).ToArray(); // padding after the last box is ignored
        server.Files["/big.mp4"] = big;
        server.ContentTypes["/big.mp4"] = "video/mp4";
        var info = Info("single").Replace(Url("av.mp4"), server.BaseUrl + "big.mp4")
            .Replace($"\"filesize\":{_media.Server.Files["/av.mp4"].Length}", $"\"filesize\":{big.Length}");
        var request = Request(info, _out.Path, thumbnail: "none");

        using var cts = new CancellationTokenSource();
        var running = DownloadAsync(request, ct: cts.Token);
        while (server.BytesServed < 2_000_000 && !running.IsCompleted) await Task.Delay(20);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.True(Directory.Exists(YtDlpService.WorkFolderOf(request)));

        server.Faults = null;
        server.ResetCounters();
        var saved = await DownloadAsync(request);
        Assert.True(server.BytesServed < big.Length, $"{server.BytesServed} of {big.Length} fetched again");
        AssertOnly(_out.Path, Path.GetFileName(saved));
    }

    [Fact]
    public async Task Unusable_folder_is_reported_as_such()
    {
        if (!MediaFixture.Available) return;
        File.WriteAllText(_out.File("file"), "");
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => DownloadAsync(Request(Info("single"), _out.File("file"))));
        Assert.IsAssignableFrom<IOException>(ex);
    }

    [Fact]
    public async Task Direct_link_is_analyzed_and_downloaded()
    {
        if (!MediaFixture.Available) return;
        var result = await MediaFixture.Service.AnalyzeAsync(Url("av.mp4"));
        Assert.False(result.IsPlaylist);
        Assert.NotEmpty(result.Video!.Formats);
    }

    [Fact]
    public async Task Missing_tool_and_dead_link_are_explained()
    {
        var noTool = await Assert.ThrowsAnyAsync<Exception>(() => new YtDlpService("no-such-yt-dlp.exe").AnalyzeVideoAsync(Url("av.mp4")));
        Assert.Equal(FailureKind.ToolMissing, NetworkErrors.Classify(noTool));
        if (!MediaFixture.Available) return;
        _media.Server.Faults = r => r.PathAndQuery.Contains("gone") ? new Fault(Status: 404) : null;
        var dead = await Assert.ThrowsAsync<YtDlpException>(() => MediaFixture.Service.AnalyzeVideoAsync(Url("gone.mp4")));
        Assert.Equal(FailureKind.NotFound, NetworkErrors.Classify(dead));
    }

    [Fact]
    public async Task Yt_dlp_reaches_a_site_windows_cannot_resolve()
    {
        if (!MediaFixture.Available) return;
        var dns = new ResilientDns((_, _) => throw new System.Net.Sockets.SocketException(11001), (_, _) => Task.FromResult(new[] { System.Net.IPAddress.Loopback }));
        using var server = new RawServer((_, _) => "HTTP/1.1 200 OK\r\nContent-Type: video/mp4\r\nContent-Length: 1000\r\nConnection: close\r\n\r\n" + new string('x', 1000));
        using var proxy = new LocalTunnelProxy(dns);
        var url = $"http://blocked.y2akio-example.com:{server.Port}/clip.mp4";
        var exe = MediaFixture.Tool("yt-dlp", "yt-dlp.exe");
        var without = MediaFixture.ExecAsync(exe, $"-J --retries 0 --extractor-retries 0 {url}");
        var with = MediaFixture.ExecAsync(exe, $"-J {url}", configure: i => i.Environment["HTTP_PROXY"] = proxy.Url);
        Assert.Equal(FailureKind.Dns, NetworkErrors.Classify(await without));
        Assert.Contains("\"title\": \"clip\"", await with);
    }
}
