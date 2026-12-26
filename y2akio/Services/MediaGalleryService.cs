using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using y2akio.Helpers;
using y2akio.Models;
using y2akio.Services.Net;

namespace y2akio.Services;

/// <summary>
/// Shared plumbing for gallery posts (TikTok photo posts, Facebook stories): one browser-like HTTP
/// client, media downloads with mirror fallback, and saving picked items as loose files or one zip.
/// </summary>
public static class MediaGalleryService
{
    public const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Safari/537.36";

    // Cookies are off in the handler: each scraper sends its site's cookies as a hand-built Cookie header, so
    // the imported jar never leaks to CDN hosts or other sites.
    // No overall timeout: ResilientHttp limits the wait for headers and for silence, so slow is allowed, stuck is not.
    public static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var handler = ResilientHttp.CreateHandler();
        handler.AutomaticDecompression = DecompressionMethods.All;
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        return client;
    }

    /// <summary>Sends a request through <see cref="Http"/>, retrying network trouble. The request is built anew per attempt.</summary>
    public static Task<HttpResult> SendAsync(Func<HttpRequestMessage> createRequest, CancellationToken ct, HttpRetryPolicy? policy = null) =>
        ResilientHttp.SendAsync(Http, createRequest, ct, policy);

    /// <summary>GETs a page as a browser navigation would, with an optional Cookie header. Returns the body and the final (post-redirect) URL.</summary>
    public static async Task<(string Html, Uri FinalUri)> GetPageAsync(string url, string cookieHeader, CancellationToken ct)
    {
        var result = await SendAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "document");
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "none");
            if (!string.IsNullOrEmpty(cookieHeader)) request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
            return request;
        }, ct);
        return (result.EnsureSuccess().Text, result.FinalUri);
    }

    /// <summary>Downloads the first URL in <paramref name="urls"/> that answers (mirrors / lower qualities as fallbacks).</summary>
    public static async Task<byte[]> DownloadAsync(IEnumerable<string> urls, string? referer, CancellationToken ct = default)
    {
        Exception? last = null;
        foreach (var url in urls)
        {
            try
            {
                var result = await SendAsync(() =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, url);
                    if (referer is not null) request.Headers.Referrer = new Uri(referer);
                    return request;
                }, ct);
                result.EnsureSuccess();
                // A block / login page answered with 200 is not the picture.
                if (result.Body.Length > 0 && !result.ContentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)) return result.Body;
                last = new HttpRequestException($"{new Uri(url).Host} returned a web page instead of the file.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                last = ex;
            }
        }
        throw last ?? new InvalidOperationException("No download URL.");
    }

    /// <summary>
    /// Runs the item's lazy full-size lookup (if it has one) and puts the result in front of its preview
    /// URLs. A failed lookup leaves the preview as the download and is tried again on the next save.
    /// </summary>
    private static async Task EnsureFullUrlsAsync(MediaGalleryItem item, CancellationToken ct = default)
    {
        if (item.ResolveFullUrlsAsync is not { } resolve) return;
        try
        {
            var full = await resolve(ct);
            if (full.Count == 0) return;
            item.Urls.InsertRange(0, full.Where(u => !item.Urls.Contains(u)).ToList());
            item.ResolveFullUrlsAsync = null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { /* keep the preview URL */ }
    }

    /// <summary>Full-size bytes of a photo (resolving lazy photos first), cached on the item so saving after viewing costs nothing.</summary>
    public static async Task<byte[]> GetPhotoBytesAsync(MediaGalleryItem item, string? referer, CancellationToken ct = default)
    {
        await item.FetchGate.WaitAsync(ct);
        try
        {
            if (item.Bytes is { } cached) return cached;
            await EnsureFullUrlsAsync(item, ct);
            var data = await DownloadAsync(item.Urls, referer, ct);
            // Not cached while only the preview was reachable, or a later save would keep the small version.
            if (item.ResolveFullUrlsAsync is null) item.Bytes = data;
            return data;
        }
        finally
        {
            item.FetchGate.Release();
        }
    }

    // ─── Saving ──────────────────────────────────────────────────────────────

    /// <summary>How many photos are fetched ahead of the one being written.</summary>
    private const int PhotoFetches = 6;

    /// <summary>What a save produced. <see cref="Path"/> is the zip, or the first file of the folder.</summary>
    public sealed record SaveResult(string Path, string Folder, int Saved, IReadOnlyList<(MediaGalleryItem Item, Exception Error)> Failed);

    /// <summary>
    /// Saves the items as loose files into <paramref name="saveFolder"/>\author_postId, or as one
    /// author_postId.zip in it. Nothing existing is overwritten. An item that cannot be fetched is skipped and
    /// listed in the result; when none can, its error is thrown.
    /// </summary>
    /// <param name="onProgress">Called with (items done, fraction of the current item) as the save advances.</param>
    public static async Task<SaveResult> SaveAsync(
        MediaGalleryPost post, IReadOnlyList<MediaGalleryItem> items, string saveFolder, bool asZip,
        Downloads.RateLimiter? limiter = null, Action<int, double>? onProgress = null, CancellationToken ct = default)
    {
        var baseName = BaseNameFor(post);
        var folder = asZip ? saveFolder : Path.Combine(saveFolder, baseName);
        Directory.CreateDirectory(folder);

        // The zip is written under a temporary name: a half-finished archive never looks like a finished one.
        var zipTemp = asZip ? Path.Combine(folder, $".{baseName}-{Guid.NewGuid():N}.zip.part") : null;
        var written = new List<string>();
        var failed = new List<(MediaGalleryItem, Exception)>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var gate = new SemaphoreSlim(PhotoFetches);
        // Started in post order, written in post order; only photos, videos stream straight to disk below.
        var photos = items.Where(i => !i.IsVideo).ToDictionary(i => i, i => FetchAheadAsync(i, post.Referer, gate, stop.Token));
        try
        {
            using (var archive = zipTemp is null ? null : ZipFile.Open(zipTemp, ZipArchiveMode.Create))
            {
                for (var n = 0; n < items.Count; n++)
                {
                    ct.ThrowIfCancellationRequested();
                    var item = items[n];
                    onProgress?.Invoke(n, 0);
                    try
                    {
                        var stem = $"{baseName}_{item.Index:D2}";
                        if (item.IsVideo)
                        {
                            var done = n;
                            var temp = Path.Combine(folder, $".{stem}-{Guid.NewGuid():N}.part");
                            try
                            {
                                await DownloadVideoAsync(item, post.Referer, temp, limiter, f => onProgress?.Invoke(done, f), ct);
                                written.Add(archive is null
                                    ? MoveToFreeName(temp, Path.Combine(folder, stem + ".mp4"))
                                    // Already compressed: storing avoids burning CPU for ~0% gain.
                                    : archive.CreateEntryFromFile(temp, stem + ".mp4", CompressionLevel.NoCompression).Name);
                            }
                            finally
                            {
                                TryDelete(temp);
                            }
                        }
                        else
                        {
                            var data = await photos[item];
                            var name = $"{stem}.{item.ExtensionFor(data)}";
                            if (archive is null)
                            {
                                var temp = Path.Combine(folder, $".{stem}-{Guid.NewGuid():N}.part");
                                try
                                {
                                    await File.WriteAllBytesAsync(temp, data, ct);
                                    written.Add(MoveToFreeName(temp, Path.Combine(folder, name)));
                                }
                                finally
                                {
                                    TryDelete(temp);
                                }
                            }
                            else
                            {
                                await using var entry = archive.CreateEntry(name, CompressionLevel.NoCompression).Open();
                                await entry.WriteAsync(data, ct);
                                written.Add(name);
                            }
                        }
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested && !IsStorageFailure(ex))
                    {
                        failed.Add((item, ex));
                    }
                }
            }

            if (written.Count == 0) ExceptionDispatchInfo.Throw(failed[0].Item2);
            onProgress?.Invoke(items.Count, 0);
            var target = zipTemp is null ? written[0] : MoveToFreeName(zipTemp, Path.Combine(folder, baseName + ".zip"));
            return new SaveResult(target, folder, written.Count, failed);
        }
        finally
        {
            stop.Cancel();
            foreach (var task in photos.Values) _ = task.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            try { await Task.WhenAll(photos.Values); } catch { /* reported per item */ }
            if (zipTemp is not null) TryDelete(zipTemp);
        }
    }

    private static async Task<byte[]> FetchAheadAsync(MediaGalleryItem item, string? referer, SemaphoreSlim gate, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return await GetPhotoBytesAsync(item, referer, ct); }
        finally { gate.Release(); }
    }

    /// <summary>Downloads a video item through the multi-connection engine, trying its mirrors / lower qualities in order.</summary>
    private static async Task DownloadVideoAsync(
        MediaGalleryItem item, string? referer, string target, Downloads.RateLimiter? limiter, Action<double> onFraction, CancellationToken ct)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["User-Agent"] = UserAgent };
        if (referer is not null) headers["Referer"] = referer;
        var downloader = new Downloads.SegmentedDownloader(new Downloads.SegmentedDownloadOptions
        {
            MaxConnections = AppSettingsService.Instance.ConnectionsPerFile,
            MaxRetries = 6,
            RateLimiters = limiter is null ? Array.Empty<Downloads.RateLimiter>() : new[] { limiter },
        });
        var progress = new Downloads.DirectProgress<Downloads.SegmentedProgress>(p => onFraction(p.Percent / 100));

        Exception? last = null;
        foreach (var url in item.Urls)
        {
            try
            {
                await Task.Run(() => downloader.DownloadAsync(new Downloads.DownloadSource(url, headers), target, progress, ct: ct), ct);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (!IsStorageFailure(ex))
            {
                last = ex; // next mirror / quality
            }
            finally
            {
                Downloads.DownloadState.Delete(target);
            }
        }
        throw last ?? new InvalidOperationException("No download URL.");
    }

    /// <summary>The disk is full or the folder is not writable: every further item would fail the same way.</summary>
    private static bool IsStorageFailure(Exception ex) =>
        NetworkErrors.IsDiskFull(ex) || ex is UnauthorizedAccessException or DirectoryNotFoundException;

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best-effort */ }
    }

    /// <summary>"author_postId" — used for the per-post subfolder and the zip name.</summary>
    public static string BaseNameFor(MediaGalleryPost post) => SanitizeFileName($"{post.Author}_{post.Id}");

    /// <summary>
    /// Builds a Cookie header from the entries of a Netscape cookies.txt whose domain satisfies
    /// <paramref name="domainFilter"/> (expired ones skipped).
    /// </summary>
    public static string BuildCookieHeader(string? cookiesText, Func<string, bool> domainFilter)
    {
        if (string.IsNullOrWhiteSpace(cookiesText)) return "";

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in cookiesText.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("#HttpOnly_", StringComparison.Ordinal)) line = line["#HttpOnly_".Length..];
            else if (line.StartsWith('#') || string.IsNullOrWhiteSpace(line)) continue;

            var parts = line.Split('\t');
            if (parts.Length < 7) continue;
            if (!domainFilter(parts[0].TrimStart('.'))) continue;
            if (long.TryParse(parts[4], out var expiry) && expiry > 0 && expiry < now) continue;

            var name = parts[5];
            var value = parts[6];
            // Header values must stay single-line ASCII; drop anything that would make the header invalid.
            if (name.Length == 0 || (name + value).Any(c => c < 0x20 || c > 0x7E || c == ';')) continue;
            pairs[name] = value;
        }
        return string.Join("; ", pairs.Select(p => $"{p.Key}={p.Value}"));
    }

    /// <summary>True when <paramref name="host"/> is <paramref name="domain"/> or one of its subdomains.</summary>
    public static bool IsHostOf(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase)
        || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

    /// <summary>Makes a string usable as a file name: no invalid characters, no reserved device name, not too long.</summary>
    public static string SanitizeFileName(string name) => FileNames.Sanitize(name, maxLength: 100);

    private static string MoveToFreeName(string source, string target) => FileNames.MoveToFree(source, target);
}
