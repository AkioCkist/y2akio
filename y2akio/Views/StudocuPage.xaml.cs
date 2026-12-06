using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Web.WebView2.Core;
using Windows.Storage.Pickers;
using y2akio.Helpers;
using y2akio.Services;
using y2akio.Services.Studocu;

namespace y2akio.Views;

/// <summary>
/// Studocu PDF tab: opens a Studocu document in an embedded browser and saves the pages it shows as a PDF.
/// The page is cached (NavigationCacheMode) so the browser, a sign-in and a running save survive tab switches.
/// </summary>
public sealed partial class StudocuPage : Page
{
    private Task? _browserReady;
    private CancellationTokenSource? _cts;
    private StudocuPageInfo? _info;
    private bool _saving;
    private int _inspectVersion;

    private static AppSettingsService Settings => AppSettingsService.Instance;

    /// <summary>The save folder from Settings (Studocu PDF → save folder; the video folder when unset).</summary>
    private static string OutputFolder
    {
        get
        {
            var folder = Settings.StudocuSaveFolder;
            return string.IsNullOrWhiteSpace(folder)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
                : folder;
        }
    }

    public StudocuPage()
    {
        InitializeComponent();
        OutputFolderText.Text = OutputFolder;
        ApplyLanguage();
        LocalizationService.LanguageChanged += (_, _) => DispatcherQueue.TryEnqueue(ApplyLanguage);
        // The page is cached, so follow folder changes made on the Settings page.
        Settings.SettingsChanged += (_, args) =>
        {
            if (args.StudocuChanged || args.SaveFolderChanged)
                DispatcherQueue.TryEnqueue(() => OutputFolderText.Text = OutputFolder);
        };
    }

    private static string L(string key) => LocalizationService.Get(key);

    private void ApplyLanguage()
    {
        SubtitleText.Text = L("Studocu.Subtitle");
        UrlTextBox.PlaceholderText = L("Studocu.UrlPlaceholder");
        OpenButton.Content = L("Studocu.Open");
        BrowserPlaceholder.Text = L("Studocu.BrowserPlaceholder");
        SaveToLabel.Text = L("Studocu.SaveTo");
        ChooseFolderButton.Content = L("Studocu.ChooseFolder");
        SaveButton.Content = L("Studocu.Save");
        CancelButton.Content = L("Studocu.Cancel");
        UpdateDocInfo();
    }

    // ─── Browser ─────────────────────────────────────────────────────────────

    private Task EnsureBrowserAsync() => _browserReady ??= InitBrowserAsync();

