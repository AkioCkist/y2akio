using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using y2akio.Helpers;

namespace y2akio.Services;

public enum AppLanguage { English, Vietnamese }
public enum AppTheme { System, Light, Dark }

public class AppSettingsChangedEventArgs : EventArgs
{
    public bool ThemeChanged { get; init; }
    public bool LanguageChanged { get; init; }
    public bool SaveFolderChanged { get; init; }
    public bool CookiesChanged { get; init; }
    public bool DownloadSettingsChanged { get; init; }
    public bool StudocuChanged { get; init; }
}

/// <summary>
/// Singleton that persists user preferences (language, theme, save folders) in a JSON file under
/// %LocalAppData%\Y2Akio\settings.json so they survive restarts.
/// NOTE: storage is file-based on purpose — <c>Windows.Storage.ApplicationData</c> requires an
/// MSIX package identity and throws in this unpackaged app.
/// </summary>
public class AppSettingsService
{
    private static AppSettingsService? _instance;
    public static AppSettingsService Instance => _instance ??= new();

    private static readonly string SettingsPath = AppPaths.File("settings.json");

    private AppSettingsData _data = new();

    public event EventHandler<AppSettingsChangedEventArgs>? SettingsChanged;

    public AppLanguage Language { get => _data.Language; private set => _data.Language = value; }
    public AppTheme    Theme    { get => _data.Theme;    private set => _data.Theme = value; }
    public string VideoSaveFolder { get => _data.VideoSaveFolder; private set => _data.VideoSaveFolder = value; }
    public string AudioSaveFolder { get => _data.AudioSaveFolder; private set => _data.AudioSaveFolder = value; }
    public bool HasCookies => !string.IsNullOrWhiteSpace(_data.CookiesEncrypted);

    // ── Download engine / manager ──
    public bool MultiConnectionEnabled => _data.MultiConnectionEnabled;
    public int ConnectionsPerFile => Math.Clamp(_data.ConnectionsPerFile, 1, 16);
    public int ParallelDownloads => Math.Clamp(_data.ParallelDownloads, 1, 10);
    public int SpeedLimitKBps => Math.Max(0, _data.SpeedLimitKBps);
    public bool ResumeOnStartup => _data.ResumeOnStartup;
    public bool WatchClipboard => _data.WatchClipboard;
    public bool SiteSubfolders => _data.SiteSubfolders;

    /// <summary>Updates one or more download-manager settings, then saves and notifies once.</summary>
    public void UpdateDownloadSettings(Action<AppSettingsData> change)
    {
        change(_data);
        Save();
        SettingsChanged?.Invoke(this, new AppSettingsChangedEventArgs { DownloadSettingsChanged = true });
    }

    // ── Studocu PDF ──
    /// <summary>Where Studocu PDFs are saved: their own folder, or the video folder when none is set.</summary>
    public string StudocuSaveFolder =>
        string.IsNullOrWhiteSpace(_data.StudocuSaveFolder) ? VideoSaveFolder : _data.StudocuSaveFolder;
    /// <summary>How long to wait for Studocu to render one page before moving on (seconds).</summary>
    public int StudocuPageWaitSeconds => Math.Clamp(_data.StudocuPageWaitSeconds, 2, 60);
    public bool StudocuOpenWhenDone => _data.StudocuOpenWhenDone;

    /// <summary>Updates one or more Studocu PDF settings, then saves and notifies once.</summary>
    public void UpdateStudocuSettings(Action<AppSettingsData> change)
    {
        change(_data);
        Save();
        SettingsChanged?.Invoke(this, new AppSettingsChangedEventArgs { StudocuChanged = true });
    }

    public string CookiesSourceName => _data.CookiesSourceName ?? "";

    private AppSettingsService()
    {
        var downloads = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + @"\Downloads";

        try
        {
            if (File.Exists(SettingsPath))
            {
                var loaded = JsonSerializer.Deserialize(File.ReadAllText(SettingsPath), AppJsonContext.Default.AppSettingsData);
                if (loaded != null) _data = loaded;
            }
        }
        catch
        {
            AppPaths.KeepUnreadable(SettingsPath); // corrupt → fall back to defaults
        }

        if (string.IsNullOrWhiteSpace(VideoSaveFolder)) VideoSaveFolder = downloads;
        if (string.IsNullOrWhiteSpace(AudioSaveFolder)) AudioSaveFolder = downloads;

        // A crash can leave a decrypted cookie file behind; nothing is using one yet at this point.
        CleanupCookiesFile();
    }

    private void Save()
    {
        try
        {
            AppPaths.WriteAtomically(SettingsPath, JsonSerializer.Serialize(_data, AppJsonContext.Default.AppSettingsData));
        }
        catch
        {
            // Settings persistence is best-effort; never crash over it.
        }
    }

    public void SetLanguage(AppLanguage language)
    {
        Language = language;
        Save();
        SettingsChanged?.Invoke(this, new AppSettingsChangedEventArgs { LanguageChanged = true });
    }

