using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using KumquatCore;

namespace KumquatCli;

/// <summary>The `kumquat` command: same commands and options as on the Mac.</summary>
public static class Program
{
    const string Usage = """
        Kumquat — convert and edit files from the terminal.

        USAGE
          kumquat convert <files…> --to <format> [options]
          kumquat tool <name> <files…> [options]
          kumquat formats <file>              What a file can become
          kumquat watch <folder> (--to <format> | --tool <name>) [--move-originals]
          kumquat engines                     Optional engines found on this PC
          kumquat find <words> [folder]       Find files by name, fast
          kumquat sizes [folder]              What takes up the space
          kumquat dupes [folder]              Files that are exactly the same

        OPTIONS
          -o, --output <folder>     Where to save (default: your Kumquat settings)
          -q, --quality <1-100>     Quality for lossy formats
          -r, --recursive           Look for files inside folders
          --scale <0.1-2>           For resize
          --max-size <size>         For fit-size, e.g. 10MB or 800KB
          --pages <list>            For pages, e.g. "1-3, 5"
          --text <words>            For watermark
          --password <pw>           For protect and unlock (or set KUMQUAT_PASSWORD)
          --json                    Print one JSON object per file, for scripts

        TOOLS
          compress, fit-size (--max-size), resize (--scale), remove-bg, metadata, text, rotate, flip, bw, background,
          merge, split, one-image, pages (--pages), watermark (--text), number, protect, unlock, frames, mute, zip, extract

        EXAMPLES
          kumquat convert photo.heic --to jpg
          kumquat convert *.png --to webp -o converted
          kumquat tool compress IMG_*.jpg
          kumquat tool fit-size clip.mp4 --max-size 10MB
          kumquat convert C:\Photos --to webp --recursive
        """;

    static readonly Dictionary<string, ToolId> Tools = new(StringComparer.OrdinalIgnoreCase)
    {
        ["compress"] = ToolId.compress, ["fit-size"] = ToolId.fitSize, ["resize"] = ToolId.resize, ["remove-bg"] = ToolId.removeBackground, ["metadata"] = ToolId.stripMetadata,
        ["text"] = ToolId.extractText, ["ocr"] = ToolId.extractText, ["rotate"] = ToolId.rotate, ["flip"] = ToolId.flip, ["bw"] = ToolId.grayscale, ["grayscale"] = ToolId.grayscale,
        ["background"] = ToolId.addBackground, ["merge"] = ToolId.merge, ["split"] = ToolId.split, ["one-image"] = ToolId.longImage, ["pages"] = ToolId.pages, ["watermark"] = ToolId.watermark,
        ["number"] = ToolId.numberPages, ["protect"] = ToolId.protect, ["unlock"] = ToolId.unlock, ["compress-pdf"] = ToolId.compressPDF, ["compress-video"] = ToolId.compressVideo,
        ["frames"] = ToolId.frames, ["mute"] = ToolId.mute, ["zip"] = ToolId.zip, ["extract"] = ToolId.extract, ["crop"] = ToolId.crop,
    };

