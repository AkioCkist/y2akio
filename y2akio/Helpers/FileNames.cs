using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace y2akio.Helpers;

/// <summary>File names for saved media: always valid on Windows, never longer than Explorer can open, never overwriting.</summary>
public static class FileNames
{
    /// <summary>Longest full path classic Windows programs (Explorer included) can open.</summary>
    private const int MaxPath = 259;

    // The look-alikes yt-dlp uses on Windows, so names stay readable: "What? 1/2" → "What？ 1⧸2".
    private static readonly Dictionary<char, char> LookAlikes = new()
    {
        ['"'] = '＂', ['*'] = '＊', [':'] = '：', ['<'] = '＜', ['>'] = '＞', ['?'] = '？', ['|'] = '｜', ['/'] = '⧸', ['\\'] = '⧹',
    };

    private static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>A valid name of at most <paramref name="maxLength"/> characters without extension; "file" when nothing is left.</summary>
    public static string Sanitize(string? name, int maxLength = 180)
    {
        var sb = new StringBuilder(name?.Length ?? 0);
        foreach (var c in name ?? "")
        {
            if (LookAlikes.TryGetValue(c, out var replacement)) sb.Append(replacement);
            else if (char.IsControl(c) || c is '\u2028' or '\u2029') { if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' '); }
            else sb.Append(c);
        }

        // Windows drops trailing dots and spaces silently, which would make the saved path point nowhere.
        var result = Truncate(sb.ToString().Trim(), maxLength).TrimEnd(' ', '.');
        if (result.Length == 0) return "file";
        var firstDot = result.IndexOf('.');
        return DeviceNames.Contains(firstDot < 0 ? result : result[..firstDot].TrimEnd()) ? "_" + result : result;
    }

    /// <summary>
    /// Room for a name (without extension) in <paramref name="folder"/> so that the full path, a " (99)" and an
    /// extension such as ".zh-Hans.srt" still fit the classic path limit.
    /// </summary>
    public static int MaxStemLength(string folder) =>
        Math.Clamp(MaxPath - Path.GetFullPath(folder).Length - 1 - " (99)".Length - ".zh-Hans.srt".Length, 24, 180);

    /// <summary>Cuts between user-perceived characters, so an emoji or a Vietnamese letter is never split in half.</summary>
    private static string Truncate(string text, int maxLength)
    {
        if (text.Length <= maxLength) return text;
        var end = 0;
        while (end < text.Length)
        {
            var next = StringInfo.GetNextTextElementLength(text, end);
            if (end + next > maxLength) break;
            end += next;
        }
        return text[..end];
    }

    /// <summary><paramref name="path"/>, or "name (2).ext", "name (3).ext", ... when it is taken.</summary>
    public static string Free(string path)
    {
        var candidate = path;
        for (var i = 2; File.Exists(candidate) || Directory.Exists(candidate); i++) candidate = Numbered(path, i);
        return candidate;
    }

    /// <summary>Moves a finished file to a free name and returns that name. Two downloads finishing at once cannot overwrite each other.</summary>
    public static string MoveToFree(string source, string target)
    {
        for (var attempt = 1; ; attempt++)
        {
            var free = Free(target);
            try
            {
                File.Move(source, free, overwrite: false);
                return free;
            }
            catch (IOException) when (attempt < 20 && File.Exists(source))
            {
                // Someone took the name in between, or a virus scanner still holds the new file.
                Thread.Sleep(File.Exists(free) ? 1 : 150);
            }
        }
    }

    private static string Numbered(string path, int number) =>
        Path.Combine(Path.GetDirectoryName(path) ?? "", $"{Path.GetFileNameWithoutExtension(path)} ({number}){Path.GetExtension(path)}");
}
