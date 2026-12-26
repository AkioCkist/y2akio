using System;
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

/// <summary>Download option binding, validation, and execution.</summary>
public sealed partial class HomePage : Page
{
    private void PopulateOptionsPanel(VideoInfo video)
    {
        VideoTitleText.Text = video.Title;
        UploaderText.Text = video.Uploader;
        DurationText.Text = video.DurationDisplay;

        if (Helpers.ThumbnailHelper.ToBitmap(video.ThumbnailUrl, 960) is { } thumbnail) ThumbnailImage.Source = thumbnail;

        PopulateSubtitleLanguages(video);
        SubtitleOptionsPanel.Visibility = SubtitlesCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        RefreshQualityOptions();
    }

    private void PopulateSubtitleLanguages(VideoInfo video)
    {
        // Manual (author-uploaded): single-select dropdown. "all" = every manual track.
        SubtitleLanguageComboBox.Items.Clear();
        SubtitleLanguageComboBox.Items.Add(new SubtitleLanguage("all", "All languages (auto)"));
        foreach (var (code, name) in video.ManualSubtitleLanguages.OrderBy(p => p.Value))
            SubtitleLanguageComboBox.Items.Add(new SubtitleLanguage(code, $"{name} ({code})"));
        SubtitleLanguageComboBox.Items.Add(new SubtitleLanguage("none", "None"));
        SubtitleLanguageComboBox.SelectedIndex = 0;

        // Auto-generated: multi-select checklist. YouTube offers a machine translation into 150+ languages;
        // fetching them all gets the download rate-limited, so only the likely ones start ticked.
        var auto = video.AutoSubtitleLanguages.OrderBy(p => p.Value).ToList();
        static bool Likely(string code) => code.EndsWith("-orig", StringComparison.Ordinal) || code is "en" or "vi";
        var anyLikely = auto.Any(p => Likely(p.Key));
        _autoSubtitleLangs = new ObservableCollection<SubtitleSelection>(
            auto.Select((p, i) => new SubtitleSelection(p.Key, $"{p.Value} ({p.Key})", anyLikely ? Likely(p.Key) : i == 0)));
        AutoLanguageList.ItemsSource = _autoSubtitleLangs;
    }

    private void SubtitlesCheck_Toggled(object sender, RoutedEventArgs e)
    {
        SubtitleOptionsPanel.Visibility = SubtitlesCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SubtitleSource_Changed(object sender, RoutedEventArgs e)
    {
        // Fires during InitializeComponent before all fields are wired; skip until layout done.
        if (ManualLanguagePanel is null || AutoLanguagePanel is null) return;
        ManualLanguagePanel.Visibility = SubtitleManualCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        AutoLanguagePanel.Visibility = SubtitleAutoCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ManualSelectAllButton_Click(object sender, RoutedEventArgs e) => SubtitleLanguageComboBox.SelectedIndex = 0; // "all"

    private void ManualDeselectAllButton_Click(object sender, RoutedEventArgs e) =>
        SubtitleLanguageComboBox.SelectedIndex = SubtitleLanguageComboBox.Items.Count - 1; // "none"

    private void AutoSelectAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (_autoSubtitleLangs is null) return;
        foreach (var lang in _autoSubtitleLangs) lang.Selected = true;
    }

    private void AutoDeselectAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (_autoSubtitleLangs is null) return;
        foreach (var lang in _autoSubtitleLangs) lang.Selected = false;
    }

    private void FileFormatToggle_Click(object sender, RoutedEventArgs e)
    {
        var isVideo = ReferenceEquals(sender, VideoFormatToggle);
        VideoFormatToggle.IsChecked = isVideo;
        AudioFormatToggle.IsChecked = !isVideo;
        ContainerFormatPanel.Visibility = isVideo ? Visibility.Visible : Visibility.Collapsed;
        CodecPanel.Visibility = isVideo ? Visibility.Visible : Visibility.Collapsed;
        AudioFormatPanel.Visibility = isVideo ? Visibility.Collapsed : Visibility.Visible;
        SubtitleSection.Visibility = isVideo ? Visibility.Visible : Visibility.Collapsed;

        // Toggle which save location row is shown
        VideoSaveLocationRow.Visibility = isVideo ? Visibility.Visible : Visibility.Collapsed;
        AudioSaveLocationRow.Visibility = isVideo ? Visibility.Collapsed : Visibility.Visible;

        RefreshQualityOptions();
    }