    public void SetTheme(AppTheme theme)
    {
        Theme = theme;
        Save();
        SettingsChanged?.Invoke(this, new AppSettingsChangedEventArgs { ThemeChanged = true });
    }

    public void SetVideoSaveFolder(string path)
    {
        VideoSaveFolder = path;
        Save();
        SettingsChanged?.Invoke(this, new AppSettingsChangedEventArgs { SaveFolderChanged = true });
    }

    public void SetAudioSaveFolder(string path)
    {
        AudioSaveFolder = path;
        Save();
        SettingsChanged?.Invoke(this, new AppSettingsChangedEventArgs { SaveFolderChanged = true });
    }

    /// <summary>
    /// Encrypts the imported cookies.txt content (DPAPI, current Windows user only) and persists
    /// the blob. Plaintext is never written to settings.json.
    /// </summary>
    public async Task SetCookiesDataAsync(string plaintext, string sourceName)
    {
        if (string.IsNullOrWhiteSpace(plaintext))
        {
            ClearCookiesData();
            return;
        }

        _data.CookiesEncrypted = await CookiesProtector.ProtectAsync(plaintext);
        _data.CookiesSourceName = sourceName ?? "";
        Save();
        SettingsChanged?.Invoke(this, new AppSettingsChangedEventArgs { CookiesChanged = true });
    }

    /// <summary>Removes the imported cookie data and any decrypted temp file. State resets to "not imported".</summary>
    public void ClearCookiesData()
    {
        _data.CookiesEncrypted = "";
        _data.CookiesSourceName = "";
        CleanupCookiesFile();
        Save();
        SettingsChanged?.Invoke(this, new AppSettingsChangedEventArgs { CookiesChanged = true });
    }

    /// <summary>Decrypts the stored blob, or null when there is nothing / decryption fails (other user, other machine).</summary>
    public async Task<string?> DecryptCookiesAsync() =>
        HasCookies ? await CookiesProtector.UnprotectAsync(_data.CookiesEncrypted) : null;

    /// <summary>
    /// Writes the decrypted cookies to a file for one yt-dlp run and returns its path ("" = no cookies).
    /// Hand it back with <see cref="ReleaseCookiesFile"/>. Every run gets its own copy, because yt-dlp rewrites
    /// the file when it exits: with a shared one, parallel downloads read half-written cookies.
    /// It lives in the app's own data folder, not in TEMP.
    /// </summary>
    public async Task<string> AcquireCookiesFileAsync()
    {
        var plain = await DecryptCookiesAsync();
        if (string.IsNullOrWhiteSpace(plain)) return "";

        var path = AppPaths.File($"{CookiesFilePrefix}{Guid.NewGuid():N}.txt");
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            await File.WriteAllTextAsync(path, plain);
            return path;
        }
        catch
        {
            ReleaseCookiesFile(path);
            return "";
        }
    }

    /// <summary>Deletes a file from <see cref="AcquireCookiesFileAsync"/> ("" is fine).</summary>
    public void ReleaseCookiesFile(string path)
    {
        if (path.Length == 0) return;
        try { File.Delete(path); } catch { /* CleanupCookiesFile gets it at the latest on the next start */ }
    }

    /// <summary>Deletes every plaintext cookie file so nothing sensitive lingers on disk.</summary>
    public void CleanupCookiesFile()
    {
        try
        {
            if (!Directory.Exists(AppPaths.DataDir)) return;
            foreach (var file in Directory.EnumerateFiles(AppPaths.DataDir, "cookies*.txt")) ReleaseCookiesFile(file);
        }
        catch { /* best-effort */ }
    }

    private const string CookiesFilePrefix = "cookies-";
}

/// <summary>Serializable settings payload. Enum values serialize as strings (System.Text.Json default).</summary>
public class AppSettingsData
{
    public AppLanguage Language { get; set; } = AppLanguage.English;
    public AppTheme    Theme    { get; set; } = AppTheme.System;
    public string VideoSaveFolder { get; set; } = "";
    public string AudioSaveFolder { get; set; } = "";
    public string CookiesEncrypted { get; set; } = "";   // base64 DPAPI blob — never plaintext
    public string CookiesSourceName { get; set; } = "";  // just the filename, for display

    // Download engine / manager
    public bool MultiConnectionEnabled { get; set; } = true; // IDM-style segmented engine for plain HTTP formats
    public int ConnectionsPerFile { get; set; } = 8;
    public int ParallelDownloads { get; set; } = 3;
    public int SpeedLimitKBps { get; set; }                  // 0 = unlimited
    public bool ResumeOnStartup { get; set; } = true;
    public bool WatchClipboard { get; set; }
    public bool SiteSubfolders { get; set; }

    // Studocu PDF
    public string StudocuSaveFolder { get; set; } = "";     // "" = use the video save folder
    public int StudocuPageWaitSeconds { get; set; } = 6;
    public bool StudocuOpenWhenDone { get; set; }
}
