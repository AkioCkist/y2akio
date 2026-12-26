using System.IO.Compression;
using y2akio.Models;
using y2akio.Services;

namespace y2akio.Tests;

/// <summary>Saving photo posts: complete, partial and repeated saves against a local server.</summary>
public class GallerySaveTests : IDisposable
{
    private static readonly byte[] Jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }.Concat(TestFileServer.RandomData(200_000, 1)).ToArray();
    private static readonly byte[] Movie = TestFileServer.RandomData(3_000_000, 2);

    private readonly TestFileServer _server = new(Jpeg);
    private readonly TempFolder _folder = new();

    public GallerySaveTests()
    {
        _server.ContentTypes["/login"] = "text/html";
        _server.Files["/movie"] = Movie;
    }

    public void Dispose() { _server.Dispose(); _folder.Dispose(); }

    private MediaGalleryPost Post(params string[][] urls) => new()
    {
        Source = "X", Id = "1", Author = "someone",
        Items = urls.Select((u, i) => new MediaGalleryItem
        {
            Index = i + 1, Urls = u.Select(p => _server.BaseUrl + p).ToList(), IsVideo = u[0] == "movie",
        }).ToList(),
    };

    private Task<MediaGalleryService.SaveResult> Save(MediaGalleryPost post, bool zip = false) =>
        MediaGalleryService.SaveAsync(post, post.Items, _folder.Path, zip);

    [Fact]
    public async Task Photos_and_videos_are_saved_completely()
    {
        var result = await Save(Post(new[] { "a" }, new[] { "movie" }, new[] { "b" }));
        Assert.Equal(3, result.Saved);
        Assert.Empty(result.Failed);
        Assert.Equal(new[] { "someone_1_01.jpg", "someone_1_02.mp4", "someone_1_03.jpg" },
            Directory.GetFiles(result.Folder).Select(Path.GetFileName).Order());
        Assert.Equal(Movie, File.ReadAllBytes(Path.Combine(result.Folder, "someone_1_02.mp4")));
        Assert.Equal(Jpeg, File.ReadAllBytes(Path.Combine(result.Folder, "someone_1_03.jpg")));
    }

    [Fact]
    public async Task Saving_again_keeps_the_first_files()
    {
        var first = await Save(Post(new[] { "a" }));
        File.WriteAllText(first.Path, "edited by the user");
        var second = await Save(Post(new[] { "a" }));
        Assert.Equal("edited by the user", File.ReadAllText(first.Path));
        Assert.Equal(Jpeg, File.ReadAllBytes(second.Path));
    }

    [Fact]
    public async Task One_missing_photo_does_not_lose_the_others()
    {
        _server.Faults = r => r.PathAndQuery.Contains("gone") ? new Fault(Status: 404) : null;
        var result = await Save(Post(new[] { "a" }, new[] { "gone" }, new[] { "b" }));
        Assert.Equal(2, result.Saved);
        Assert.Equal(2, Assert.Single(result.Failed).Item.Index);
    }

    [Fact]
    public async Task Nothing_reachable_reports_the_reason()
    {
        _server.Faults = _ => new Fault(Status: 404);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Save(Post(new[] { "a" }, new[] { "b" })));
        Assert.Contains("404", ex.Message);
        Assert.Empty(Directory.GetFiles(_folder.Path, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Mirror_is_used_when_the_first_address_fails_or_serves_a_web_page()
    {
        _server.Faults = r => r.PathAndQuery.Contains("gone") ? new Fault(Status: 403) : null;
        var result = await Save(Post(new[] { "gone", "login", "good" }));
        Assert.Equal(Jpeg, File.ReadAllBytes(result.Path));
    }

    [Fact]
    public async Task Zip_holds_every_item_and_leaves_no_temporary_files()
    {
        var result = await Save(Post(new[] { "a" }, new[] { "movie" }), zip: true);
        Assert.Equal(new[] { "someone_1.zip" }, Directory.GetFiles(_folder.Path).Select(Path.GetFileName));
        using var zip = ZipFile.OpenRead(result.Path);
        Assert.Equal(new[] { "someone_1_01.jpg", "someone_1_02.mp4" }, zip.Entries.Select(e => e.Name));
        Assert.Equal(Movie.Length, zip.Entries[1].Length);
    }

    [Fact]
    public async Task Tile_and_save_share_one_download()
    {
        _server.Faults = _ => new Fault(DelayPerChunkMs: 10);
        var post = Post(new[] { "a" });
        var tile = MediaGalleryService.GetPhotoBytesAsync(post.Items[0], null);
        await Save(post);
        await tile;
        Assert.Equal(1, _server.Requests);
    }

    [Fact]
    public async Task Cancelling_cleans_up()
    {
        _server.Faults = _ => new Fault(DelayPerChunkMs: 50);
        using var cts = new CancellationTokenSource(300);
        var post = Post(new[] { "movie" });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => MediaGalleryService.SaveAsync(post, post.Items, _folder.Path, false, ct: cts.Token));
        Assert.Empty(Directory.GetFiles(_folder.Path, "*", SearchOption.AllDirectories));
    }
}
