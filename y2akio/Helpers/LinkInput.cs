using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace y2akio.Helpers;

/// <summary>Turns what the user pasted into a link the rest of the app can rely on.</summary>
public static class LinkInput
{
    private static readonly Regex UrlRegex = new(@"https?://[^\s<>""“”]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex BareDomainRegex = new(@"^(?:[a-z0-9-]+\.)+[a-z]{2,}(?::\d+)?(?:[/?#]\S*)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Mirror domains people paste from chat apps; they redirect to the same post on x.com.</summary>
    private static readonly string[] XMirrors = { "fxtwitter.com", "vxtwitter.com", "fixupx.com", "fixvx.com", "twittpr.com" };

    /// <summary>
    /// The first web link in <paramref name="text"/> (a share text may surround it, or <c>https://</c> may be missing),
    /// escaped so it is safe on a command line; null when there is none.
    /// </summary>
    public static string? Normalize(string? text)
    {
        text = text?.Trim() ?? "";
        if (text.Length == 0) return null;

        string candidate;
        if (UrlRegex.Match(text) is { Success: true } match) candidate = TrimTrailingPunctuation(match.Value);
        else if (BareDomainRegex.IsMatch(text)) candidate = "https://" + text;
        else return null;

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || uri.Host.Length == 0)
        {
            return null;
        }

        var host = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
        if (XMirrors.Contains(host, StringComparer.OrdinalIgnoreCase))
            uri = new UriBuilder(uri) { Scheme = "https", Host = "x.com", Port = -1 }.Uri;

        // AbsoluteUri percent-encodes quotes and spaces; nothing in it can end the quoted argument early.
        return uri.AbsoluteUri.Replace("\"", "%22");
    }

    /// <summary>"see https://x.com/a/status/1)." → without the sentence's own punctuation. Balanced brackets are part of the link.</summary>
    private static string TrimTrailingPunctuation(string url)
    {
        while (url.Length > 0)
        {
            var last = url[^1];
            var open = last switch { ')' => '(', ']' => '[', '}' => '{', _ => '\0' };
            var trim = open != '\0'
                ? url.Count(c => c == last) > url.Count(c => c == open)
                : ".,;:!'…".Contains(last);
            if (!trim) break;
            url = url[..^1];
        }
        return url;
    }
}
