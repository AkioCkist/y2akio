using System.Text;
using y2akio.Helpers;
using y2akio.Models;
using y2akio.Services;

namespace y2akio.Tests;

public class LinkAndNameTests
{
    [Theory]
    [InlineData("https://x.com/a/status/1?s=20", "https://x.com/a/status/1?s=20")]
    [InlineData("  x.com/a/status/1 ", "https://x.com/a/status/1")]
    [InlineData("Xem video này nè https://vt.tiktok.com/ZS1/ hay lắm", "https://vt.tiktok.com/ZS1/")]
    [InlineData("(see https://www.youtube.com/watch?v=abc).", "https://www.youtube.com/watch?v=abc")]
    [InlineData("https://en.wikipedia.org/wiki/A_(b)", "https://en.wikipedia.org/wiki/A_(b)")]
    [InlineData("https://fxtwitter.com/a/status/1", "https://x.com/a/status/1")]
    [InlineData("https://www.vxtwitter.com/a/status/1", "https://x.com/a/status/1")]
    public void Pasted_text_becomes_a_link(string input, string expected) => Assert.Equal(expected, LinkInput.Normalize(input));

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("just some words")]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("--exec calc")]
    public void Other_text_is_refused(string? input) => Assert.Null(LinkInput.Normalize(input));

    [Fact]
    public void A_link_cannot_break_out_of_the_command_line()
    {
        var link = LinkInput.Normalize("https://example.com/?a=\" --exec calc \"");
        Assert.DoesNotContain('"', link!);
        Assert.DoesNotContain(' ', link!);
    }

    [Theory]
    [InlineData("What? 1/2: \"yes\"", "What？ 1⧸2： ＂yes＂")]
    [InlineData("line one\nline two", "line one line two")]
    [InlineData("dots...", "dots")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("  ", "file")]
    [InlineData("Đường về 🍬", "Đường về 🍬")]
    public void Titles_become_valid_names(string title, string expected) => Assert.Equal(expected, FileNames.Sanitize(title));

    [Fact]
    public void Long_names_are_cut_between_characters()
    {
        var name = FileNames.Sanitize(string.Concat(Enumerable.Repeat("👨‍👩‍👧", 100)), 50);
        Assert.True(name.Length <= 50);
        Assert.True(name.Length % "👨‍👩‍👧".Length == 0);
        Assert.Equal(name, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(name)));
    }

    [Fact]
    public async Task Files_finishing_at_once_never_replace_each_other()
    {
        using var folder = new TempFolder();
        var target = folder.File("clip.mp4");
        var saved = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() =>
        {
            var source = folder.File($"part{i}");
            File.WriteAllText(source, i.ToString());
            return FileNames.MoveToFree(source, target);
        })));
        Assert.Equal(12, saved.Distinct().Count());
        Assert.Equal(Enumerable.Range(0, 12), saved.Select(p => int.Parse(File.ReadAllText(p))).Order());
        Assert.Contains(folder.File("clip (2).mp4"), saved);
    }

    // ─── X posts ─────────────────────────────────────────────────────────────

    private static string Tweet(string media, string wrapStart = "", string wrapEnd = "") =>
        """{"data":{"tweetResult":{"result":""" + wrapStart
        + """{"__typename":"Tweet","rest_id":"1","core":{"user_results":{"result":{"core":{"screen_name":"someone","name":"Some One"}}}},"""
        + """ "legacy":{"full_text":"hello https://t.co/abc","extended_entities":{"media":[""" + media + "]}}}" + wrapEnd + "}}}";

    private static string Photo(int n) =>
        """{"type":"photo","media_url_https":"https://pbs.twimg.com/media/PNN.jpg","original_info":{"width":1200,"height":1600}}""".Replace("NN", n.ToString());

    private const string Video = """{"type":"video","media_url_https":"https://pbs.twimg.com/v.jpg","video_info":{"variants":[{"content_type":"video/mp4","bitrate":832000,"url":"https://video.twimg.com/a.mp4"},{"content_type":"video/mp4","bitrate":2176000,"url":"https://video.twimg.com/b.mp4"}]}}""";

    [Fact]
    public void X_photo_post_lists_every_photo_in_original_quality()
    {
        var post = XPostService.ParseGuestPost(Tweet(string.Join(",", Enumerable.Range(1, 7).Select(Photo))), "1")!;
        Assert.Equal(7, post.Items.Count);
        Assert.Equal("someone", post.Author);
        Assert.Equal("hello", post.Title);
        Assert.All(post.Items, i => Assert.Contains("name=orig", i.Urls[0]));
        Assert.Equal("1200×1600", post.Items[0].SizeDisplay);
    }

    [Fact]
    public void X_post_behind_a_visibility_notice_still_works() =>
        Assert.Single(XPostService.ParseGuestPost(Tweet(Photo(1), "{\"__typename\":\"TweetWithVisibilityResults\",\"tweet\":", "}"), "1")!.Items);

    [Fact]
    public void X_mixed_post_keeps_the_best_video()
    {
        var post = XPostService.ParseGuestPost(Tweet(Photo(1) + "," + Video), "1")!;
        Assert.True(post.Items[1].IsVideo);
        Assert.Equal("https://video.twimg.com/b.mp4", post.Items[1].Urls[0]);
    }

    [Theory]
    [InlineData("""{"data":{"tweetResult":{}}}""")]
    [InlineData("""{"data":{"tweetResult":{"result":{"__typename":"TweetTombstone"}}}}""")]
    [InlineData("""{"data":{"tweetResult":{"result":{"__typename":"TweetUnavailable","reason":"Protected"}}}}""")]
    [InlineData("""{"errors":[{"message":"x"}]}""")]
    public void X_withheld_posts_give_nothing(string json) => Assert.Null(XPostService.ParseGuestPost(json, "1"));

    [Fact]
    public void X_video_posts_are_left_to_yt_dlp() => Assert.Null(XPostService.ParseGuestPost(Tweet(Video), "1"));
}
