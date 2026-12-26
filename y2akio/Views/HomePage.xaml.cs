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
using y2akio.Helpers;
using y2akio.Models;
using y2akio.Services;

namespace y2akio.Views;

/// <summary>Home page: the YT-DLP downloader (URL analyze, options, playlist, log, history).</summary>
public sealed partial class HomePage : Page
{
    private static YtDlpService _ytDlp => AppServices.YtDlp;
    private static System.Collections.ObjectModel.ObservableCollection<DownloadHistoryItem> _history => HistoryService.Instance.Items;

    private VideoInfo? _currentVideo;
    private PlaylistInfo? _currentPlaylist;
    private ObservableCollection<SubtitleSelection>? _autoSubtitleLangs;

    private bool _analyzeInProgress;   // guards Enter+click / double-click races while an analyze runs
    private bool _previewActive;       // instant card is shown but the full dump hasn't populated options yet

    private readonly TikTokPhotoService _tikTok;
    private readonly FacebookStoryService _facebookStories = new();
    private readonly InstagramStoryService _instagramStories = new();
    private readonly FacebookPostService _facebookPosts = new();
    private readonly InstagramPostService _instagramPosts = new();
    private readonly XPostService _xPosts = new();
    private MediaGalleryPost? _currentGalleryPost;
    private CancellationTokenSource? _galleryLoadCts; // cancels thumbnail loading when another post replaces it
    private bool _galleryDownloading;