    private void AudioFormatComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => RefreshQualityOptions();

    private void VideoCodecComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Fires during InitializeComponent before ContainerComboBox is wired — guard.
        if (ContainerComboBox is null) return;
        var codec = (VideoCodecComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "auto";
        ContainerComboBox.IsEnabled = codec == "auto";
    }

    /// <summary>Rebuilds the Quality/Format dropdown based on the selected media type and the analyzed formats.</summary>
    private void RefreshQualityOptions()
    {
        QualityComboBox.Items.Clear();
        if (_currentVideo is null) return;

        bool wantVideo = VideoFormatToggle.IsChecked == true;

        if (wantVideo)
        {
            QualityComboBox.Items.Add("Best Quality");
            var heights = _currentVideo.Formats
                .Where(f => f.HasVideo && f.Height.HasValue)
                .Select(f => f.Height!.Value)
                .Distinct()
                .OrderByDescending(h => h);

            foreach (var h in heights)
                QualityComboBox.Items.Add($"{h}p");
        }
        else
        {
            QualityComboBox.Items.Add("Best Quality");
            if (!IsLosslessAudioFormat())
            {
                foreach (var kbps in new[] { 320, 256, 192, 128 })
                    QualityComboBox.Items.Add($"{kbps} kbps");
            }
        }

        QualityComboBox.SelectedIndex = 0;
    }

    private bool IsLosslessAudioFormat()
    {
        var tag = (AudioFormatComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        return tag is "flac" or "wav" or "alac";
    }

    // ─── Folder pickers ──────────────────────────────────────────────────────

    private async void ChooseVideoFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = await PickFolderAsync();
        if (folder != null)
            VideoSaveLocationTextBox.Text = folder.Path;
    }

