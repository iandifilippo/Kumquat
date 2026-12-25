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
/// Picks free output names and never overwrites a file. Names are held while a batch runs, so files converted
/// side by side can't be given the same one, not even by another batch or by the command line.
/// </summary>
public sealed class OutputPlanner : IDisposable
{
    /// <summary>Null saves next to the original; a relative name is a subfolder of the original's folder.</summary>
    public string? Folder { get; init; }
    public Func<ToolId, string> Suffix { get; init; } = KQAction.EnglishSuffix;

    readonly Dictionary<string, EventWaitHandle> taken;
    readonly List<string> claimed = [];

    public OutputPlanner() => taken = new(StringComparer.OrdinalIgnoreCase);
    OutputPlanner(OutputPlanner parent) { taken = parent.taken; Folder = parent.Folder; Suffix = parent.Suffix; }

    /// <summary>A planner for one file of the batch; it shares names but can clean up after itself.</summary>
    internal OutputPlanner Child() => new(this);
    internal OutputPlanner Fresh() => new() { Folder = Folder, Suffix = Suffix };

    string DirectoryFor(string source)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(source.TrimEnd('\\', '/')))!;
        var dir = string.IsNullOrEmpty(Folder) ? parent : Path.Combine(parent, Folder);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string File(string source, string ext, string? baseName = null, ToolId? tool = null, string? extra = null)
    {
        var name = baseName ?? FileKinds.Stem(source);
        if (tool is { } t) name += " " + Suffix(t);
        if (extra != null) name += " " + extra;
        return Claim(DirectoryFor(source), name, "." + ext);
    }

    public string NewFolder(string source, string name) => Claim(DirectoryFor(source), name, "");

    string Claim(string dir, string name, string ext)
    {
        lock (taken)
        {
            for (var n = 1; ; n++)
            {
                var path = Path.Combine(dir, (n == 1 ? name : $"{name} {n}") + ext);
                if (Path.Exists(path) || taken.ContainsKey(path)) continue;
                // A named object that every Kumquat of this user sees. It vanishes by itself if the program crashes.
                var id = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path.ToUpperInvariant()));
                var hold = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\Kumquat-" + System.Convert.ToHexString(id), out var free);
                // The other batch may have finished between the two checks.
                if (!free || Path.Exists(path)) { hold.Dispose(); continue; }
                taken[path] = hold;
                claimed.Add(path);
                return path;
            }
        }
    }

    /// <summary>Lets go of the names. Call it when the whole batch is done.</summary>
    public void Dispose()
    {
        lock (taken)
        {
            foreach (var hold in taken.Values) hold.Dispose();
            taken.Clear();
        }
    }

    /// <summary>Deletes half-written results. Every claimed name was free, so nothing of the user's is touched.</summary>
    internal void Discard()
    {
        foreach (var path in claimed)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, true);
                else System.IO.File.Delete(path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        claimed.Clear();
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
