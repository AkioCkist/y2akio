using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace y2akio.Services.Studocu;

/// <summary>What the loaded Studocu page shows right now.</summary>
public sealed record StudocuPageInfo(int Pages, int Filled, int Locked, string Title, bool Challenge);

/// <summary>Result of rendering every page: how many can go into the PDF, how many are preview-locked.</summary>
public sealed record StudocuRenderResult(int Usable, int Locked, int Missing);

/// <summary>Progress of a save: phase ("render", "images", "pdf") and a done / total count.</summary>
public readonly record struct StudocuProgress(string Phase, int Done, int Total);

/// <summary>
/// Saves a Studocu document as PDF from a WebView2 that has the document open.
/// Studocu sits behind Cloudflare (plain HTTP gets 403), so a real browser engine loads the page.
/// The injected script (studocu.js, embedded) makes Studocu render every page, then lays the pages
/// out for print, and Chromium's own Page.printToPDF writes a PDF with selectable text.
/// Only pages Studocu actually shows are saved: preview-locked (blurred) pages are skipped, not unlocked.
/// </summary>
public static class StudocuService
{
    private static readonly Regex DocumentUrl = new(
        @"^https?://(?:[^/]+\.)?studocu\.(?:com|vn)/.*/document/",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Lazy<string> ScriptSource = new(() =>
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("y2akio.Studocu.studocu.js")
            ?? throw new InvalidOperationException("studocu.js resource missing");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    /// <summary>A Studocu document link (studocu.com / studocu.vn, any regional path).</summary>
    public static bool IsDocumentUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url) && DocumentUrl.IsMatch(url.Trim());

    /// <summary>
    /// Chromium switches for the embedded browser: don't treat a covered window as hidden, and don't
    /// throttle a background page, so page rendering (and the save) keeps going behind other windows.
    /// </summary>
    public const string BrowserArguments =
        "--disable-features=CalculateNativeWinOcclusion --disable-background-timer-throttling " +
        "--disable-renderer-backgrounding --disable-backgrounding-occluded-windows";

    /// <summary>Folder for the embedded browser's profile (cookies, cache), so a Studocu sign-in is kept.</summary>
    public static string UserDataFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Y2Akio", "WebView2");

    private static async Task<JsonElement> EvalAsync(CoreWebView2 web, string expression)
    {
        // The script guards itself, so injecting before every call also covers in-page (SPA) navigations.
        await web.ExecuteScriptAsync(ScriptSource.Value);
        var json = await web.ExecuteScriptAsync(expression);
        using var doc = JsonDocument.Parse(string.IsNullOrEmpty(json) ? "null" : json);
        return doc.RootElement.Clone();
    }

    private static int Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : 0;

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";

    public static async Task<StudocuPageInfo> InspectAsync(CoreWebView2 web)
    {
        var r = await EvalAsync(web, "window.__y2aStudocu.info()");
        var challenge = r.ValueKind == JsonValueKind.Object && r.TryGetProperty("challenge", out var c) && c.ValueKind == JsonValueKind.True;
        return new StudocuPageInfo(Int(r, "pages"), Int(r, "filled"), Int(r, "locked"), Str(r, "title"), challenge);
    }

    /// <summary>Scrolls through the document so Studocu renders every page, then waits for the page images.</summary>
    public static async Task<StudocuRenderResult> RenderAllAsync(
        CoreWebView2 web, TimeSpan pageWait, IProgress<StudocuProgress>? progress, CancellationToken ct)
    {
        await EvalAsync(web, $"window.__y2aStudocu.start({(int)pageWait.TotalMilliseconds})");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(250, ct);
            var s = await EvalAsync(web, "window.__y2aStudocu.state");
            var phase = Str(s, "phase");
            if (phase == "error") throw new InvalidOperationException(Str(s, "error"));
            if (phase == "ready") return new StudocuRenderResult(Int(s, "usable"), Int(s, "locked"), Int(s, "missing"));
            if (phase is "" or "idle") throw new InvalidOperationException("The Studocu page reloaded while it was being prepared.");
            progress?.Report(new StudocuProgress(phase, Int(s, "done"), Int(s, "total")));
        }
    }

