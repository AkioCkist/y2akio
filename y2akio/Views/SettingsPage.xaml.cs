using System;
using System.Threading.Tasks;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using Windows.Storage.Pickers;
using y2akio.Services;

namespace y2akio.Views;

/// <summary>
/// Settings page: language toggle, theme selector (Light/Dark/System), and separate
/// default save-folder pickers for video and audio downloads.
/// </summary>
public sealed partial class SettingsPage : Page
{
    /// <summary>Prevents Checked event handlers from firing during initial setup.</summary>
    private bool _loading = true;

    public SettingsPage()
    {
        InitializeComponent();
        LoadSettings();
        ApplyLanguage();
        _loading = false;

        // Refresh labels if the language is changed from another page (or by this page itself).
        LocalizationService.LanguageChanged += (_, _) =>
            DispatcherQueue.TryEnqueue(ApplyLanguage);
    }

    // ─── Initialization ──────────────────────────────────────────────────────

    private void LoadSettings()
    {
        var s = AppSettingsService.Instance;

        LangEnRadio.IsChecked  = s.Language == AppLanguage.English;
        LangViRadio.IsChecked  = s.Language == AppLanguage.Vietnamese;

        ThemeLightRadio.IsChecked  = s.Theme == AppTheme.Light;
        ThemeDarkRadio.IsChecked   = s.Theme == AppTheme.Dark;
        ThemeSystemRadio.IsChecked = s.Theme == AppTheme.System;

        VideoFolderBox.Text = s.VideoSaveFolder;

        MultiConnectionToggle.IsOn = s.MultiConnectionEnabled;
        ConnectionsBox.Value = s.ConnectionsPerFile;
        ParallelBox.Value = s.ParallelDownloads;
        SpeedLimitSettingBox.Value = s.SpeedLimitKBps;
        ResumeOnStartupToggle.IsOn = s.ResumeOnStartup;
        WatchClipboardToggle.IsOn = s.WatchClipboard;
        SiteSubfoldersToggle.IsOn = s.SiteSubfolders;
        AudioFolderBox.Text = s.AudioSaveFolder;
        UpdateCookiesState();

        StudocuFolderBox.Text = s.StudocuSaveFolder;
        StudocuWaitBox.Value = s.StudocuPageWaitSeconds;
        StudocuOpenToggle.IsOn = s.StudocuOpenWhenDone;

        // The Studocu tab's own folder button changes the same setting. This page is created per visit,
        // so drop the handler when it leaves.
        EventHandler<AppSettingsChangedEventArgs> onChanged = (_, args) =>
        {
            if (args.StudocuChanged || args.SaveFolderChanged)
                DispatcherQueue.TryEnqueue(() => StudocuFolderBox.Text = AppSettingsService.Instance.StudocuSaveFolder);
        };
        s.SettingsChanged += onChanged;
        Unloaded += (_, _) => s.SettingsChanged -= onChanged;
    }

    // ─── Localization ────────────────────────────────────────────────────────

    private void ApplyLanguage()
    {
        PageTitle.Text              = L("Settings.Title");
        LangSectionHeader.Text      = L("Settings.Language");
        LanguageLabel.Text          = L("Settings.LanguageLabel");
        LanguageDesc.Text           = L("Settings.LanguageDesc");
        AppearanceSectionHeader.Text= L("Settings.Appearance");
        ThemeLabel.Text             = L("Settings.ThemeLabel");
        ThemeDesc.Text              = L("Settings.ThemeDesc");
        ThemeLightText.Text         = L("Settings.ThemeLight");
        ThemeDarkText.Text          = L("Settings.ThemeDark");
        ThemeSystemText.Text        = L("Settings.ThemeSystem");
        DownloadSectionHeader.Text  = L("Settings.Download");
        VideoFolderTitle.Text       = L("Settings.VideoFolder");
        VideoFolderDesc.Text        = L("Settings.VideoFolderDesc");
        AudioFolderTitle.Text       = L("Settings.AudioFolder");
        AudioFolderDesc.Text        = L("Settings.AudioFolderDesc");
        BrowseVideoButton.Content   = L("Settings.Browse");
        BrowseAudioButton.Content   = L("Settings.Browse");
        CookiesTitle.Text           = L("Settings.Cookies");
        CookiesDesc.Text            = L("Settings.CookiesDesc");
        ImportCookiesButton.Content = L("Settings.CookiesImport");
        DeleteCookiesButton.Content = L("Settings.CookiesDelete");
        UpdateCookiesState();
        AboutSectionHeader.Text     = L("Settings.About");

        ManagerSectionHeader.Text   = L("Settings.Manager");
        MultiConnTitle.Text         = L("Settings.MultiConn");
        MultiConnDesc.Text          = L("Settings.MultiConnDesc");
        ConnectionsTitle.Text       = L("Settings.Connections");
        ConnectionsDesc.Text        = L("Settings.ConnectionsDesc");
        ParallelTitle.Text          = L("Settings.Parallel");
        ParallelDesc.Text           = L("Settings.ParallelDesc");
        SpeedLimitTitle.Text        = L("Settings.SpeedLimit");
        SpeedLimitDesc.Text         = L("Settings.SpeedLimitDesc");
        ResumeStartupTitle.Text     = L("Settings.ResumeStartup");
        ResumeStartupDesc.Text      = L("Settings.ResumeStartupDesc");
        ClipboardTitle.Text         = L("Settings.Clipboard");
        ClipboardDesc.Text          = L("Settings.ClipboardDesc");
        SiteFoldersTitle.Text       = L("Settings.SiteFolders");
        SiteFoldersDesc.Text        = L("Settings.SiteFoldersDesc");

        StudocuSectionHeader.Text   = L("Settings.Studocu");
        StudocuFolderTitle.Text     = L("Settings.StudocuFolder");
        StudocuFolderDesc.Text      = L("Settings.StudocuFolderDesc");
        BrowseStudocuButton.Content = L("Settings.Browse");
        StudocuWaitTitle.Text       = L("Settings.StudocuWait");
        StudocuWaitDesc.Text        = L("Settings.StudocuWaitDesc");
        StudocuOpenTitle.Text       = L("Settings.StudocuOpen");
        StudocuOpenDesc.Text        = L("Settings.StudocuOpenDesc");
    }

