using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace KumquatCore;

/// <summary>Optional programs. Kumquat never downloads them; it uses them when they are already installed.</summary>
public sealed class Engines
{
    public string? FFmpeg { get; init; }
    public string? SOffice { get; init; }
    public string? Ghostscript { get; init; }

    static Engines? cached;
    public static Engines Current { get => cached ??= Detect(); set => cached = value; }
    public static Engines Refresh() => cached = Detect();

    static Engines Detect()
    {
        var programs = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(Environment.GetFolderPath).Where(p => p.Length > 0).Distinct().ToList();
        return new Engines
        {
            FFmpeg = OnPath("ffmpeg.exe"),
            SOffice = programs.Select(p => Path.Combine(p, "LibreOffice", "program", "soffice.exe")).FirstOrDefault(File.Exists),
            Ghostscript = OnPath("gswin64c.exe") ?? programs.Select(p => Path.Combine(p, "gs")).Where(Directory.Exists)
                .SelectMany(d => Directory.GetDirectories(d)).OrderDescending().Select(d => Path.Combine(d, "bin", "gswin64c.exe")).FirstOrDefault(File.Exists),
        };
    }

    /// <summary>
    /// Searches PATH, re-read from the registry because an app that is already running keeps the PATH it
    /// started with, plus the folders where winget, Scoop and Chocolatey put commands.
    /// </summary>
    static string? OnPath(string exe)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var folders = new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine }
            .SelectMany(t => (Environment.GetEnvironmentVariable("PATH", t) ?? "").Split(';'))
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links"))
            .Append(Path.Combine(home, "scoop", "shims"))
            .Append(@"C:\ProgramData\chocolatey\bin").Append(@"C:\ffmpeg\bin");
        // Only absolute folders: a relative PATH entry could pick up a program from the current directory.
        return folders.Select(f => Environment.ExpandEnvironmentVariables(f.Trim().Trim('"'))).Where(Path.IsPathFullyQualified)
            .Select(f => Path.Combine(f, exe)).FirstOrDefault(File.Exists);
    }

    /// <summary>Runs a command without a window. Cancelling kills it; there is no time limit.</summary>
    public static async Task<string> Run(string tool, IEnumerable<string> arguments, CancellationToken cancel, string? folder = null)
    {
        var info = new ProcessStartInfo(tool, arguments)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = folder ?? Path.GetTempPath(),
        };
        using var process = Process.Start(info) ?? throw new KumquatException(Problem.NeedsEngine, Path.GetFileNameWithoutExtension(tool));
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try { await process.WaitForExitAsync(cancel); }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        if (process.ExitCode == 0) return await output;
        var lines = (await errors).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        throw new KumquatException(Problem.ToolFailed, Path.GetFileNameWithoutExtension(tool), string.Join(" ", lines.TakeLast(2)));
    }
}