    /// <summary>Lays the rendered pages out one per sheet and prints them to <paramref name="outputPath"/>. Returns the page count.</summary>
    public static async Task<int> SavePdfAsync(CoreWebView2 web, string outputPath, CancellationToken ct)
    {
        var layout = await EvalAsync(web, "window.__y2aStudocu.layoutForPrint()");
        var pages = Int(layout, "pages");
        var temp = outputPath + ".part";
        var emulatingScreen = false;
        try
        {
            // The pages are copies: wait until their images (from the cache) and the fonts are loaded.
            var waitUntil = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < waitUntil)
            {
                var ready = await EvalAsync(web, "window.__y2aStudocu.printReady()");
                if (ready.ValueKind == JsonValueKind.True) break;
                await Task.Delay(200, ct);
            }
            await Task.Delay(300, ct); // let the new layout paint before printing

            // Print the screen layout: pdf2htmlEX's and Studocu's own print stylesheets restyle the pages
            // (pt units, dropped transforms) and would not match what the layout above was built for.
            await web.CallDevToolsProtocolMethodAsync("Emulation.setEmulatedMedia", """{"media":"screen"}""");
            emulatingScreen = true;

            const string args = """
                {"printBackground":true,"preferCSSPageSize":true,"marginTop":0,"marginBottom":0,
                 "marginLeft":0,"marginRight":0,"transferMode":"ReturnAsStream"}
                """;
            using var printed = JsonDocument.Parse(await web.CallDevToolsProtocolMethodAsync("Page.printToPDF", args));
            var handle = printed.RootElement.GetProperty("stream").GetString()!;

            await using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var chunkJson = await web.CallDevToolsProtocolMethodAsync(
                        "IO.read", JsonSerializer.Serialize(new { handle, size = 4 * 1024 * 1024 }));
                    using var chunk = JsonDocument.Parse(chunkJson);
                    var root = chunk.RootElement;
                    var data = root.GetProperty("data").GetString() ?? "";
                    var bytes = root.TryGetProperty("base64Encoded", out var b64) && b64.ValueKind == JsonValueKind.True
                        ? Convert.FromBase64String(data)
                        : System.Text.Encoding.Latin1.GetBytes(data);
                    await file.WriteAsync(bytes, ct);
                    if (root.TryGetProperty("eof", out var eof) && eof.ValueKind == JsonValueKind.True) break;
                }
            }
            await web.CallDevToolsProtocolMethodAsync("IO.close", JsonSerializer.Serialize(new { handle }));
            File.Move(temp, outputPath, overwrite: true);
            return pages;
        }
        finally
        {
            if (File.Exists(temp)) { try { File.Delete(temp); } catch { /* best effort */ } }
            if (emulatingScreen)
            {
                try { await web.CallDevToolsProtocolMethodAsync("Emulation.setEmulatedMedia", """{"media":""}"""); }
                catch { /* page may have gone */ }
            }
            try { await EvalAsync(web, "window.__y2aStudocu.restore()"); } catch { /* page may have gone */ }
        }
    }

    /// <summary>A free path "&lt;folder&gt;\&lt;title&gt;.pdf" (adds " (2)", " (3)"... when taken).</summary>
    public static string BuildOutputPath(string folder, string title)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = new string((title ?? "").Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim().TrimEnd('.');
        if (name.Length > 150) name = name[..150].Trim();
        if (name.Length == 0) name = $"studocu_{DateTime.Now:yyyyMMdd_HHmmss}";

        var path = Path.Combine(folder, name + ".pdf");
        for (var i = 2; File.Exists(path); i++)
            path = Path.Combine(folder, $"{name} ({i}).pdf");
        return path;
    }
}
