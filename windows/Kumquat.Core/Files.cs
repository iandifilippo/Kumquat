using System.Formats.Tar;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace KumquatCore;

/// <summary>SRT ↔ WebVTT, plain text transcripts, and reading ASS/SSA.</summary>
public static partial class Subtitles
{
    public sealed record Cue(string Start, string End, string Text);

    [GeneratedRegex(@"\{[^}]*\}")] private static partial Regex Styling();
    [GeneratedRegex(@"</?(v|c|lang|ruby|rt)\b[^>]*>")] private static partial Regex VttTags();

    public static void Convert(string input, string output, OutputFormat format)
    {
        var text = Texts.Read(input).ReplaceLineEndings("\n");
        var cues = FileKinds.Ext(input) is "ass" or "ssa" ? ParseAss(text) : Parse(text);
        if (cues.Count == 0) throw new KumquatException(Problem.BadData, "No subtitles were found.");
        static string Plain(string s) => VttTags().Replace(s, "");
        File.WriteAllText(output, format switch
        {
            OutputFormat.srt => string.Join("\n\n", cues.Select((c, i) => $"{i + 1}\n{c.Start.Replace('.', ',')} --> {c.End.Replace('.', ',')}\n{Plain(c.Text)}")) + "\n",
            OutputFormat.vtt => "WEBVTT\n\n" + string.Join("\n\n", cues.Select(c => $"{c.Start} --> {c.End}\n{c.Text}")) + "\n",
            _ => string.Join("\n", cues.Select(c => Plain(c.Text))) + "\n",
        });
    }

    internal static List<Cue> Parse(string text)
    {
        var cues = new List<Cue>();
        foreach (var block in text.Split("\n\n"))
        {
            var lines = block.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var timing = Array.FindIndex(lines, l => l.Contains("-->"));
            if (timing < 0) continue;
            var parts = lines[timing].Split("-->");
            // VTT cue settings ("align:start") follow the end time.
            cues.Add(new Cue(Normalize(parts[0]), Normalize(parts[1].Trim().Split(' ')[0]), string.Join("\n", lines[(timing + 1)..])));
        }
        return cues;
    }

    internal static List<Cue> ParseAss(string text)
    {
        string[] columns = ["layer", "start", "end", "style", "name", "marginl", "marginr", "marginv", "effect", "text"];
        var events = false;
        var cues = new List<Cue>();
        foreach (var line in text.Split('\n'))
        {
            if (line.StartsWith('[')) { events = line.StartsWith("[events]", StringComparison.OrdinalIgnoreCase); continue; }
            if (!events) continue;
            if (line.StartsWith("Format:")) { columns = line[7..].Split(',').Select(c => c.Trim().ToLowerInvariant()).ToArray(); continue; }
            if (!line.StartsWith("Dialogue:")) continue;
            // The text is the last column and may contain commas itself.
            var fields = line[9..].Split(',', columns.Length);
            int s = Array.IndexOf(columns, "start"), e = Array.IndexOf(columns, "end"), t = Array.IndexOf(columns, "text");
            if (fields.Length != columns.Length || s < 0 || e < 0 || t < 0) continue;
            var body = Styling().Replace(fields[t], "").Replace("\\N", "\n").Replace("\\n", "\n").Replace("\\h", " ").Trim();
            if (body.Length > 0) cues.Add(new Cue(Normalize(fields[s]), Normalize(fields[e]), body));
        }
        return cues.OrderBy(c => c.Start, StringComparer.Ordinal).ToList();
    }

    /// <summary>"1:02,345" → "00:01:02.345". ASS counts hundredths: "01.50" is half a second.</summary>
    internal static string Normalize(string raw)
    {
        var parts = raw.Trim().Replace(',', '.').Split(':').ToList();
        while (parts.Count < 3) parts.Insert(0, "00");
        var seconds = parts[2].Split('.');
        return $"{parts[0].PadLeft(2, '0')}:{parts[1].PadLeft(2, '0')}:{seconds[0].PadLeft(2, '0')}.{(seconds.Length > 1 ? seconds[1] : "").PadRight(3, '0')[..3]}";
    }
}

/// <summary>ZIP, TAR and GZ with .NET; 7Z, RAR, BZ2 and XZ with the tar.exe that ships with Windows.</summary>
public static class Archives
{
    public static void Zip(IReadOnlyList<string> items, string output, CancellationToken cancel)
    {
        using var zip = ZipFile.Open(output, ZipArchiveMode.Create);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            // Two files called the same in different folders must not replace each other.
            var original = Path.GetFileName(item.TrimEnd('\\', '/'));
            var name = original;
            for (var n = 2; !used.Add(name); n++) name = $"{Path.GetFileNameWithoutExtension(original)} {n}{Path.GetExtension(original)}";
            if (File.Exists(item)) { zip.CreateEntryFromFile(item, name); continue; }
            zip.CreateEntry(name + "/");
            foreach (var entry in Walk(new DirectoryInfo(item)))
            {
                cancel.ThrowIfCancellationRequested();
                var inside = name + "/" + Path.GetRelativePath(item, entry.FullName).Replace('\\', '/');
                if (entry is DirectoryInfo) { zip.CreateEntry(inside + "/"); continue; }
                if (entry.FullName == Path.GetFullPath(output) || entry.Name is "Thumbs.db" or "desktop.ini" or ".DS_Store") continue;
                zip.CreateEntryFromFile(entry.FullName, inside);
            }
        }
    }

    /// <summary>
    /// Everything in a folder except what links lead to, so loops can't happen. Files in OneDrive are marked
    /// like links ("reparse points") but aren't: only real links have a target.
    /// </summary>
    public static IEnumerable<FileSystemInfo> Walk(DirectoryInfo folder)
    {
        foreach (var entry in folder.EnumerateFileSystemInfos())
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) && entry.LinkTarget != null) continue;
            yield return entry;
            if (entry is DirectoryInfo inner) foreach (var deeper in Walk(inner)) yield return deeper;
        }
    }

    public static void TarGz(string folder, string output)
    {
        using var gzip = new GZipStream(File.Create(output), CompressionLevel.Optimal);
        TarFile.CreateFromDirectory(folder, gzip, false);
    }

    public static async Task Extract(string archive, string folder, CancellationToken cancel)
    {
        Directory.CreateDirectory(folder);
        var name = Path.GetFileName(archive).ToLowerInvariant();
        try
        {
            // .NET refuses entries that would land outside the folder ("..\..\file").
            if (name.EndsWith(".zip")) { await ZipFile.ExtractToDirectoryAsync(archive, folder, cancel); }
            else if (name.EndsWith(".tar")) await TarFile.ExtractToDirectoryAsync(archive, folder, false, cancel);
            else if (name.EndsWith(".tar.gz") || name.EndsWith(".tgz"))
            {
                await using var gzip = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress);
                await TarFile.ExtractToDirectoryAsync(gzip, folder, false, cancel);
            }
            else if (name.EndsWith(".gz"))
            {
                await using var gzip = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress);
                await using var output = File.Create(Path.Combine(folder, Path.GetFileNameWithoutExtension(archive)));
                await gzip.CopyToAsync(output, cancel);
            }
            else await Engines.Run(Path.Combine(Environment.SystemDirectory, "tar.exe"), ["-xf", archive, "-C", folder], cancel);
        }
        catch (InvalidDataException) { throw new KumquatException(Problem.Unreadable, archive); }
        var clutter = Path.Combine(folder, "__MACOSX");
        if (Directory.Exists(clutter)) Directory.Delete(clutter, true);
    }
}
