namespace KumquatCore;

/// <summary>Knobs that change how conversions behave. The app fills these from Settings.</summary>
public sealed record ConversionOptions
{
    public double ImageQuality { get; init; } = 0.9;
    public double CompressQuality { get; init; } = 0.6;
    public int? CompressMaxDimension { get; init; }
    public double PdfDpi { get; init; } = 200;
    public bool KeepMetadata { get; init; } = true;
    public bool CombineImagesIntoPdf { get; init; } = true;
    public int GifFps { get; init; } = 12;
    public int GifMaxWidth { get; init; } = 640;
    public double GifMaxSeconds { get; init; } = 15;
    public double? FramesPerSecond { get; init; }
    public bool StrongPdfCompression { get; init; }
    public bool PreferLibreOffice { get; init; } = true;
    /// <summary>The largest file Fit Size may make, in bytes.</summary>
    public long TargetBytes { get; init; } = 10_000_000;
}

/// <summary>Settings collected by an editor window before a tool runs.</summary>
public abstract record ToolParameters
{
    public sealed record Crop(int X, int Y, int Width, int Height) : ToolParameters;
    public sealed record Resize(int Width, int Height) : ToolParameters;
    public sealed record Scale(double Factor) : ToolParameters;
    public sealed record Background(BackgroundStyle Style) : ToolParameters;
    public sealed record Password(string Value) : ToolParameters;
    public sealed record Watermark(string Text) : ToolParameters;
    public sealed record Pages(string Spec) : ToolParameters;
}

public sealed record Failure(string File, Exception Error);

/// <summary>What happened, so the app can show "2.4 MB → 610 KB · 75% smaller".</summary>
public sealed record ActionOutcome(List<string> Outputs, long InputBytes, long OutputBytes, string? Detail, List<Failure> Failures);

public enum Problem
{
    Unreadable, Unsupported, NoText, NoSubject, NotSmaller, NeedsEngine, ToolFailed, BadData, Cancelled, Locked, WrongPassword, AlreadyFits, CannotFit,
}

public sealed class KumquatException(Problem problem, string about = "", string detail = "") : Exception(Describe(problem, about, detail))
{
    public Problem Problem { get; } = problem;

    static string Describe(Problem p, string about, string detail) => p switch
    {
        Problem.Unreadable => Loc.L("Couldn't read %@.", Path.GetFileName(about)),
        Problem.Unsupported => Loc.L("%@ isn't supported.", about),
        Problem.NoText => Loc.L("No text was found."),
        Problem.NoSubject => Loc.L("No clear subject was found to cut out."),
        Problem.NotSmaller => Loc.L("Kumquat couldn't make it any smaller, so nothing was saved."),
        Problem.NeedsEngine => Loc.L("This needs %@. Install it and try again (Settings → Engines).", about),
        Problem.ToolFailed => $"{about}: {detail}",
        Problem.Cancelled => Loc.L("Cancelled"),
        Problem.Locked => Loc.L("%@ is locked. Use Unlock first.", Path.GetFileName(about)),
        Problem.WrongPassword => Loc.L("That password doesn't open this PDF."),
        Problem.AlreadyFits => Loc.L("It's already under the size you chose."),
        Problem.CannotFit => Loc.L("It can't get that small and still look good. Choose a bigger size."),
        _ => about,
    };
}

/// <summary>
/// Names the results and never touches a file it didn't make. Everything is written into a hidden folder beside its
/// destination; what is finished then moves to the first free name, which can't replace anything, not even a file
/// that appeared in the meantime.
/// </summary>
public sealed class OutputPlanner
{
    /// <summary>Null saves next to the original; a relative name is a subfolder of the original's folder.</summary>
    public string? Folder { get; set; }
    public Func<ToolId, string> Suffix { get; init; } = KQAction.EnglishSuffix;

    readonly Dictionary<string, (string Folder, string Name, string Ext)> finals = new(StringComparer.OrdinalIgnoreCase);
    string? staging;

    /// <summary>A planner for one file of a batch.</summary>
    internal OutputPlanner Child() => new() { Folder = Folder, Suffix = Suffix };

