using System.Text.Json;
using y2akio.Helpers;
using y2akio.Models;
using y2akio.Services;

namespace y2akio.Tests;

/// <summary>The app's own files: written and read back under the release build's JSON rules.</summary>
public class StorageTests
{
    [Fact]
    public async Task History_survives_a_restart_and_an_unreadable_file_is_kept()
    {
        var store = new HistoryStore();
        await Task.WhenAll(Enumerable.Range(1, 10).Select(n => store.SaveAsync(Enumerable.Range(0, 3).Select(i => new DownloadHistoryItem { Title = "Đường 🍬", FilePath = $"{i}.mp4" }))));
        var loaded = await new HistoryStore().LoadAsync();
        Assert.Equal(3, loaded.Count);
        Assert.Equal("Đường 🍬", loaded[0].Title);

        File.WriteAllText(AppPaths.File("history.json"), "{ broken");
        Assert.Empty(await new HistoryStore().LoadAsync());
        Assert.Equal("{ broken", File.ReadAllText(AppPaths.File("history.json.bak")));
    }

    [Fact]
    public void Files_from_the_previous_version_can_be_read()
    {
        var settings = JsonSerializer.Deserialize("""{"Language":1,"Theme":2,"VideoSaveFolder":"D:\\v","ConnectionsPerFile":16}""", AppJsonContext.Default.AppSettingsData)!;
        Assert.Equal(AppLanguage.Vietnamese, settings.Language);
        Assert.Equal(16, settings.ConnectionsPerFile);
        Assert.Equal(3, settings.ParallelDownloads); // missing in the file: default

        var history = JsonSerializer.Deserialize("""[{"Title":"a","Kind":2,"FilePath":"b","KindGlyph":"x","Subtitle":"y"}]""", AppJsonContext.Default.ListDownloadHistoryItem)!;
        Assert.Equal(MediaKind.Image, history[0].Kind);
    }

    [Fact]
    public void Queue_keeps_what_a_resumed_job_needs_but_no_megabytes_of_analysis()
    {
        var request = new DownloadRequest { Url = "u", Kind = MediaKind.Video, SaveFolder = "f", InfoJson = new string('x', 1000), CookiesPath = "secret" };
        var json = JsonSerializer.Serialize(new List<DownloadJobRecord> { new() { Request = request } }, DownloadQueueJsonContext.Default.ListDownloadJobRecord);
        Assert.DoesNotContain("xxxx", json);
        Assert.DoesNotContain("secret", json);
        var back = JsonSerializer.Deserialize(json, DownloadQueueJsonContext.Default.ListDownloadJobRecord)![0].Request!;
        Assert.Equal(YtDlpService.WorkFolderOf(request), YtDlpService.WorkFolderOf(back));
    }

    [Fact]
    public async Task Every_run_gets_its_own_cookie_file_and_none_stays()
    {
        var folder = Directory.CreateDirectory(AppPaths.DataDir).FullName;
        File.WriteAllText(Path.Combine(folder, "cookies-left-by-a-crash.txt"), "secret");
        AppSettingsService.Instance.CleanupCookiesFile();
        Assert.Empty(Directory.GetFiles(folder, "cookies*"));
        Assert.Equal("", await AppSettingsService.Instance.AcquireCookiesFileAsync()); // nothing imported
    }

    [Fact]
    public void The_notification_shortcut_can_be_created_without_built_in_COM()
    {
        // Release builds are configured like this test project; the old code stopped with "Built-in COM has been disabled" there.
        Assert.True(AppContext.TryGetSwitch("System.Runtime.InteropServices.BuiltInComInterop.IsSupported", out var builtIn) && !builtIn);
        using var folder = new TempFolder();
        var shortcut = folder.File("Tên có dấu.lnk");
        ShortcutHelper.Create(shortcut, @"C:\Windows\System32\notepad.exe", "Y2Akio.Test.Id");
        var content = System.Text.Encoding.Unicode.GetString(File.ReadAllBytes(shortcut));
        var shifted = System.Text.Encoding.Unicode.GetString(File.ReadAllBytes(shortcut)[1..]);
        Assert.True(content.Contains("Y2Akio.Test.Id") || shifted.Contains("Y2Akio.Test.Id"));
        Assert.True(content.Contains("notepad.exe") || shifted.Contains("notepad.exe"));
    }
}
