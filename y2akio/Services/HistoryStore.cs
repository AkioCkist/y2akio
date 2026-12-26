using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using y2akio.Helpers;
using y2akio.Models;

namespace y2akio.Services;

/// <summary>Persists the "Download History" list to a small JSON file in LocalAppData.</summary>
public class HistoryStore
{
    private readonly string _filePath = AppPaths.File("history.json");
    private readonly SemaphoreSlim _writing = new(1, 1);

    public async Task<List<DownloadHistoryItem>> LoadAsync()
    {
        if (!File.Exists(_filePath)) return new List<DownloadHistoryItem>();

        try
        {
            await using var stream = File.OpenRead(_filePath);
            var items = await JsonSerializer.DeserializeAsync(stream, AppJsonContext.Default.ListDownloadHistoryItem);
            return items ?? new List<DownloadHistoryItem>();
        }
        catch
        {
            AppPaths.KeepUnreadable(_filePath);
            return new List<DownloadHistoryItem>(); // corrupted/old file — start fresh rather than crash
        }
    }

    /// <summary>Saves one at a time: several downloads can finish in the same moment.</summary>
    public async Task SaveAsync(IEnumerable<DownloadHistoryItem> items)
    {
        var snapshot = items.ToList();
        await _writing.WaitAsync();
        try
        {
            await Task.Run(() => AppPaths.WriteAtomically(_filePath, JsonSerializer.Serialize(snapshot, AppJsonContext.Default.ListDownloadHistoryItem)));
        }
        finally
        {
            _writing.Release();
        }
    }
}