    static KumquatException Bad(string message) => new(Problem.BadData, message);

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Loc.Use(Settings.Current.Language);
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try
        {
            if (args.FirstOrDefault() is "find" or "sizes" or "dupes") return await Turbo(args);
            var a = new Arguments(args.Skip(1));
            switch (args.FirstOrDefault())
            {
                case null or "help" or "--help" or "-h": Console.WriteLine(Usage); return 0;
                case "version" or "--version": Console.WriteLine("Kumquat " + Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion); return 0;
                case "engines": PrintEngines(); return 0;
                case "formats": Formats(a); return 0;
                case "convert":
                    var format = KumquatCore.Formats.Parse(a.Value("--to", "-t") ?? "") ?? throw Bad("Choose a format with --to: " + string.Join(", ", Enum.GetNames<OutputFormat>()));
                    return await Run(_ => KQAction.To(format), a, null, stop.Token);
                case "tool": return await Tool(a, stop.Token);
                case "watch": return await Watch(a, stop.Token);
                default: Console.Error.WriteLine(Usage); return 2;
            }
        }
        catch (Exception e) when (e is KumquatException or IOException or UnauthorizedAccessException) { Console.Error.WriteLine("kumquat: " + e.Message); return 1; }
    }

    /// <summary>Searching whole folders is done by kumquat-turbo, a small Rust program next to this one.</summary>
    static async Task<int> Turbo(string[] args)
    {
        var tool = Path.Combine(AppContext.BaseDirectory, "kumquat-turbo.exe");
        if (!File.Exists(tool)) throw Bad("kumquat-turbo.exe is missing from this copy of Kumquat. Install the latest release.");
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(tool, args) { UseShellExecute = false })!;
        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    static async Task<int> Tool(Arguments a, CancellationToken cancel)
    {
        if (a.Files.Count == 0 || !Tools.TryGetValue(a.Files[0], out var tool)) throw Bad("Unknown tool. Run `kumquat help` for the list.");
        a.Files.RemoveAt(0);
        ToolParameters? parameters = tool switch
        {
            ToolId.resize => new ToolParameters.Scale(double.TryParse(a.Value("--scale") ?? "0.5", CultureInfo.InvariantCulture, out var s) && s is >= 0.01 and <= 10 ? s : throw Bad("--scale needs a number like 0.5")),
            // The environment variable keeps the password out of the command history.
            ToolId.protect or ToolId.unlock => new ToolParameters.Password((a.Value("--password") ?? Environment.GetEnvironmentVariable("KUMQUAT_PASSWORD")) is { Length: > 0 } pw ? pw : throw Bad("Add --password <password>, or set KUMQUAT_PASSWORD")),
            ToolId.pages => new ToolParameters.Pages(a.Value("--pages") ?? throw Bad("Add --pages, e.g. --pages \"1-3, 5\"")),
            ToolId.watermark => new ToolParameters.Watermark(a.Value("--text") is { Length: > 0 } t ? t : throw Bad("Add --text, e.g. --text DRAFT")),
            ToolId.addBackground => new ToolParameters.Background(Settings.Current.Background),
            ToolId.crop => throw Bad("Crop needs the app's editor; try it from the ring."),
            _ => null,
        };
        // One name for people, whatever the file is: "compress" and "text" also work on PDFs and videos.
        return await Run(kind => KQAction.Use((tool, kind) switch
        {
            (ToolId.compress, FileKind.Pdf) => ToolId.compressPDF,
            (ToolId.compress, FileKind.Video) => ToolId.compressVideo,
            (ToolId.fitSize, FileKind.Video) => ToolId.fitVideo,
            (ToolId.extractText, FileKind.Pdf) => ToolId.extractPDFText,
            (ToolId.rotate, FileKind.Pdf) => ToolId.rotatePDF,
            _ => tool,
        }), a, parameters, cancel);
    }

    static async Task<int> Run(Func<FileKind, KQAction> actionFor, Arguments a, ToolParameters? parameters, CancellationToken cancel)
    {
        var options = Settings.Current.Options;
        if (a.Value("--max-size") is { } size) options = options with { TargetBytes = Bytes(size) ?? throw Bad("--max-size needs a size like 10MB or 800KB") };
        if (a.Value("--quality", "-q") is { } text)
        {
            if (!int.TryParse(text, out var q) || q is < 1 or > 100) throw Bad("--quality needs a number from 1 to 100");
            options = options with { ImageQuality = q / 100.0, CompressQuality = q / 100.0 };
        }
        var output = a.Value("--output", "-o");
        var engine = new Engine(options, Settings.Current.Planner(output == null ? null : Path.GetFullPath(output)));
        var files = Expand(a);
        if (files.Count == 0) { Console.Error.WriteLine("kumquat: no files given"); return 2; }
        var action = actionFor(FileKinds.Of(files[0]));
        var batches = engine.IsGroup(action, files) ? [files] : files.Select(f => new List<string> { f }).ToList();
        var failed = 0;
        foreach (var batch in batches)
        {
            var names = string.Join(", ", batch.Select(Path.GetFileName));
            try
            {
                if (batch.FirstOrDefault(f => !Path.Exists(f)) is { } missing) throw new KumquatException(Problem.Unreadable, missing);
                var outcome = await engine.Run(actionFor(FileKinds.Of(batch[0])), batch, parameters, cancel: cancel);
                if (a.Flag("--json")) PrintJson(new { ok = true, input = batch, output = outcome.Outputs, inputBytes = outcome.InputBytes, outputBytes = outcome.OutputBytes });
                else foreach (var made in outcome.Outputs) Console.WriteLine($"✓ {names} → {made}");
            }
            catch (KumquatException e) when (e.Problem == Problem.Cancelled) { Console.Error.WriteLine("kumquat: " + e.Message); return 130; }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                failed++;
                if (a.Flag("--json")) PrintJson(new { ok = false, input = batch, error = e.Message });
                else Console.Error.WriteLine($"✗ {names}: {e.Message}");
            }
        }
        return failed == 0 ? 0 : 1;
    }

    static void PrintJson(object value) => Console.WriteLine(JsonSerializer.Serialize(value, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

    /// <summary>Full paths, with * and ? expanded (Windows shells leave that to the program).</summary>
    internal static List<string> Expand(Arguments a)
    {
        var recursive = a.Flag("--recursive") || a.Flag("-r");
        return a.Files.SelectMany(path =>
        {
            if (Path.GetFileName(path).IndexOfAny(['*', '?']) >= 0)
            {
                var folder = Path.GetFullPath(Path.GetDirectoryName(path) is { Length: > 0 } d ? d : ".");
                return Directory.Exists(folder) ? Directory.GetFiles(folder, Path.GetFileName(path)).Order(StringComparer.OrdinalIgnoreCase) : Enumerable.Empty<string>();
            }
            path = Path.GetFullPath(path);
            if (!recursive || !Directory.Exists(path)) return [path];
            return Directory.EnumerateFiles(path, "*", new EnumerationOptions { RecurseSubdirectories = true }).Where(f => FileKinds.Of(f) is not FileKind.Other).Order(StringComparer.OrdinalIgnoreCase);
        }).ToList();
    }

    /// <summary>"10MB", "800 KB", "2.5m" or plain bytes.</summary>
    internal static long? Bytes(string text)
    {
        var t = text.ToLowerInvariant().Replace(" ", "");
        var digits = new string(t.TakeWhile(c => char.IsAsciiDigit(c) || c == '.').ToArray());
        double? unit = t[digits.Length..] switch { "" or "b" => 1, "k" or "kb" => 1e3, "m" or "mb" => 1e6, "g" or "gb" => 1e9, _ => null };
        return double.TryParse(digits, CultureInfo.InvariantCulture, out var n) && n > 0 && unit != null ? (long)(n * unit) : null;
    }

    static void Formats(Arguments a)
    {
        if (a.Files.Count == 0) throw Bad("Name a file, e.g. kumquat formats photo.heic");
        var tools = Catalog.Tools(a.Files).Select(t => t.Tool switch
        {
            ToolId.compressPDF or ToolId.compressVideo => "compress",
            ToolId.fitVideo => "fit-size",
            ToolId.extractPDFText => "text",
            ToolId.rotatePDF => "rotate",
            var tool => Tools.First(p => p.Value == tool).Key,
        });
        Console.WriteLine("Convert to: " + string.Join(", ", Catalog.Convert(a.Files).Select(f => f.Format).DefaultIfEmpty(null).Select(f => f?.ToString() ?? "—")));
        Console.WriteLine("Tools:      " + string.Join(", ", tools));
    }

    static void PrintEngines()
    {
        void Line(string name, string? path, string hint) => Console.WriteLine(path != null ? $"✓ {name}  {path}" : $"· {name}  not installed — {hint}");
        Line("FFmpeg     ", Engines.Current.FFmpeg, "winget install Gyan.FFmpeg");
        Line("LibreOffice", Engines.Current.SOffice, "winget install TheDocumentFoundation.LibreOffice");
        Line("Ghostscript", Engines.Current.Ghostscript, "winget install ArtifexSoftware.GhostScript");
    }

    static async Task<int> Watch(Arguments a, CancellationToken cancel)
    {
        KQAction action;
        if (a.Value("--to", "-t") is { } to) action = KQAction.To(KumquatCore.Formats.Parse(to) ?? throw Bad("Unknown format " + to));
        else if (Tools.TryGetValue(a.Value("--tool") ?? "", out var tool)) action = KQAction.Use(tool);
        else throw Bad("Add --to <format> or --tool <name>");
        var folder = Path.GetFullPath(a.Files.FirstOrDefault() ?? throw Bad("Name a folder to watch"));
        if (!Directory.Exists(folder)) throw new KumquatException(Problem.Unreadable, folder);
        using var watcher = new FolderWatcher(new(folder, action.Id, a.Flag("--move-originals")), Settings.Current, Console.WriteLine);
        Console.WriteLine($"Watching {folder} — press Ctrl-C to stop.");
        try { await Task.Delay(Timeout.Infinite, cancel); } catch (OperationCanceledException) { }
        return 0;
    }
}

/// <summary>Options with values, flags, and the remaining file names. Unknown options are errors, so a typo isn't ignored.</summary>
sealed class Arguments
{
    static readonly string[] Valued = ["--to", "-t", "-o", "--output", "--quality", "-q", "--scale", "--password", "--tool", "--max-size", "--pages", "--text"];
    static readonly string[] Known = ["--move-originals", "--json", "--recursive", "-r"];
    readonly Dictionary<string, string> values = [];
    readonly HashSet<string> flags = [];
    public List<string> Files { get; } = [];

    public Arguments(IEnumerable<string> source)
    {
        var args = source.ToList();
        var onlyFiles = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (onlyFiles || !arg.StartsWith('-') || arg.Length == 1) Files.Add(arg);
            else if (arg == "--") onlyFiles = true;
            else if (Valued.Contains(arg)) values[arg] = ++i < args.Count ? args[i] : throw new KumquatException(Problem.BadData, arg + " needs a value");
            else if (Known.Contains(arg)) flags.Add(arg);
            else throw new KumquatException(Problem.BadData, $"Unknown option {arg}. Run `kumquat help`.");
        }
    }

    public string? Value(params string[] names) => names.Select(n => values.GetValueOrDefault(n)).FirstOrDefault(v => v != null);
    public bool Flag(string name) => flags.Contains(name);
}
