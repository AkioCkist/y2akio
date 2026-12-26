using System;
using Microsoft.UI.Xaml.Media.Imaging;

namespace y2akio.Helpers;

/// <summary>Converts a thumbnail URL string into a BitmapImage for x:Bind in a DataTemplate.</summary>
public static class ThumbnailHelper
{
    /// <summary>For playlist rows (120 wide, up to 200% scaling).</summary>
    public static BitmapImage? ToBitmap(string? url) => ToBitmap(url, 240);

    /// <summary>Decoded at the size it is shown: a full-size thumbnail takes 4 MB of memory, times every playlist row.</summary>
    public static BitmapImage? ToBitmap(string? url, int width)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return null;
        return new BitmapImage { DecodePixelWidth = width, UriSource = uri };
    }
}
