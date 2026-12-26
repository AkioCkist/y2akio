using System;
using System.IO;

namespace y2akio.Helpers;

/// <summary>Where the app keeps its own data (settings, history, queue).</summary>
internal static class AppPaths
{
    /// <summary>
    /// <c>%LocalAppData%\Y2Akio</c>, or the folder in the <c>Y2AKIO_DATA_DIR</c> environment variable: tests and
    /// a second instance must not write into the real settings, history and queue.
    /// </summary>
    public static string DataDir { get; } = Custom ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Y2Akio");

    /// <summary>True for such a side-by-side instance: it must not register itself with Windows in place of the real app.</summary>
    public static bool IsCustom => Custom is not null;

    private static string? Custom =>
        Environment.GetEnvironmentVariable("Y2AKIO_DATA_DIR") is { Length: > 0 } custom ? Path.GetFullPath(custom) : null;

    public static string File(string name) => Path.Combine(DataDir, name);

    /// <summary>Copies a file that could not be read to "name.bak", before the app writes a new one over it.</summary>
    public static void KeepUnreadable(string path)
    {
        try { System.IO.File.Copy(path, path + ".bak", overwrite: true); } catch { /* best-effort */ }
    }

    /// <summary>Writes through a temp file and a rename, so a crash or a full disk never leaves a half-written file.</summary>
    public static void WriteAtomically(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        System.IO.File.WriteAllText(temp, content);
        System.IO.File.Move(temp, path, overwrite: true);
    }
}