    private async void ChooseAudioFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = await PickFolderAsync();
        if (folder != null)
            AudioSaveLocationTextBox.Text = folder.Path;
    }

    private static async Task<Windows.Storage.StorageFolder?> PickFolderAsync()
    {
        var picker = new FolderPicker();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        picker.FileTypeFilter.Add("*");
        return await picker.PickSingleFolderAsync();
    }

    // ─── Download ─────────────────────────────────────────────────────────────

    /// <param name="analyzed">The analyzed video, when the download is for it — its info JSON spares yt-dlp a re-extraction.</param>
    private DownloadRequest BuildDownloadRequest(string url, bool isVideo, string qualitySelection, VideoInfo? analyzed = null)
    {
        int? targetHeight = null;
        int? audioKbps = null;

        if (isVideo)
        {
            if (qualitySelection.EndsWith('p') && int.TryParse(qualitySelection.TrimEnd('p'), out var h))
                targetHeight = h;
        }
        else
        {
            var digits = new string(qualitySelection.Where(char.IsDigit).ToArray());
            if (int.TryParse(digits, out var kbps)) audioKbps = kbps;
        }

        // Use the correct save folder for the chosen media type (+ \<Site> when that setting is on)
        var typedFolder = (isVideo ? VideoSaveLocationTextBox.Text : AudioSaveLocationTextBox.Text)?.Trim().Trim('"') ?? "";
        if (!Path.IsPathFullyQualified(typedFolder)) // empty or relative: would end up in some random working directory
            typedFolder = isVideo ? AppSettingsService.Instance.VideoSaveFolder : AppSettingsService.Instance.AudioSaveFolder;
        var saveFolder = SiteNames.ApplySubfolder(typedFolder, url);

        // Non-auto codec forces a transcode → the target container must be MP4 (all codecs here mux into MP4).
        var videoCodec = (VideoCodecComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "auto";
        var container = videoCodec == "auto"
            ? (ContainerComboBox.SelectedItem as string ?? "MP4").ToLowerInvariant()
            : "mp4";

        return new DownloadRequest
        {
            Url = url,
            InfoJson = analyzed?.InfoJson ?? "",
            InfoJsonAnalyzedAtUtc = analyzed?.AnalyzedAtUtc ?? default,
            Kind = isVideo ? MediaKind.Video : MediaKind.Audio,
            SaveFolder = saveFolder,
            TargetHeight = targetHeight,
            VideoCodec = videoCodec,
            ContainerFormat = container,
            AudioBitrateKbps = audioKbps,
            AudioFormat = (AudioFormatComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "mp3",
            PrefixDateTime = PrefixDateTimeCheck.IsChecked == true,
            PrefixChannel = PrefixChannelCheck.IsChecked == true,
            IncludeTitle = IncludeTitleCheck.IsChecked == true,
            SubtitlesEnabled = SubtitlesCheck.IsChecked == true,
            SubtitleManual = ResolveSubtitleManualEnabled(),
            SubtitleAuto = ResolveSubtitleAutoEnabled(),
            SubtitleLangCode = ResolveSubtitleLangCodes(),
            SubtitleFormat = (SubtitleFormatComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString()?.ToLowerInvariant() ?? "srt",
            EmbedSubtitles = SubtitleEmbedRadio.IsChecked == true,
            EmbedMetadata = EmbedMetadataCheck.IsChecked == true,
            ThumbnailMode = ThumbnailComboBox.SelectedIndex switch
            {
                0 => "embed",
                1 => "save",
                _ => "none",
            },
        };
    }

    private bool ResolveSubtitleManualEnabled() =>
        SubtitlesCheck.IsChecked == true
        && SubtitleManualCheck.IsChecked == true
        && SubtitleLanguageComboBox.SelectedItem is SubtitleLanguage manual
        && manual.Code != "none";

    private bool ResolveSubtitleAutoEnabled() =>
        SubtitlesCheck.IsChecked == true
        && SubtitleAutoCheck.IsChecked == true
        && _autoSubtitleLangs?.Any(l => l.Selected) == true;

    /// <summary>
    /// Builds the comma-separated --sub-langs value. Manual is a single dropdown choice (or "all" for
    /// every manual track); auto appends each ticked auto language.
    /// </summary>
    private string ResolveSubtitleLangCodes()
    {
        var codes = new List<string>();

        if (SubtitleManualCheck.IsChecked == true
            && SubtitleLanguageComboBox.SelectedItem is SubtitleLanguage manual
            && manual.Code != "none")
        {
            if (manual.Code != "all") codes.Add(manual.Code);
            // yt-dlp's "all" covers manual and auto alike, so next to ticked auto languages the manual ones are listed one by one.
            else if (ResolveSubtitleAutoEnabled() && _currentVideo is { } video) codes.AddRange(video.ManualSubtitleLanguages.Keys);
            else return "all";
        }

        if (SubtitleAutoCheck.IsChecked == true && _autoSubtitleLangs is { } autoLangs)
            codes.AddRange(autoLangs.Where(l => l.Selected).Select(l => l.Code));

        return codes.Count == 0 ? "all" : string.Join(",", codes.Distinct());
    }

    /// <summary>Queues the analyzed video in the download manager; this page follows its progress.</summary>
    private void DownloadNowButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentVideo is not { } video) return;

        var isVideo = VideoFormatToggle.IsChecked == true;
        var qualitySelection = QualityComboBox.SelectedItem as string ?? "";
        // Cookies are leased by the queue when the job actually starts.
        var request = BuildDownloadRequest(video.OriginalUrl, isVideo, qualitySelection, video);
        var job = DownloadQueueService.Instance.Enqueue(request, video.Title, video.ThumbnailUrl, qualitySelection);
        TrackJobs(new[] { job });
    }

    // ─── History actions ─────────────────────────────────────────────────────

}