    public HomePage()
    {
        _tikTok = new(_ytDlp.FetchPagesAsync);
        InitializeComponent();

        InitHistoryView();
        InitResponsiveGallery();
        Unloaded += (_, _) => UntrackJobs();

        // Load default save folders from persisted settings
        VideoSaveLocationTextBox.Text = AppSettingsService.Instance.VideoSaveFolder;
        AudioSaveLocationTextBox.Text = AppSettingsService.Instance.AudioSaveFolder;

        Action<string> toastLog = msg => AppendLog(msg);
        ToastService.Log = toastLog;

        _ = HistoryService.Instance.EnsureLoadedAsync();
        ShowPendingClipboardLink();
        ClipboardWatcher.LinkDetected += OnClipboardLinkDetected;
        Unloaded += (_, _) => ClipboardWatcher.LinkDetected -= OnClipboardLinkDetected;

        // Apply current language on page load
        ApplyLanguage();

        // React to language and save-folder changes. These events live as long as the app, so a page that is
        // navigated away from has to let go of them: it would be kept in memory, and updated, forever.
        LocalizationService.LanguageChanged += OnLanguageChanged;
        AppSettingsService.Instance.SettingsChanged += OnSettingsChanged;
        Unloaded += (_, _) =>
        {
            LocalizationService.LanguageChanged -= OnLanguageChanged;
            AppSettingsService.Instance.SettingsChanged -= OnSettingsChanged;
            if (ToastService.Log == toastLog) ToastService.Log = null;
            _galleryLoadCts?.Cancel();
        };
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(ApplyLanguage);

    private void OnSettingsChanged(object? sender, AppSettingsChangedEventArgs args)
    {
        if (!args.SaveFolderChanged) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            VideoSaveLocationTextBox.Text = AppSettingsService.Instance.VideoSaveFolder;
            AudioSaveLocationTextBox.Text = AppSettingsService.Instance.AudioSaveFolder;
        });
    }

    // ─── Localization ─────────────────────────────────────────────────────────

    private void ApplyLanguage()
    {
        // Header
        SubtitleText.Text = L("Home.Subtitle");

        // URL bar
        UrlTextBox.PlaceholderText = L("Home.UrlPlaceholder");
        AnalyzeButton.Content = L("Home.Analyze");

        // Info bars
        ErrorBar.Title = L("Home.ErrorTitle");
        SuccessBar.Title = L("Home.SuccessTitle");

        // Download options section
        DownloadOptionsTitle.Text = L("Home.DownloadOptions");
        FileFormatLabel.Text = L("Home.FileFormat");
        VideoFormatToggle.Content = L("Home.VideoMp4");
        AudioFormatToggle.Content = L("Home.AudioMusic");
        QualityLabel.Text = L("Home.Quality");
        VideoFormatLabel.Text = L("Home.VideoFormat");
        AudioFormatLabel.Text = L("Home.AudioFormat");

        // Rebuild codec combo (localized item texts)
        var codecIdx = VideoCodecComboBox.SelectedIndex;
        VideoCodecComboBox.Items.Clear();
        VideoCodecComboBox.Items.Add(new ComboBoxItem { Tag = "auto", Content = L("Home.CodecAuto") });
        VideoCodecComboBox.Items.Add(new ComboBoxItem { Tag = "h264", Content = L("Home.CodecH264") });
        VideoCodecComboBox.Items.Add(new ComboBoxItem { Tag = "hevc", Content = L("Home.CodecHevc") });
        VideoCodecComboBox.Items.Add(new ComboBoxItem { Tag = "av1", Content = L("Home.CodecAv1") });
        VideoCodecComboBox.Items.Add(new ComboBoxItem { Tag = "vp9", Content = L("Home.CodecVp9") });
        VideoCodecComboBox.Items.Add(new ComboBoxItem { Tag = "mpeg4", Content = L("Home.CodecMpeg4") });
        VideoCodecComboBox.SelectedIndex = codecIdx >= 0 ? codecIdx : 0;
        VideoCodecLabel.Text = L("Home.VideoCodec");

        // File name prefix
        FileNamePrefixLabel.Text = L("Home.FileNamePrefix");
        PrefixDateTimeCheck.Content = L("Home.PrefixDateTime");
        PrefixChannelCheck.Content = L("Home.PrefixChannel");
        IncludeTitleCheck.Content = L("Home.IncludeTitle");

        // Subtitles
        SubtitlesCheck.Content = L("Home.DownloadSubtitles");
        SubtitleOptionsTitle.Text = L("Home.SubtitleOptions");
        SubtitleEmbedRadio.Content = L("Home.SubtitleEmbed");
        SubtitleSeparateRadio.Content = L("Home.SubtitleSeparate");
        IncludeTracksLabel.Text = L("Home.IncludeTracks");
        SubtitleManualCheck.Content = L("Home.ManualSubs");
        SubtitleAutoCheck.Content = L("Home.AutoSubs");
        AutoLanguagesLabel.Text = L("Home.Languages");
        ManualSelectAllButton.Content = L("Home.SelectAll");
        ManualDeselectAllButton.Content = L("Home.DeselectAll");
        AutoSelectAllButton.Content = L("Home.SelectAll");
        AutoDeselectAllButton.Content = L("Home.DeselectAll");
        SubtitleFormatLabel.Text = L("Home.SubtitleFormat");

        // Save locations
        VideoSaveLocationLabel.Text = L("Home.VideoSaveLocation");
        AudioSaveLocationLabel.Text = L("Home.AudioSaveLocation");
        ChooseVideoFolderButton.Content = L("Home.ChooseFolder");
        ChooseAudioFolderButton.Content = L("Home.ChooseFolder");

        // Extra options
        ExtraOptionsLabel.Text = L("Home.ExtraOptions");
        EmbedMetadataCheck.Content = L("Home.EmbedMetadata");
        ThumbnailLabel.Text = L("Home.Thumbnail");

        // Rebuild ThumbnailComboBox items (x:String items can't be updated in place)
        var thumbIdx = ThumbnailComboBox.SelectedIndex;
        ThumbnailComboBox.Items.Clear();
        ThumbnailComboBox.Items.Add(L("Home.ThumbnailEmbed"));
        ThumbnailComboBox.Items.Add(L("Home.ThumbnailSave"));
        ThumbnailComboBox.Items.Add(L("Home.ThumbnailNone"));
        ThumbnailComboBox.SelectedIndex = thumbIdx >= 0 ? thumbIdx : 0;

        // Download button
        DownloadNowButton.Content = L("Home.DownloadNow");

        // Log section
        DownloadLogTitle.Text = L("Home.DownloadLog");
        ClearLogButton.Content = L("Home.Clear");

        // History section
        UpdateHistoryLabels();
        ClearHistoryButton.Content = L("Home.ClearAll");

        // Playlist button
        UpdateDownloadPlaylistButton();

        // TikTok photo gallery
        GallerySelectAllButton.Content = L("Home.SelectAll");
        GalleryDeselectAllButton.Content = L("Home.DeselectAll");
        GalleryHint.Text = L("Home.GalleryHint");
        ToolTipService.SetToolTip(ChooseGalleryFolderButton, L("Home.GallerySaveLocation"));
        ToolTipService.SetToolTip(GallerySaveModeComboBox, L("Home.GallerySaveAs"));
        GallerySaveFolderItem.Content = L("Home.GallerySaveFolder");
        GallerySaveZipItem.Content = L("Home.GallerySaveZip");
        UpdateGalleryButtons();
    }

    private static string L(string key) => LocalizationService.Get(key);

    // ─── History ──────────────────────────────────────────────────────────────

    // ─── URL analysis ────────────────────────────────────────────────────────

    private void UrlTextBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
            _ = AnalyzeAsync();
    }

    private void AnalyzeButton_Click(object sender, RoutedEventArgs e) => _ = AnalyzeAsync();

    private async Task AnalyzeAsync()
    {
        var input = UrlTextBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(input) || _analyzeInProgress)
            return;

        // Share texts, missing https://, stray quotes...; "ytsearch5:some words" is yt-dlp's own search syntax.
        var url = input.StartsWith("ytsearch", StringComparison.OrdinalIgnoreCase) ? input : LinkInput.Normalize(input);
        if (url is null)
        {
            ShowError(L("Home.ErrorTitle"), L("Error.InvalidLink"));
            return;
        }

        _analyzeInProgress = true;
        ErrorBar.IsOpen = false;
        OptionsPanel.Visibility = Visibility.Collapsed;
        PlaylistPanel.Visibility = Visibility.Collapsed;
        if (!_galleryDownloading) GalleryPanel.Visibility = Visibility.Collapsed;
        AnalyzingRing.IsActive = true;
        AnalyzeButton.IsEnabled = false;

        var cookiesPath = "";
        var speculativeCts = new CancellationTokenSource();
        Task<AnalyzeResult>? speculative = null;
        Task<AnalyzeResult> StartYtDlp() => Task.Run(() => _ytDlp.AnalyzeAsync(url, cookiesPath, speculativeCts.Token));
        try
        {
            // Facebook and X post links are only known to be photo posts after their page is fetched; a
            // video post then falls through to yt-dlp. Start that yt-dlp analysis in parallel so a video
            // post doesn't pay for the page fetch and the extraction one after the other.
            if (FacebookPostService.IsPostUrl(url) || XPostService.IsPostUrl(url))
            {
                cookiesPath = await AppSettingsService.Instance.AcquireCookiesFileAsync();
                speculative = StartYtDlp();
            }

            // TikTok photo posts (yt-dlp only extracts their audio), Facebook / Instagram photo posts and
            // stories (photos unsupported / login-only in yt-dlp) never reach yt-dlp — they get the
            // pick-and-save gallery instead.
            MediaGalleryPost? galleryPost = null;
            Exception? pageError = null;
            try
            {
                galleryPost = await Task.Run(() => TryFetchGalleryPostAsync(url));
            }
            catch (Exception ex) when (!_galleryDownloading && (speculative is not null || InstagramPostService.IsPostUrl(url)))
            {
                pageError = ex; // the post may still be a video yt-dlp can get
            }
            if (galleryPost is not null)
            {
                ShowGalleryPost(galleryPost);
                return;
            }

            // YouTube never gets cookies (yt-dlp skips them there) — don't decrypt / write cookies.txt for it.
            if (cookiesPath.Length == 0 && YtDlpService.NeedsCookies(url))
                cookiesPath = await AppSettingsService.Instance.AcquireCookiesFileAsync();

            if (speculative is not null || pageError is not null)
            {
                speculative ??= StartYtDlp();
                try
                {
                    ShowAnalyzeResult(await speculative);
                }
                catch (Exception ytDlpError) when (pageError is not null)
                {
                    throw ErrorMessages.MoreUseful(pageError, ytDlpError);
                }
            }
            else if (YtDlpService.LooksLikeSingleVideoUrl(url))
            {
                // Fast single-video path: ONE full dump (~4s). Paint the card from oEmbed (~0.2s) while it runs.
                _currentVideo = null;
                _previewActive = true;
                var dumpTask = Task.Run(() => _ytDlp.AnalyzeVideoAsync(url, cookiesPath));
                _ = TryPaintYouTubePreviewAsync(url);
                FinishVideoOptions(await dumpTask);
            }
            else
            {
                // Ambiguous / playlist URL: probe first to detect a playlist, then populate.
                ShowAnalyzeResult(await StartYtDlp());
            }
        }
        catch (Exception ex)
        {
            HidePreviewOnError();
            ShowError(L("Home.ErrorTitle"), ErrorMessages.Describe(ex));
        }
        finally
        {
            // An analysis that is no longer needed is stopped; its cookie file goes once yt-dlp has let go of it.
            speculativeCts.Cancel();
            var lease = cookiesPath;
            _ = (speculative ?? Task.CompletedTask).ContinueWith(t =>
            {
                _ = t.Exception;
                AppSettingsService.Instance.ReleaseCookiesFile(lease);
            }, TaskScheduler.Default);

            AnalyzingRing.IsActive = false;
            AnalyzeButton.IsEnabled = true;
            _analyzeInProgress = false;
        }
    }

    private void ShowAnalyzeResult(AnalyzeResult result)
    {
        if (result.IsPlaylist && result.Playlist is { } playlist)
        {
            _currentPlaylist = playlist;
            PopulatePlaylistPanel(playlist);
            PlaylistPanel.Visibility = Visibility.Visible;
        }
        else if (result.Video is { } video)
        {
            FinishVideoOptions(video);
        }
    }

    // ─── Playlist ─────────────────────────────────────────────────────────────

}
