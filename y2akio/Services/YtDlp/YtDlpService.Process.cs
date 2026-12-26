using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using y2akio.Helpers;
using y2akio.Services.Net;

namespace y2akio.Services;

/// <summary>Child-process execution shared by analysis and download operations.</summary>
public partial class YtDlpService
{
    private static int _prewarmed;

    /// <summary>
    /// Runs <c>yt-dlp --version</c> and <c>deno --version</c> once in the background at startup. The
    /// first analyze after boot is otherwise slowed by a cold file cache and antivirus scanning the
    /// onedir <c>_internal</c> DLLs; paying that while the user is still pasting a link hides it.
    /// </summary>
    public Task PrewarmAsync()
    {
        if (Interlocked.Exchange(ref _prewarmed, 1) == 1) return Task.CompletedTask;
        return Task.Run(async () =>
        {
            try
            {
                var tasks = new List<Task> { RunProcessAsync("--version", CancellationToken.None) };
                if (!string.IsNullOrWhiteSpace(_denoPath) && File.Exists(_denoPath))
                    tasks.Add(RunToolAsync(_denoPath, "--version"));
                if (FfmpegExecutable() is { } ffmpeg && File.Exists(ffmpeg))
                    tasks.Add(RunToolAsync(ffmpeg, "-hide_banner -version"));
                await Task.WhenAll(tasks);
            }
            catch
            {
                // purely an optimization
            }
        });
    }

    private Task RunToolAsync(string fileName, string arguments) => RunAsync(fileName, arguments, CancellationToken.None);

    /// <summary>
    /// Runs yt-dlp. While Windows' DNS is failing, yt-dlp is sent through the app's local proxy, which
    /// resolves names with the working fallback; see <see cref="LocalTunnelProxy"/>.
    /// </summary>
    private Task<(string Stdout, string Stderr, int ExitCode)> RunProcessAsync(
        string arguments, CancellationToken ct, Action<string>? onOutputLine = null, string? workingDirectory = null) =>
        // yt-dlp prints in the ANSI code page (1252 on most machines) unless told otherwise, which
        // silently drops emoji and Vietnamese letters from what we parse.
        RunAsync(_ytDlpPath, "--encoding utf-8 " + arguments, ct, onOutputLine, workingDirectory, NeedsDnsHelp() ? LocalTunnelProxy.Shared.Url : null);

    /// <summary>A configured system proxy resolves the names itself and must not be bypassed.</summary>
    private static bool NeedsDnsHelp()
    {
        if (ResilientDns.Shared.SystemHealthy) return false;
        try { return System.Net.Http.HttpClient.DefaultProxy.GetProxy(new Uri("https://www.youtube.com/")) is null; }
        catch { return true; }
    }

    /// <summary>
    /// Runs a tool to its end and returns its output. Stdout is not collected when
    /// <paramref name="onOutputLine"/> receives it line by line. On cancellation the whole process tree is
    /// killed, and the call only returns once it is gone, so its files can be deleted right away.
    /// </summary>
    private static async Task<(string Stdout, string Stderr, int ExitCode)> RunAsync(
        string fileName, string arguments, CancellationToken ct, Action<string>? onOutputLine = null, string? workingDirectory = null, string? proxy = null)
    {
        ct.ThrowIfCancellationRequested();
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workingDirectory ?? "",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (proxy is not null)
        {
            // Through the environment, not the command line, which other programs can read.
            psi.Environment["HTTP_PROXY"] = proxy;
            psi.Environment["HTTPS_PROXY"] = proxy;
            psi.Environment["NO_PROXY"] = "localhost,127.0.0.1";
        }

        using var process = Process.Start(psi) ?? throw new System.ComponentModel.Win32Exception(2, fileName);
        ChildProcesses.Track(process);
        process.StandardInput.Close(); // ffmpeg would otherwise wait for / react to key presses

        await using var kill = ct.Register(() => { try { process.Kill(entireProcessTree: true); } catch { /* already gone */ } });

        var stdout = onOutputLine is null
            ? process.StandardOutput.ReadToEndAsync(CancellationToken.None)
            : PumpLinesAsync(process.StandardOutput, onOutputLine, collect: false);
        var stderr = PumpLinesAsync(process.StandardError, onOutputLine, collect: true); // yt-dlp writes progress to stderr on some versions too
        await Task.WhenAll(stdout, stderr);
        await process.WaitForExitAsync(CancellationToken.None);

        ct.ThrowIfCancellationRequested();
        return (await stdout, await stderr, process.ExitCode);
    }

    private static async Task<string> PumpLinesAsync(StreamReader reader, Action<string>? onLine, bool collect)
    {
        var all = new StringBuilder();
        while (await reader.ReadLineAsync() is { } line)
        {
            if (collect) all.AppendLine(line);
            onLine?.Invoke(line);
        }
        return all.ToString();
    }
}
