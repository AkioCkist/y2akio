namespace y2akio.Services;

public partial class YtDlpService
{
    // Adjust these if yt-dlp.exe / ffmpeg.exe / deno.exe aren't on PATH. Ship them next to the app
    // (e.g. in a "bin" subfolder) and point these at that folder for a self-contained install.
    private readonly string _ytDlpPath;
    private readonly string _ffmpegDirectory;
    private readonly string _denoPath;

    public YtDlpService(string ytDlpPath = "yt-dlp.exe", string ffmpegDirectory = "", string denoPath = "")
    {
        _ytDlpPath = ytDlpPath;
        _ffmpegDirectory = ffmpegDirectory;
        _denoPath = denoPath;
    }
}
