using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using y2akio.Services;

namespace y2akio.Views;

/// <summary>App window shell: title bar + sidebar (NavigationView) + page host (Frame).</summary>
public sealed partial class MainWindow : Window
{
    private const int DefaultWidth  = 580;
    private const int DefaultHeight = 800;
    private const int MinWidth      = 420;
    private const int MinHeight     = 500;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(System.IntPtr hwnd);

    private readonly Microsoft.UI.Windowing.AppWindow _appWindow;

    public MainWindow()
    {
        InitializeComponent();

        // ── Window sizing & centering ──────────────────────────────────────
        var hWnd      = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var windowId  = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hWnd);
        var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);
        _appWindow = appWindow;

        // Compact phone-like window by default; sizes are in DIPs, scaled to the monitor's DPI.
        var scale = GetDpiForWindow(hWnd) / 96.0;
        if (scale <= 0) scale = 1;
        var width  = (int)(DefaultWidth  * scale);
        var height = (int)(DefaultHeight * scale);

        var iconPath = System.IO.Path.Combine(System.AppContext.BaseDirectory, "Assets", "app.ico");
        if (System.IO.File.Exists(iconPath))
        {
            appWindow.SetIcon(iconPath);
        }

        if (appWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth  = (int)(MinWidth  * scale);
            presenter.PreferredMinimumHeight = (int)(MinHeight * scale);
        }

        var displayArea = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(
            windowId, Microsoft.UI.Windowing.DisplayAreaFallback.Primary);
        if (displayArea != null)
        {
            var work = displayArea.WorkArea;
            width  = System.Math.Min(width,  work.Width);
            height = System.Math.Min(height, work.Height);
            appWindow.MoveAndResize(new Windows.Graphics.RectInt32(
                work.X + (work.Width - width) / 2,
                work.Y + (work.Height - height) / 2,
                width, height));
        }
        else
        {
            appWindow.Resize(new Windows.Graphics.SizeInt32(width, height));
        }

        Title = "YT-DLP Media Downloader";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        // ── Download manager: restore the queue (resumes unfinished jobs), warm the tools ──
        _ = HistoryService.Instance.EnsureLoadedAsync();
        DownloadQueueService.Instance.Initialize(DispatcherQueue, AppServices.YtDlp);
        DownloadQueueService.Instance.QueueChanged += UpdateDownloadsBadge;
        UpdateDownloadsBadge();
        _ = AppServices.YtDlp.PrewarmAsync();

        // ── Clipboard link watcher (Settings → watch clipboard) ──
        ClipboardWatcher.Start();
        Activated += (_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated)
                _ = ClipboardWatcher.CheckAsync();
        };

        // ── Default page ───────────────────────────────────────────────────
        ContentFrame.Navigate(typeof(HomePage));

        // ── Theme: apply saved preference, then react to changes made in SettingsPage ──
        // "System" theme can also flip when Windows switches light/dark, so follow ActualTheme too.
        if (Content is FrameworkElement themeRoot)
            themeRoot.ActualThemeChanged += (_, _) => UpdateCaptionButtons();
        ApplyTheme(AppSettingsService.Instance.Theme);
        AppSettingsService.Instance.SettingsChanged += (_, args) =>
        {
            if (args.ThemeChanged)
                DispatcherQueue.TryEnqueue(() => ApplyTheme(AppSettingsService.Instance.Theme));
        };

        // ── Popups (ComboBox drop-downs, flyouts) otherwise open with a stuck busy cursor ──
        y2akio.Helpers.PopupCursorFix.Install();

        // ── Security: never leave the decrypted cookies.txt behind after the window closes ──
        Closed += (_, _) =>
        {
            // Stops running downloads (kills yt-dlp) and saves the queue; they resume next start.
            DownloadQueueService.Instance.Shutdown();
            AppSettingsService.Instance.CleanupCookiesFile();
            y2akio.Helpers.PopupCursorFix.Uninstall();
        };
    }

    // ─── Theme helper ────────────────────────────────────────────────────────

    private void ApplyTheme(AppTheme theme)
    {
        if (Content is not FrameworkElement root) return;
        root.RequestedTheme = theme switch
        {
            AppTheme.Light => ElementTheme.Light,
            AppTheme.Dark  => ElementTheme.Dark,
            _              => ElementTheme.Default,   // follows Windows system setting
        };
        UpdateCaptionButtons();
    }

    /// <summary>
    /// Minimize / maximize / close are drawn by Windows, not XAML, so they don't follow the app's
    /// RequestedTheme. Without this, a dark app on a light Windows shows dark glyphs on a dark bar.
    /// </summary>
    private void UpdateCaptionButtons()
    {
        if (Content is not FrameworkElement root) return;
        var titleBar = _appWindow.TitleBar;
        var dark = root.ActualTheme == ElementTheme.Dark;

        Windows.UI.Color Argb(byte a, byte r, byte g, byte b) => Windows.UI.Color.FromArgb(a, r, g, b);
        byte fg = dark ? (byte)0xFF : (byte)0x00;

        titleBar.ButtonBackgroundColor         = Microsoft.UI.Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        titleBar.ButtonForegroundColor         = Argb(0xFF, fg, fg, fg);
        titleBar.ButtonInactiveForegroundColor = Argb(0x80, fg, fg, fg);
        titleBar.ButtonHoverForegroundColor    = Argb(0xFF, fg, fg, fg);
        titleBar.ButtonHoverBackgroundColor    = Argb(0x1A, fg, fg, fg);
        titleBar.ButtonPressedForegroundColor  = Argb(0xFF, fg, fg, fg);
        titleBar.ButtonPressedBackgroundColor  = Argb(0x33, fg, fg, fg);
    }

    /// <summary>Number of running + waiting downloads on the sidebar item.</summary>
    private void UpdateDownloadsBadge()
    {
        var pending = DownloadQueueService.Instance.PendingCount;
        NavDownloadsItem.InfoBadge = pending > 0 ? new InfoBadge { Value = pending } : null;
    }

    // ─── Navigation ──────────────────────────────────────────────────────────

    private void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.IsSettingsInvoked)
        {
            if (ContentFrame.CurrentSourcePageType != typeof(SettingsPage))
                ContentFrame.Navigate(typeof(SettingsPage));
            return;
        }

        if (args.InvokedItemContainer?.Tag is not string tag) return;

        switch (tag)
        {
            case "home":
                if (ContentFrame.CurrentSourcePageType != typeof(HomePage))
                    ContentFrame.Navigate(typeof(HomePage));
                break;
            case "downloads":
                if (ContentFrame.CurrentSourcePageType != typeof(DownloadsPage))
                    ContentFrame.Navigate(typeof(DownloadsPage));
                break;
            case "imageResize":
                if (ContentFrame.CurrentSourcePageType != typeof(ImageResizePage))
                    ContentFrame.Navigate(typeof(ImageResizePage));
                break;
            case "compress":
                if (ContentFrame.CurrentSourcePageType != typeof(MediaCompressPage))
                    ContentFrame.Navigate(typeof(MediaCompressPage));
                break;
            case "studocu":
                if (ContentFrame.CurrentSourcePageType != typeof(StudocuPage))
                    ContentFrame.Navigate(typeof(StudocuPage));
                break;
        }
    }
}
