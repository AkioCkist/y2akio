using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using y2akio;
using y2akio.Models;
using y2akio.Services;

namespace y2akio.Views;

/// <summary>Shared downloader presentation state, logging, and preview helpers.</summary>
public sealed partial class HomePage : Page
{
    private const int MaxLogLines = 400;
    private readonly ConcurrentQueue<string> _pendingLog = new(); // written from any thread
    private readonly List<string> _logLines = new();              // UI thread only
    private int _logFlushQueued;

    private void ShowLogPanel()
    {
        ClearLog();
        LogPanel.Visibility = Visibility.Visible;
    }

    private void ClearLog()
    {
        _pendingLog.Clear();
        _logLines.Clear();
        LogTextBlock.Text = "";
    }

    /// <summary>Adds a line to the log, from any thread. Lines that arrive together are painted together.</summary>
    private void AppendLog(string line)
    {
        _pendingLog.Enqueue($"[{DateTime.Now:HH:mm:ss}] {line}");
        if (Interlocked.Exchange(ref _logFlushQueued, 1) == 0)
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, FlushLog);
    }

    private void FlushLog()
    {
        Interlocked.Exchange(ref _logFlushQueued, 0);
        while (_pendingLog.TryDequeue(out var line))
        {
            // Successive "[download] 12.3% ..." lines replace each other instead of pushing everything else out.
            if (_logLines.Count > 0 && IsProgressLine(line) && IsProgressLine(_logLines[^1])) _logLines[^1] = line;
            else _logLines.Add(line);
        }
        if (_logLines.Count > MaxLogLines) _logLines.RemoveRange(0, _logLines.Count - MaxLogLines);

        LogTextBlock.Text = string.Join('\n', _logLines);
        LogScrollViewer.UpdateLayout(); // or ScrollableHeight would still be the one before this text
        LogScrollViewer.ChangeView(null, LogScrollViewer.ScrollableHeight, null, true);
    }

    private static bool IsProgressLine(string line) =>
        line.Contains("[download]", StringComparison.Ordinal) && line.Contains("% of", StringComparison.Ordinal);

    private void ClearLogButton_Click(object sender, RoutedEventArgs e) => ClearLog();

    private void ShowError(string title, string message)
    {
        ErrorBar.Title = title;
        ErrorBar.Message = message;
        ErrorBar.IsOpen = true;
    }

    private void ShowDownloadComplete(string message)
    {
        SuccessBar.Message = message;
        SuccessBar.IsOpen = true;
    }

    // ─── Options panel ────────────────────────────────────────────────────────

    /// <summary>Resets every options control so a fresh analyze never shows stale state from the previous video.</summary>
    private void ClearOptionsState()
    {
        _currentVideo = null;
        QualityComboBox.Items.Clear();
        SubtitleLanguageComboBox.Items.Clear();
        _autoSubtitleLangs = null;
        AutoLanguageList.ItemsSource = null;
        DownloadNowButton.IsEnabled = false;
    }

    /// <summary>
    /// Shows the options panel immediately with whatever title/thumb is already in hand (oEmbed for a typed
    /// URL, playlist-entry data for a track click). Quality/subtitle controls stay empty and Download is
    /// disabled until the full dump lands and <see cref="FinishVideoOptions"/> fills them.
    /// </summary>
    private void ShowInstantCard(string title, string uploader, string durationDisplay, string? thumbUrl)
    {
        ClearOptionsState();
        _previewActive = true;

        VideoTitleText.Text = title;
        UploaderText.Text = uploader;
        DurationText.Text = durationDisplay;
        if (Helpers.ThumbnailHelper.ToBitmap(thumbUrl, 960) is { } thumbnail) ThumbnailImage.Source = thumbnail;

        OptionsPanel.Visibility = Visibility.Visible;
    }

    /// <summary>Full dump arrived: swap the instant card for the complete, populated options panel.</summary>
    private void FinishVideoOptions(VideoInfo video)
    {
        _currentVideo = video;
        PopulateOptionsPanel(video); // overwrites the card + fills subtitle languages + quality list
        _previewActive = false;
        OptionsPanel.Visibility = Visibility.Visible;
        DownloadNowButton.IsEnabled = _currentVideo is not null;
    }

    /// <summary>An analyze failed while only the instant card was showing — hide it rather than leave a half-loaded panel.</summary>
    private void HidePreviewOnError()
    {
        if (!_previewActive) return;
        OptionsPanel.Visibility = Visibility.Collapsed;
        _previewActive = false;
        DownloadNowButton.IsEnabled = _currentVideo is not null;
    }

    /// <summary>
    /// Fire-and-forget: paint the card from YouTube oEmbed (~0.2s) while the full dump is still running.
    /// No-ops if the preview already ended (dump beat it) or oEmbed returned nothing. Continuation must
    /// resume on the UI thread, so no ConfigureAwait(false) here.
    /// </summary>
    private async Task TryPaintYouTubePreviewAsync(string url)
    {
        try
        {
            var preview = await _ytDlp.FetchYouTubePreviewAsync(url);
            if (preview is not null && _previewActive)
                ShowInstantCard(preview.Title, preview.Author, "", preview.ThumbnailUrl);
        }
        catch
        {
            // best effort — the full dump paints the card anyway
        }
    }

    /// <summary>Playlist flat entries often omit the thumbnail; derive the standard YouTube one from the id.</summary>
    private static string? ResolveEntryThumbnail(PlaylistEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.ThumbnailUrl)) return entry.ThumbnailUrl;
        if (!string.IsNullOrWhiteSpace(entry.Id)) return $"https://i.ytimg.com/vi/{entry.Id}/hqdefault.jpg";
        return null;
    }

}