    public string DirectoryFor(string source)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(source.TrimEnd('\\', '/')))!;
        var dir = string.IsNullOrEmpty(Folder) ? parent : Path.Combine(parent, Folder);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Where to write a result until it is finished.</summary>
    public string File(string source, string ext, string? baseName = null, ToolId? tool = null, string? extra = null)
    {
        var name = baseName ?? FileKinds.Stem(source);
        if (tool is { } t) name += " " + Suffix(t);
        if (extra != null) name += " " + extra;
        return Work(DirectoryFor(source), name, "." + ext);
    }

    /// <summary>The same for a folder; it doesn't exist yet.</summary>
    public string NewFolder(string source, string name) => Work(DirectoryFor(source), name, "");

    string Work(string dir, string name, string ext)
    {
        if (staging == null)
        {
            staging = Path.Combine(dir, ".kq-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(staging).Attributes |= FileAttributes.Hidden;
        }
        for (var n = 1; ; n++)
        {
            var path = Path.Combine(staging, Numbered(name, n) + ext);
            if (finals.TryAdd(path, (dir, name, ext))) return path;
        }
    }

    static string Numbered(string name, int n) => n == 1 ? name : $"{name} {n}";

    /// <summary>Moves a finished result to its place and says where that is.</summary>
    internal async Task<string> Commit(string work)
    {
        var (dir, name, ext) = finals[work];
        var tries = 0;
        for (var n = 1; ; )
        {
            var path = Path.Combine(dir, Numbered(name, n) + ext);
            if (Path.Exists(path)) { n++; continue; }
            try
            {
                if (Directory.Exists(work)) Directory.Move(work, path); else System.IO.File.Move(work, path);
                return path;
            }
            catch (IOException) when (Path.Exists(path)) { n++; }
            // A virus scanner may hold a new file for a moment.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && tries++ < 30) { await Task.Delay(100); }
        }
    }

    /// <summary>Deletes whatever wasn't finished: only Kumquat's own hidden folder.</summary>
    internal async Task CleanUp()
    {
        for (var tries = 0; staging != null && Directory.Exists(staging) && tries < 5; tries++)
        {
            try
            {
                // Files from an archive can be read-only, which would stop this.
                foreach (var file in Archives.Walk(new DirectoryInfo(staging)).OfType<FileInfo>()) file.Attributes = FileAttributes.Normal;
                Directory.Delete(staging, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Task.Delay(100); }
        }
    }

    /// <summary>A free name in a folder, for moving a file there.</summary>
    public static string Unique(string path)
    {
        var dir = Path.GetDirectoryName(path)!;
        for (var n = 1; ; n++)
        {
            var candidate = n == 1 ? path : Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(path)} {n}{Path.GetExtension(path)}");
            if (!Path.Exists(candidate)) return candidate;
        }
    }
}

/// <summary>A folder in %TEMP% that disappears when done.</summary>
sealed class TempFolder : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("kumquat-").FullName;
    public string File(string name) => System.IO.Path.Combine(Path, name);
    public void Dispose()
    {
        try { Directory.Delete(Path, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>Page lists as people write them: "1-3, 5, 8-" (open end), "-4" or "5-1" (backwards).</summary>
public static class PageRange
{
    /// <summary>Zero-based indexes, or null when the text makes no sense or names a page that doesn't exist.</summary>
    public static List<int>? Parse(string spec, int count)
    {
        var pages = new List<int>();
        foreach (var raw in spec.Split(',', ';'))
        {
            var part = raw.Trim().Replace('–', '-');
            if (part.Length == 0) continue;
            var ends = part.Split('-').Select(s => s.Trim()).ToArray();
            if (ends.Length > 2 || ends.All(s => s.Length == 0)) return null;
            if (!Number(ends[0], 1, out var from)) return null;
            var to = from;
            if (ends.Length == 2 && !Number(ends[1], count, out to)) return null;
            if (from < 1 || to < 1 || from > count || to > count) return null;
            for (var i = from; ; i += Math.Sign(to - from))
            {
                pages.Add(i - 1);
                if (i == to) break;
            }
        }
        return pages.Count == 0 ? null : pages;
    }

    static bool Number(string s, int fallback, out int value)
    {
        value = fallback;
        return s.Length == 0 || int.TryParse(s, System.Globalization.NumberStyles.None, null, out value);
    }
}
