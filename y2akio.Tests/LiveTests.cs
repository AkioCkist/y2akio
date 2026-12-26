using System.Diagnostics;
using Xunit.Abstractions;
using y2akio.Models;
using y2akio.Services;
using y2akio.Services.Net;

namespace y2akio.Tests;

/// <summary>
/// Real links over the real network. Off unless <c>Y2AKIO_LIVE_URLS</c> holds links (separated by spaces).
/// Each one is analyzed and saved twice: as it is, and pretending that Windows' DNS is broken.
/// </summary>
public class LiveTests
{
    private readonly ITestOutputHelper _output;
    public LiveTests(ITestOutputHelper output) => _output = output;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Links_are_analyzed_and_saved(bool brokenDns)
    {
        var urls = (Environment.GetEnvironmentVariable("Y2AKIO_LIVE_URLS") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (urls.Length == 0 || !MediaFixture.Available) return;
        if (brokenDns) ResilientDns.Shared.MarkSystemUnhealthy();
        _output.WriteLine($"Windows DNS treated as {(ResilientDns.Shared.SystemHealthy ? "working" : "broken")}");

        using var folder = new TempFolder();
        foreach (var url in urls)
        {
            var watch = Stopwatch.StartNew();
            var link = Helpers.LinkInput.Normalize(url)!;
            if (XPostService.IsPostUrl(link) && await new XPostService().FetchPostAsync(link, null) is { } post)
            {
                var analyzed = watch.Elapsed;
                var saved = await MediaGalleryService.SaveAsync(post, post.Items, folder.Path, asZip: false);
                _output.WriteLine($"{link}: {post.Items.Count} items in {analyzed.TotalSeconds:0.0}s, saved {saved.Saved} in {(watch.Elapsed - analyzed).TotalSeconds:0.0}s");
                foreach (var file in new DirectoryInfo(saved.Folder).GetFiles()) _output.WriteLine($"  {file.Name}  {file.Length / 1024} KB");
                Assert.Empty(saved.Failed);
                continue;
            }

            var video = (await MediaFixture.Service.AnalyzeAsync(link)).Video!;
            var analyzedIn = watch.Elapsed;
            var cpu = Process.GetCurrentProcess().TotalProcessorTime;
            var log = new List<string>();
            string At() => $"{(watch.Elapsed - analyzedIn).TotalSeconds,5:0.0}s ";
            var nextSample = TimeSpan.Zero;
            var progress = new y2akio.Services.Downloads.DirectProgress<DownloadProgress>(p =>
            {
                lock (log)
                {
                    if (watch.Elapsed < nextSample) return;
                    nextSample = watch.Elapsed + TimeSpan.FromSeconds(3);
                    log.Add(At() + p.StatusText);
                }
            });
            var path = await MediaFixture.Service.DownloadAsync(new DownloadRequest
            {
                Url = video.OriginalUrl, Kind = MediaKind.Video, SaveFolder = folder.Path, InfoJson = video.InfoJson, InfoJsonAnalyzedAtUtc = video.AnalyzedAtUtc,
            }, progress, onLogLine: l => { lock (log) log.Add(At() + l); }, engine: new DownloadEngineOptions { Enabled = true, MaxConnections = 8 });
            _output.WriteLine($"{link}: \"{video.Title}\" {video.Formats.Count} formats in {analyzedIn.TotalSeconds:0.0}s, saved {new FileInfo(path).Length / 1024} KB in {(watch.Elapsed - analyzedIn).TotalSeconds:0.0}s, {(Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalSeconds:0.0}s of CPU");
            foreach (var line in log) _output.WriteLine("  " + line);
        }
    }
}