static class FFmpeg
{
    static string Tool => Engines.Current.FFmpeg ?? throw new KumquatException(Problem.NeedsEngine, "FFmpeg");
    static readonly string[] Quiet = ["-hide_banner", "-loglevel", "error", "-y"];
    // H.264 can't store odd widths or heights, which screen recordings often have.
    static readonly string[] H264 = ["-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2", "-c:v", "libx264", "-preset", "medium", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k"];

    static string[] Arguments(OutputFormat f) => f switch
    {
        OutputFormat.mp4 or OutputFormat.m4v => [.. H264, "-crf", "22", "-movflags", "+faststart"],
        OutputFormat.mov or OutputFormat.mkv => [.. H264, "-crf", "20"],
        OutputFormat.webm => ["-c:v", "libvpx-vp9", "-b:v", "0", "-crf", "32", "-row-mt", "1", "-c:a", "libopus", "-b:a", "128k"],
        OutputFormat.avi => ["-c:v", "mpeg4", "-q:v", "3", "-c:a", "libmp3lame", "-q:a", "3"],
        OutputFormat.mp3 => ["-vn", "-c:a", "libmp3lame", "-q:a", "2"],
        OutputFormat.m4a => ["-vn", "-c:a", "aac", "-b:a", "256k"],
        OutputFormat.ogg => ["-vn", "-c:a", "libvorbis", "-q:a", "6"],
        OutputFormat.opus => ["-vn", "-c:a", "libopus", "-b:a", "160k"],
        OutputFormat.wav => ["-vn", "-c:a", "pcm_s16le"],
        OutputFormat.aiff => ["-vn", "-c:a", "pcm_s16be"],
        OutputFormat.flac => ["-vn", "-c:a", "flac"],
        _ => throw new KumquatException(Problem.Unsupported, f.Label()),
    };

    static string N(double value) => value.ToString(CultureInfo.InvariantCulture);

    public static Task Convert(string input, string output, OutputFormat f, CancellationToken cancel) =>
        Engines.Run(Tool, [.. Quiet, "-i", input, .. Arguments(f), output], cancel);

    public static Task Gif(string input, string output, ConversionOptions o, CancellationToken cancel) =>
        Engines.Run(Tool, [.. Quiet, "-t", N(o.GifMaxSeconds), "-i", input, "-vf",
            $"fps={o.GifFps},scale='min({o.GifMaxWidth},iw)':-1:flags=lanczos,split[a][b];[a]palettegen[p];[b][p]paletteuse", output], cancel);

    public static Task Frames(string input, string folder, double? fps, CancellationToken cancel) =>
        Engines.Run(Tool, [.. Quiet, "-i", input, .. fps is { } n ? new[] { "-vf", $"fps={N(n)}" } : [], "-q:v", "2", "-frames:v", "5000",
            // A % in the folder name would be read as part of the frame-number pattern.
            Path.Combine(folder.Replace("%", "%%"), "frame_%05d.jpg")], cancel);

    public static Task Compress(string input, string output, CancellationToken cancel) =>
        Engines.Run(Tool, [.. Quiet, "-i", input, "-vf", "scale='trunc(min(1920,iw)/2)*2':-2", "-c:v", "libx265", "-crf", "28", "-tag:v", "hvc1",
            "-c:a", "aac", "-b:a", "128k", "-movflags", "+faststart", output], cancel);

    public static Task Mute(string input, string output, CancellationToken cancel) =>
        Engines.Run(Tool, [.. Quiet, "-i", input, "-map", "0:v", "-c", "copy", "-an", output], cancel);

    /// <summary>Re-encodes in two passes so the result ends up just under a size (chat and e-mail limits).</summary>
    public static async Task Fit(string input, string output, long maxBytes, CancellationToken cancel)
    {
        var probe = Path.Combine(Path.GetDirectoryName(Tool)!, "ffprobe.exe");
        var answer = await Engines.Run(File.Exists(probe) ? probe : "ffprobe.exe", ["-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", input], cancel);
        if (!double.TryParse(answer.Trim(), CultureInfo.InvariantCulture, out var seconds) || seconds <= 0) throw new KumquatException(Problem.Unreadable, input);
        var plan = Plan(seconds, maxBytes) ?? throw new KumquatException(Problem.CannotFit);
        using var work = new TempFolder();
        string[] common = [.. Quiet, "-i", input, "-vf", $"scale='trunc(min({plan.Width},iw)/2)*2':-2", "-c:v", "libx264", "-preset", "medium",
            "-pix_fmt", "yuv420p", "-b:v", plan.Video.ToString(), "-passlogfile", work.File("pass")];
        await Engines.Run(Tool, [.. common, "-pass", "1", "-an", "-f", "null", "NUL"], cancel);
        await Engines.Run(Tool, [.. common, "-pass", "2", "-c:a", "aac", "-b:a", plan.Audio.ToString(), "-movflags", "+faststart", output], cancel);
        if (new FileInfo(output).Length > maxBytes) throw new KumquatException(Problem.CannotFit);
    }

    /// <summary>How to spend a size budget; null when the clip is so long that the picture would fall apart.</summary>
    internal static (int Video, int Audio, int Width)? Plan(double seconds, long maxBytes)
    {
        // 6% is left for the container and for bitrate overshoot.
        var total = maxBytes * 8 * 0.94 / seconds;
        var audio = total > 800_000 ? 128_000 : total > 300_000 ? 96_000 : 48_000;
        var video = (int)Math.Min(total, int.MaxValue) - audio;
        if (video < 60_000) return null;
        return (video, audio, video > 2_500_000 ? 1920 : video > 900_000 ? 1280 : video > 350_000 ? 854 : 480);
    }
}

static class LibreOffice
{
    // Two copies can't share a profile, so conversions take turns.
    static readonly SemaphoreSlim Turn = new(1);

    public static async Task Convert(string input, string output, OutputFormat format, CancellationToken cancel)
    {
        var soffice = Engines.Current.SOffice ?? throw new KumquatException(Problem.NeedsEngine, "LibreOffice");
        var filter = format == OutputFormat.csv ? "csv:Text - txt - csv (StarCalc):44,34,76,1" : format.Extension();
        await Turn.WaitAsync(cancel);
        try
        {
            using var work = new TempFolder();
            // A private profile, so a LibreOffice window that is already open doesn't block the conversion.
            var profile = new Uri(Path.Combine(Path.GetTempPath(), "kumquat-lo-profile")).AbsoluteUri;
            await Engines.Run(soffice, [$"-env:UserInstallation={profile}", "--headless", "--norestore", "--convert-to", filter, "--outdir", work.Path, input], cancel);
            var made = Directory.GetFiles(work.Path).FirstOrDefault() ?? throw new KumquatException(Problem.Unreadable, input);
            File.Move(made, output);
        }
        finally { Turn.Release(); }
    }
}