    // ─── Studocu PDF ─────────────────────────────────────────────────────────

    private async void BrowseStudocuButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = await PickFolderAsync();
        if (folder is null) return;
        AppSettingsService.Instance.UpdateStudocuSettings(d => d.StudocuSaveFolder = folder.Path);
        StudocuFolderBox.Text = AppSettingsService.Instance.StudocuSaveFolder;
    }

    private void StudocuSetting_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading) return;
        var seconds = double.IsNaN(StudocuWaitBox.Value) ? 6 : (int)StudocuWaitBox.Value;
        AppSettingsService.Instance.UpdateStudocuSettings(d => d.StudocuPageWaitSeconds = Math.Clamp(seconds, 2, 60));
    }

    private void StudocuOpenToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        AppSettingsService.Instance.UpdateStudocuSettings(d => d.StudocuOpenWhenDone = StudocuOpenToggle.IsOn);
    }

    private static string L(string key) => LocalizationService.Get(key);

    // ─── Download manager ────────────────────────────────────────────────────

    private void DownloadSetting_Changed(object sender, RoutedEventArgs e) => SaveDownloadSettings();

    private void DownloadNumber_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args) => SaveDownloadSettings();

    private void SaveDownloadSettings()
    {
        if (_loading) return;
        static int Value(NumberBox box, int fallback) => double.IsNaN(box.Value) ? fallback : (int)box.Value;

        AppSettingsService.Instance.UpdateDownloadSettings(d =>
        {
            d.MultiConnectionEnabled = MultiConnectionToggle.IsOn;
            d.ConnectionsPerFile = Math.Clamp(Value(ConnectionsBox, 8), 1, 16);
            d.ParallelDownloads = Math.Clamp(Value(ParallelBox, 3), 1, 10);
            d.SpeedLimitKBps = Math.Max(0, Value(SpeedLimitSettingBox, 0));
            d.ResumeOnStartup = ResumeOnStartupToggle.IsOn;
            d.WatchClipboard = WatchClipboardToggle.IsOn;
            d.SiteSubfolders = SiteSubfoldersToggle.IsOn;
        });
    }

    // ─── Language toggle ─────────────────────────────────────────────────────

    private void LangRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var lang = LangEnRadio.IsChecked == true ? AppLanguage.English : AppLanguage.Vietnamese;
        LocalizationService.SetLanguage(lang);  // raises LanguageChanged → ApplyLanguage on all subscribed pages
    }

    // ─── Theme selector ──────────────────────────────────────────────────────

    private void ThemeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (sender is not RadioButton rb) return;

        var themeTag = rb.Tag as string;
        var theme = themeTag switch
        {
            "Light" => AppTheme.Light,
            "Dark"  => AppTheme.Dark,
            _       => AppTheme.System,
        };

        AppSettingsService.Instance.SetTheme(theme);  // MainWindow listens and applies ElementTheme
    }

    // ─── Folder pickers ──────────────────────────────────────────────────────

    private async void BrowseVideoButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = await PickFolderAsync();
        if (folder is null) return;
        VideoFolderBox.Text = folder.Path;
        AppSettingsService.Instance.SetVideoSaveFolder(folder.Path);
    }

    private async void BrowseAudioButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = await PickFolderAsync();
        if (folder is null) return;
        AudioFolderBox.Text = folder.Path;
        AppSettingsService.Instance.SetAudioSaveFolder(folder.Path);
    }

    /// <summary>Switches the row between "import" and "imported (encrypted) + delete" states.</summary>
    private void UpdateCookiesState()
    {
        var s = AppSettingsService.Instance;
        var has = s.HasCookies;

        ImportCookiesButton.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        DeleteCookiesButton.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        CookiesImportedStatus.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        CookiesImportedStatus.Text = L("Settings.CookiesImported")
            + (string.IsNullOrEmpty(s.CookiesSourceName) ? "" : $" · {s.CookiesSourceName}");
    }

    private async void ImportCookiesButton_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.Downloads,
        };
        picker.FileTypeFilter.Add("*"); // any file — the name doesn't matter, we read the content
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

        var file = await picker.PickSingleFileAsync();
        if (file is null) return;

        try
        {
            var text = await FileIO.ReadTextAsync(file);
            if (string.IsNullOrWhiteSpace(text))
                return; // empty file — nothing to import

            await AppSettingsService.Instance.SetCookiesDataAsync(text, file.Name);
            UpdateCookiesState();
        }
        catch (Exception ex)
        {
            var dialog = new ContentDialog
            {
                Title = L("Settings.CookiesImportError"),
                Content = ex.Message,
                CloseButtonText = L("Settings.Ok"),
                XamlRoot = XamlRoot,
            };
            await dialog.ShowAsync();
        }
    }

    private void DeleteCookiesButton_Click(object sender, RoutedEventArgs e)
    {
        AppSettingsService.Instance.ClearCookiesData();
        UpdateCookiesState();
    }

    private static async Task<StorageFolder?> PickFolderAsync()
    {
        var picker = new FolderPicker();
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        picker.FileTypeFilter.Add("*");
        return await picker.PickSingleFolderAsync().AsTask();
    }
}