    private async Task InitBrowserAsync()
    {
        Directory.CreateDirectory(StudocuService.UserDataFolder);
        // Studocu only renders pages it considers on screen, and Chromium marks the page hidden (no
        // rendering, throttled timers) when Windows reports the window covered by another one. Turn that
        // off so a save keeps going behind other windows.
        var options = new CoreWebView2EnvironmentOptions
        {
            AdditionalBrowserArguments = StudocuService.BrowserArguments,
        };
        var env = await CoreWebView2Environment.CreateWithOptionsAsync(null, StudocuService.UserDataFolder, options);
        await Browser.EnsureCoreWebView2Async(env);

        var core = Browser.CoreWebView2;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.NavigationStarting += (_, _) =>
        {
            _info = null;
            UpdateDocInfo();
        };
        core.NavigationCompleted += (sender, args) =>
        {
            // HTTP errors still show a page (Cloudflare's check is a 403): only report network-level failures.
            if (!args.IsSuccess && args.HttpStatusCode == 0
                && args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                ShowError(string.Format(L("Studocu.LoadFailed"), args.WebErrorStatus));
            _ = InspectSoonAsync();
        };
        // Studocu is a single-page app: moving to another document doesn't fire NavigationCompleted.
        core.HistoryChanged += (_, _) => _ = InspectSoonAsync();

        BrowserPlaceholder.Visibility = Visibility.Collapsed;
    }

    /// <summary>Reads page count / title once the page has settled. Stale calls (newer navigation) are dropped.</summary>
    private async Task InspectSoonAsync()
    {
        var version = ++_inspectVersion;
        await Task.Delay(800);
        if (version != _inspectVersion || _saving || Browser.CoreWebView2 is null) return;
        try
        {
            var info = await StudocuService.InspectAsync(Browser.CoreWebView2);
            if (version != _inspectVersion) return;
            _info = info;
        }
        catch
        {
            _info = null;
        }
        UpdateDocInfo();
    }

    private void UpdateDocInfo()
    {
        var info = _info;
        SaveButton.IsEnabled = !_saving && info is { Pages: > 0 };

        if (info is null)
        {
            DocInfoText.Text = Browser.CoreWebView2 is null ? "" : L("Studocu.Loading");
            PreviewBar.IsOpen = false;
            return;
        }
        if (info.Pages == 0)
        {
            DocInfoText.Text = L(info.Challenge ? "Studocu.Challenge" : "Studocu.NoDocument");
            PreviewBar.IsOpen = false;
            return;
        }

        DocInfoText.Text = string.Format(L("Studocu.DocInfo"), info.Title, info.Pages);
        if (info.Locked > 0)
        {
            PreviewBar.Title = L("Studocu.PreviewTitle");
            PreviewBar.Message = string.Format(L("Studocu.PreviewMessage"), info.Locked, info.Pages);
            PreviewBar.IsOpen = true;
        }
        else
        {
            PreviewBar.IsOpen = false;
        }
    }

    // ─── Open link ───────────────────────────────────────────────────────────

    private void UrlTextBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            OpenButton_Click(sender, e);
        }
    }

    private async void OpenButton_Click(object sender, RoutedEventArgs e)
    {
        ErrorBar.IsOpen = false;
        ResultBar.IsOpen = false;
        var url = UrlTextBox.Text?.Trim() ?? "";
        if (!StudocuService.IsDocumentUrl(url))
        {
            ShowError(L("Studocu.InvalidUrl"));
            return;
        }
        if (_saving) return;

        try
        {
            await EnsureBrowserAsync();
        }
        catch (Exception ex)
        {
            _browserReady = null;
            ShowError(L("Studocu.BrowserFailed") + " " + ex.Message);
            return;
        }

        _info = null;
        UpdateDocInfo();
        Browser.CoreWebView2.Navigate(url);
    }

    // ─── Save ────────────────────────────────────────────────────────────────

    private async void ChooseFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow));
        picker.FileTypeFilter.Add("*");
        var folder = await picker.PickSingleFolderAsync();
        if (folder is null) return;
        // Same setting as Settings → Studocu PDF → save folder.
        Settings.UpdateStudocuSettings(d => d.StudocuSaveFolder = folder.Path);
        OutputFolderText.Text = OutputFolder;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_saving || Browser.CoreWebView2 is null) return;
        var web = Browser.CoreWebView2;

        ErrorBar.IsOpen = false;
        ResultBar.IsOpen = false;
        SetSaving(true);
        _cts = new CancellationTokenSource();
        var progress = new Progress<StudocuProgress>(ShowProgress);

        try
        {
            var info = await StudocuService.InspectAsync(web);
            if (info.Pages == 0) throw new InvalidOperationException(L("Studocu.NoDocument"));

            var pageWait = TimeSpan.FromSeconds(Settings.StudocuPageWaitSeconds);
            var render = await StudocuService.RenderAllAsync(web, pageWait, progress, _cts.Token);
            if (render.Usable == 0) throw new InvalidOperationException(L("Studocu.NothingReadable"));

            ShowProgress(new StudocuProgress("pdf", 0, 0));
            var folder = OutputFolder;
            Directory.CreateDirectory(folder);
            var path = StudocuService.BuildOutputPath(folder, info.Title);
            var pages = await StudocuService.SavePdfAsync(web, path, _cts.Token);

            ResultBar.Title = L("Studocu.SavedTitle");
            var message = string.Format(L("Studocu.SavedMessage"), pages, path);
            if (render.Locked > 0) message += " " + string.Format(L("Studocu.SkippedLocked"), render.Locked);
            if (render.Missing - render.Locked > 0) message += " " + string.Format(L("Studocu.SkippedMissing"), render.Missing - render.Locked);
            ResultBar.Message = message;

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            var openFile = new HyperlinkButton { Content = L("Studocu.OpenFile") };
            openFile.Click += (_, _) => ShellLauncher.OpenFile(path);
            var showFolder = new HyperlinkButton { Content = L("Studocu.ShowInFolder") };
            showFolder.Click += (_, _) => ShellLauncher.ShowInFolder(path);
            actions.Children.Add(openFile);
            actions.Children.Add(showFolder);
            ResultBar.Content = actions;
            ResultBar.IsOpen = true;

            ToastService.ShowDownloadComplete(info.Title, path);
            if (Settings.StudocuOpenWhenDone) ShellLauncher.OpenFile(path);
        }
        catch (OperationCanceledException)
        {
            // user cancelled
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            SetSaving(false);
            _ = InspectSoonAsync();
        }
    }

    private void SetSaving(bool saving)
    {
        _saving = saving;
        OpenButton.IsEnabled = !saving;
        UrlTextBox.IsEnabled = !saving;
        ChooseFolderButton.IsEnabled = !saving;
        CancelButton.Visibility = saving ? Visibility.Visible : Visibility.Collapsed;
        ProgressPanel.Visibility = saving ? Visibility.Visible : Visibility.Collapsed;
        if (saving)
        {
            SaveProgress.IsIndeterminate = true;
            ProgressText.Text = L("Studocu.Preparing");
        }
        SaveButton.IsEnabled = !saving && _info is { Pages: > 0 };
    }

    private void ShowProgress(StudocuProgress p)
    {
        if (!_saving) return;
        var determinate = p.Total > 0;
        SaveProgress.IsIndeterminate = !determinate;
        if (determinate) SaveProgress.Value = 100.0 * p.Done / p.Total;
        ProgressText.Text = p.Phase switch
        {
            "render" => string.Format(L("Studocu.ProgressRender"), p.Done, p.Total),
            "images" => string.Format(L("Studocu.ProgressImages"), p.Done, p.Total),
            _ => L("Studocu.ProgressPdf"),
        };
    }

    private void ShowError(string message)
    {
        ErrorBar.Title = L("Studocu.ErrorTitle");
        ErrorBar.Message = message;
        ErrorBar.IsOpen = true;
    }
}
