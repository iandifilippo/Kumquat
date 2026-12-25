using System.Text.Json;

namespace KumquatCore;

public sealed record WatchRule(string Folder, string Action, bool MoveOriginals = false, bool Enabled = true);

/// <summary>Everything the user can change, kept in %APPDATA%\Kumquat\settings.json and shared by the app and the command line.</summary>
public sealed class Settings
{
    public string Language { get; set; } = "system";
    public bool Onboarded { get; set; }
    /// <summary>The key that opens the ring while dragging: Shift, Ctrl or Alt.</summary>
    public string Trigger { get; set; } = "Shift";
    public string RingTheme { get; set; } = "kumquat";
    public double RingSize { get; set; } = 300;
    /// <summary>system, light or dark.</summary>
    public string RingScheme { get; set; } = "system";
    /// <summary>both, text or icon.</summary>
    public string Labels { get; set; } = "both";
    public bool Reveal { get; set; }
    public bool Sounds { get; set; } = true;
    public string OutputFolder { get; set; } = "";
    public bool RecycleOriginals { get; set; }
    public int ImageQuality { get; set; } = 90;
    public int CompressQuality { get; set; } = 60;
    public int CompressMaxDimension { get; set; }
    public int PdfDpi { get; set; } = 200;
    public bool KeepMetadata { get; set; } = true;
    public bool CombineImagesIntoPdf { get; set; } = true;
    public bool StrongPdfCompression { get; set; }
    public bool PreferLibreOffice { get; set; } = true;
    public double TargetMegabytes { get; set; } = 10;
    public int GifFps { get; set; } = 12;
    public int GifMaxWidth { get; set; } = 640;
    public double GifMaxSeconds { get; set; } = 15;
    public bool CheckForUpdates { get; set; } = true;
    public string WatermarkText { get; set; } = "";
    public BackgroundStyle Background { get; set; } = new();
    /// <summary>Slices the user turned off, as "Image/convert.psd".</summary>
    public HashSet<string> Hidden { get; set; } = ["Image/convert.psd", "Image/convert.bmp", "Data/convert.jsonl"];
    /// <summary>Whether Kumquat turned on Windows' setting for large folders, so uninstalling never undoes the user's own choice.</summary>
    public bool MadeFoldersFast { get; set; }
    public List<WatchRule> WatchRules { get; set; } = [];

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public static string FilePath => Path.Combine(Environment.GetEnvironmentVariable("KUMQUAT_HOME") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Kumquat"), "settings.json");

    static Settings? current;
    public static Settings Current => current ??= Load();

    static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        // Written aside first, so a crash can't leave half a file.
        File.WriteAllText(FilePath + ".new", JsonSerializer.Serialize(this, Json));
        File.Move(FilePath + ".new", FilePath, true);
    }

    public ConversionOptions Options => new()
    {
        ImageQuality = ImageQuality / 100.0,
        CompressQuality = CompressQuality / 100.0,
        CompressMaxDimension = CompressMaxDimension > 0 ? CompressMaxDimension : null,
        PdfDpi = PdfDpi,
        KeepMetadata = KeepMetadata,
        CombineImagesIntoPdf = CombineImagesIntoPdf,
        StrongPdfCompression = StrongPdfCompression,
        PreferLibreOffice = PreferLibreOffice,
        TargetBytes = (long)(TargetMegabytes * 1_000_000),
        GifFps = GifFps,
        GifMaxWidth = GifMaxWidth,
        GifMaxSeconds = GifMaxSeconds,
    };

    public OutputPlanner Planner(string? folder = null) => new() { Folder = folder ?? (OutputFolder.Length > 0 ? OutputFolder : null), Suffix = KQAction.LocalSuffix };

    public bool IsShown(FileKind kind, KQAction action) => !Hidden.Contains($"{kind}/{action.Id}");
}

/// <summary>Runs an action on every new file that appears in a folder.</summary>
public sealed class FolderWatcher : IDisposable
{
    readonly WatchRule rule;
    readonly KQAction action;
    readonly Settings settings;
    readonly Action<string> log;
    readonly Dictionary<string, long> seen = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> handled = new(StringComparer.OrdinalIgnoreCase);
    readonly CancellationTokenSource stop = new();
    /// <summary>Ends once the watcher has stopped and put its last file away.</summary>
    public Task Finished { get; }

    /// <summary>Ends when the files that were already in the folder are known.</summary>
    public Task Ready => ready.Task;
    readonly TaskCompletionSource ready = new();

    /// <param name="after">The watcher of the same folder that this one replaces; what it left unfinished isn't forgotten.</param>
    public FolderWatcher(WatchRule rule, Settings settings, Action<string> log, FolderWatcher? after = null)
    {
        (this.rule, this.settings, this.log) = (rule, settings, log);
        action = KQAction.FromId(rule.Action) ?? throw new KumquatException(Problem.BadData, "Unknown action " + rule.Action);
        // Off this thread: a network folder that is offline takes many seconds to answer.
        Finished = Task.Run(() => Loop(after));
    }

    /// <summary>Null when the folder can't be reached right now, like a network drive that is offline.</summary>
    List<string>? Files()
    {
        try { return Directory.GetFiles(rule.Folder).Where(f => FileKinds.Of(f) != FileKind.Other).ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    async Task Loop(FolderWatcher? after)
    {
        if (after != null)
        {
            await after.Finished;
            if (after.ready.Task.IsCompleted) { handled.UnionWith(after.handled); ready.SetResult(); }
        }
        // Only files that arrive from now on. A folder that can't be reached yet is looked at once it can.
        void LookFirst() { if (!ready.Task.IsCompleted && Files() is { } old) { handled.UnionWith(old); ready.SetResult(); } }
        LookFirst();
        // Looking every second works on network and cloud folders too, where change events get lost.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stop.Token))
            {
                LookFirst();
                if (!ready.Task.IsCompleted || Files() is not { } files) continue;
                // A name that went away may come back with a new file: scanners often reuse them.
                handled.IntersectWith(files);
                foreach (var file in files.Where(f => !handled.Contains(f)))
                {
                    // Wait until the size stops changing and nobody is still writing.
                    long size;
                    try { using var open = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read); size = open.Length; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                    if (size == 0 || !seen.TryGetValue(file, out var before) || before != size) { seen[file] = size; continue; }
                    handled.Add(file);
                    seen.Remove(file);
                    if (!Catalog.Convert([file]).Concat(Catalog.Tools([file])).Contains(action)) continue;
                    await Handle(file);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    async Task Handle(string file)
    {
        try
        {
            // Results go to a subfolder, so they aren't picked up again.
            var outcome = await new Engine(settings.Options, settings.Planner("Kumquat")).Run(action, [file], cancel: stop.Token);
            log($"✓ {Path.GetFileName(file)} → {string.Join(", ", outcome.Outputs.Select(Path.GetFileName))}");
            if (!rule.MoveOriginals) return;
            var done = Path.Combine(rule.Folder, "Originals");
            Directory.CreateDirectory(done);
            File.Move(file, OutputPlanner.Unique(Path.Combine(done, Path.GetFileName(file))));
        }
        catch (Exception e) when (stop.IsCancellationRequested) { handled.Remove(file); throw new OperationCanceledException(e.Message, e); }
        catch (Exception e) { log($"✗ {Path.GetFileName(file)}: {e.Message}"); }
    }

    public WatchRule Rule => rule;
    public void Dispose() => stop.Cancel();
}
