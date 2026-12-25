namespace KumquatCore;

/// <summary>The broad family a file belongs to. Kumquat picks which actions to offer from this.</summary>
public enum FileKind { Image, Pdf, Document, Data, Ebook, Subtitle, Office, Video, Audio, Archive, Folder, Other }

public static class FileKinds
{
    static HashSet<string> Set(string list) => [.. list.Split(' ')];

    static readonly HashSet<string> Images = Set("jpg jpeg jpe jfif png heic heif avif webp jxl tif tiff gif bmp ico icns psd svg tga dds jp2 qoi cr2 cr3 nef arw dng raf orf rw2 pef srw");
    static readonly HashSet<string> Documents = Set("txt text md markdown rtf html htm docx log xml yaml yml");
    static readonly HashSet<string> Data = Set("csv tsv json jsonl ndjson xlsx vcf");
    static readonly HashSet<string> Office = Set("doc odt xls ods ppt pptx odp");
    static readonly HashSet<string> Subtitles = Set("srt vtt ass ssa");
    static readonly HashSet<string> Videos = Set("mp4 mov m4v webm mkv avi flv wmv mpeg mpg ts m2ts ogv vob 3gp");
    static readonly HashSet<string> Audios = Set("mp3 m4a wav aiff aif flac ogg oga opus wma ape wv ac3 dts amr aac");
    internal static readonly string[] ArchiveSuffixes = [".tar.gz", ".tar.bz2", ".tar.xz", ".zip", ".tar", ".tgz", ".tbz2", ".tbz", ".txz", ".gz", ".7z", ".rar"];

    public static string Ext(string path) => Path.GetExtension(path).TrimStart('.').ToLowerInvariant();

    public static FileKind Of(string path)
    {
        if (Directory.Exists(path)) return FileKind.Folder;
        var name = Path.GetFileName(path).ToLowerInvariant();
        if (ArchiveSuffixes.Any(name.EndsWith)) return FileKind.Archive;
        var ext = Ext(path);
        if (ext == "pdf") return FileKind.Pdf;
        if (ext == "epub") return FileKind.Ebook;
        if (Images.Contains(ext)) return FileKind.Image;
        if (Data.Contains(ext)) return FileKind.Data;
        if (Office.Contains(ext)) return FileKind.Office;
        if (Subtitles.Contains(ext)) return FileKind.Subtitle;
        if (Documents.Contains(ext)) return FileKind.Document;
        if (Videos.Contains(ext)) return FileKind.Video;
        if (Audios.Contains(ext)) return FileKind.Audio;
        return FileKind.Other;
    }

    /// <summary>The name without its extension; archives lose all of theirs ("a.tar.gz" → "a").</summary>
    public static string Stem(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\', '/'));
        if (Directory.Exists(path)) return name;
        var suffix = ArchiveSuffixes.FirstOrDefault(s => name.EndsWith(s, StringComparison.OrdinalIgnoreCase));
        return suffix != null ? name[..^suffix.Length] : Path.GetFileNameWithoutExtension(name);
    }

    public static string Title(FileKind kind) => kind switch
    {
        FileKind.Image => Loc.L("Images"),
        FileKind.Pdf => Loc.L("PDFs"),
        FileKind.Document => Loc.L("Documents"),
        FileKind.Data => Loc.L("Spreadsheets & data"),
        FileKind.Ebook => Loc.L("E-books"),
        FileKind.Subtitle => Loc.L("Subtitles"),
        FileKind.Office => Loc.L("Office (LibreOffice)"),
        FileKind.Video => Loc.L("Video"),
        FileKind.Audio => Loc.L("Audio"),
        FileKind.Archive => Loc.L("Archives"),
        FileKind.Folder => Loc.L("Folders"),
        _ => Loc.L("Other"),
    };
}

/// <summary>Every file format Kumquat can write on Windows. Names match the Mac app's.</summary>
public enum OutputFormat
{
    jpg, png, avif, webp, jxl, tiff, gif, bmp, ico, psd,
    pdf, docx, rtf, txt, md, html, epub, pptx,
    csv, tsv, json, jsonl, yaml, xlsx,
    srt, vtt,
    mp4, mov, m4v, webm, mkv, avi,
    m4a, mp3, wav, aiff, flac, ogg, opus,
    zip, tgz,
}

public static class Formats
{
    public static string Extension(this OutputFormat f) => f == OutputFormat.tgz ? "tar.gz" : f.ToString();
    public static string Label(this OutputFormat f) => f == OutputFormat.tgz ? "TAR.GZ" : f.ToString().ToUpperInvariant();

    /// <summary>Whether this output format is the source file's own format.</summary>
    public static bool Matches(this OutputFormat f, string path)
    {
        var ext = FileKinds.Ext(path);
        return f switch
        {
            OutputFormat.jpg => ext is "jpg" or "jpeg" or "jpe" or "jfif",
            OutputFormat.tiff => ext is "tif" or "tiff",
            OutputFormat.html => ext is "html" or "htm",
            OutputFormat.md => ext is "md" or "markdown",
            OutputFormat.yaml => ext is "yaml" or "yml",
            OutputFormat.jsonl => ext is "jsonl" or "ndjson",
            OutputFormat.aiff => ext is "aif" or "aiff",
            OutputFormat.ogg => ext is "ogg" or "oga",
            OutputFormat.tgz => ext == "tgz" || path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase),
            _ => ext == f.ToString(),
        };
    }

    public static OutputFormat? Parse(string name) => name.ToLowerInvariant().TrimStart('.') switch
    {
        "jpeg" => OutputFormat.jpg,
        "tif" => OutputFormat.tiff,
        "aif" => OutputFormat.aiff,
        "markdown" => OutputFormat.md,
        "yml" => OutputFormat.yaml,
        "ndjson" => OutputFormat.jsonl,
        "htm" => OutputFormat.html,
        "tar.gz" => OutputFormat.tgz,
        var n when n.All(char.IsLetterOrDigit) && !n.All(char.IsDigit) && Enum.TryParse<OutputFormat>(n, out var f) => f,
        _ => null,
    };
}

/// <summary>Tools live on the second page of the ring. Names match the Mac app's.</summary>
public enum ToolId
{
    compress, fitSize, resize, crop, addBackground, removeBackground, rotate, flip, grayscale, stripMetadata, extractText,
    merge, split, pages, rotatePDF, watermark, numberPages, protect, unlock, compressPDF, extractPDFText, longImage,
    compressVideo, fitVideo, mute, frames,
    zip, extract,
}

/// <summary>One slice of the ring: a format or a tool.</summary>
public readonly record struct KQAction(OutputFormat? Format, ToolId? Tool)
{
    public static KQAction To(OutputFormat f) => new(f, null);
    public static KQAction Use(ToolId t) => new(null, t);

    /// <summary>Stable identifier, used to store which slices are off.</summary>
    public string Id => Format is { } f ? $"convert.{f}" : $"tool.{Tool}";

    public static KQAction? FromId(string id)
    {
        var parts = id.Split('.', 2);
        if (parts.Length != 2) return null;
        if (parts[0] == "convert" && Enum.TryParse<OutputFormat>(parts[1], out var f)) return To(f);
        if (parts[0] == "tool" && Enum.TryParse<ToolId>(parts[1], out var t)) return Use(t);
        return null;
    }

    public bool NeedsEditor => Tool is ToolId.crop or ToolId.addBackground or ToolId.resize or ToolId.protect or ToolId.unlock or ToolId.pages or ToolId.watermark;

    public string Title => Format is { } f ? f.Label() : Tool switch
    {
        ToolId.compress or ToolId.compressPDF or ToolId.compressVideo => Loc.L("Compress"),
        ToolId.fitSize or ToolId.fitVideo => Loc.L("Fit Size"),
        ToolId.resize => Loc.L("Resize"),
        ToolId.crop => Loc.L("Crop"),
        ToolId.addBackground => Loc.L("Add BG"),
        ToolId.removeBackground => Loc.L("Remove BG"),
        ToolId.rotate or ToolId.rotatePDF => Loc.L("Rotate"),
        ToolId.flip => Loc.L("Flip"),
        ToolId.grayscale => Loc.L("B&W"),
        ToolId.stripMetadata => Loc.L("Metadata"),
        ToolId.extractText or ToolId.extractPDFText => Loc.L("Get Text"),
        ToolId.merge => Loc.L("Merge"),
        ToolId.split => Loc.L("Split"),
        ToolId.pages => Loc.L("Pick Pages"),
        ToolId.watermark => Loc.L("Watermark"),
        ToolId.numberPages => Loc.L("Number"),
        ToolId.protect => Loc.L("Protect"),
        ToolId.unlock => Loc.L("Unlock"),
        ToolId.longImage => Loc.L("One Image"),
        ToolId.mute => Loc.L("Mute"),
        ToolId.frames => Loc.L("Frames"),
        ToolId.extract => Loc.L("Extract"),
        _ => "ZIP",
    };

    public string Explanation => Tool switch
    {
        ToolId.compress => Loc.L("Smaller file, same look"),
        ToolId.compressPDF => Loc.L("Shrinks images inside the PDF"),
        ToolId.compressVideo => Loc.L("HEVC, up to 1080p"),
        ToolId.fitSize or ToolId.fitVideo => Loc.L("Make it small enough to send"),
        ToolId.resize => Loc.L("Pick a new size"),
        ToolId.crop => Loc.L("Free or fixed ratio"),
        ToolId.addBackground => Loc.L("Pretty backdrop for screenshots"),
        ToolId.removeBackground => Loc.L("Cut out a plain background"),
        ToolId.rotate or ToolId.rotatePDF => Loc.L("90° clockwise"),
        ToolId.flip => Loc.L("Mirror horizontally"),
        ToolId.grayscale => Loc.L("Black and white"),
        ToolId.stripMetadata => Loc.L("Remove location and camera data"),
        ToolId.extractText => Loc.L("Recognize text in the image"),
        ToolId.extractPDFText => Loc.L("Text layer, or OCR for scans"),
        ToolId.merge => Loc.L("Combine files into one PDF"),
        ToolId.split => Loc.L("One PDF per page"),
        ToolId.pages => Loc.L("Keep only the pages you want"),
        ToolId.watermark => Loc.L("Your text across every page"),
        ToolId.numberPages => Loc.L("Page numbers at the bottom"),
        ToolId.protect => Loc.L("Add a password"),
        ToolId.unlock => Loc.L("Remove the password"),
        ToolId.longImage => Loc.L("All pages as one tall picture"),
        ToolId.mute => Loc.L("Remove the audio track"),
        ToolId.frames => Loc.L("Every frame as a JPG, in a folder"),
        ToolId.zip => Loc.L("Compress files and folders into a ZIP"),
        ToolId.extract => Loc.L("Unpack ZIP, RAR, 7Z, TAR and more"),
        _ => "",
    };

    /// <summary>The words added to file names, e.g. "Photo Compressed.jpg".</summary>
    public static string EnglishSuffix(ToolId tool) => tool switch
    {
        ToolId.compress or ToolId.compressPDF or ToolId.compressVideo or ToolId.fitSize or ToolId.fitVideo => "Compressed",
        ToolId.resize => "Resized",
        ToolId.crop => "Cropped",
        ToolId.addBackground => "With Background",
        ToolId.removeBackground => "No Background",
        ToolId.rotate or ToolId.rotatePDF => "Rotated",
        ToolId.flip => "Flipped",
        ToolId.grayscale => "B&W",
        ToolId.stripMetadata => "Clean",
        ToolId.extractText or ToolId.extractPDFText => "Text",
        ToolId.merge => "Merged",
        ToolId.split => "Page",
        ToolId.pages => "Pages",
        ToolId.watermark => "Watermarked",
        ToolId.numberPages => "Numbered",
        ToolId.protect => "Protected",
        ToolId.unlock => "Unlocked",
        ToolId.mute => "Muted",
        ToolId.longImage => "Long",
        ToolId.frames => "Frames",
        ToolId.zip => "Archive",
        _ => "Extracted",
    };

    public static string LocalSuffix(ToolId tool) =>
        string.Join("-", Loc.L(EnglishSuffix(tool)).Split(Path.GetInvalidFileNameChars()));
}

/// <summary>Which actions make sense for a group of files.</summary>
public static class Catalog
{
    static readonly OutputFormat[] None = [];

    public static List<KQAction> Convert(IReadOnlyList<string> files, Engines? engines = null)
    {
        if (files.Count == 0) return [];
        var e = engines ?? Engines.Current;
        var kinds = files.Select(FileKinds.Of).ToHashSet();
        if (kinds.Count > 1) return kinds.IsSubsetOf([FileKind.Image, FileKind.Pdf]) ? [KQAction.To(OutputFormat.pdf)] : [];
        var ext = FileKinds.Ext(files[0]);
        OutputFormat[] formats = kinds.First() switch
        {
            FileKind.Image => [OutputFormat.jpg, OutputFormat.png, OutputFormat.webp, OutputFormat.pdf, OutputFormat.avif, OutputFormat.jxl, OutputFormat.tiff, OutputFormat.gif, OutputFormat.ico, OutputFormat.bmp, OutputFormat.psd],
            FileKind.Pdf => [OutputFormat.jpg, OutputFormat.png, OutputFormat.docx, OutputFormat.txt, OutputFormat.md, OutputFormat.epub, OutputFormat.rtf, OutputFormat.tiff, OutputFormat.html],
            FileKind.Document => [OutputFormat.pdf, OutputFormat.docx, OutputFormat.epub, OutputFormat.txt, OutputFormat.md, OutputFormat.rtf, OutputFormat.html],
            FileKind.Ebook => [OutputFormat.pdf, OutputFormat.docx, OutputFormat.txt, OutputFormat.md, OutputFormat.html, OutputFormat.rtf],
            FileKind.Data => [OutputFormat.xlsx, OutputFormat.csv, OutputFormat.json, OutputFormat.md, OutputFormat.tsv, OutputFormat.yaml, OutputFormat.jsonl, OutputFormat.html, OutputFormat.pdf],
            FileKind.Subtitle => [OutputFormat.srt, OutputFormat.vtt, OutputFormat.txt],
            FileKind.Archive => [OutputFormat.zip, OutputFormat.tgz],
            FileKind.Office when e.SOffice != null => ext switch
            {
                "xls" or "ods" => [OutputFormat.pdf, OutputFormat.xlsx, OutputFormat.csv, OutputFormat.html],
                "ppt" or "odp" => [OutputFormat.pdf, OutputFormat.pptx],
                "pptx" => [OutputFormat.pdf],
                _ => [OutputFormat.pdf, OutputFormat.docx, OutputFormat.txt],
            },
            FileKind.Video when e.FFmpeg != null => [OutputFormat.mp4, OutputFormat.mov, OutputFormat.gif, OutputFormat.mp3, OutputFormat.m4a, OutputFormat.webm, OutputFormat.mkv, OutputFormat.avi, OutputFormat.m4v],
            FileKind.Audio when e.FFmpeg != null => [OutputFormat.mp3, OutputFormat.m4a, OutputFormat.wav, OutputFormat.flac, OutputFormat.ogg, OutputFormat.opus, OutputFormat.aiff],
            _ => None,
        };
        // Don't offer the format the file already has (unless several files have different ones).
        return formats.Where(f => !(files.Count == 1 && f.Matches(files[0]))).Select(KQAction.To).ToList();
    }

    public static List<KQAction> Tools(IReadOnlyList<string> files, Engines? engines = null)
    {
        var e = engines ?? Engines.Current;
        var kinds = files.Select(FileKinds.Of).ToHashSet();
        List<ToolId> tools;
        if (kinds.Count > 1)
        {
            tools = kinds.IsSubsetOf([FileKind.Image, FileKind.Pdf]) ? [ToolId.merge, ToolId.zip] : [ToolId.zip];
        }
        else
        {
            tools = kinds.FirstOrDefault(FileKind.Other) switch
            {
                FileKind.Image => [ToolId.compress, ToolId.fitSize, ToolId.resize, ToolId.crop, ToolId.addBackground, ToolId.removeBackground, ToolId.stripMetadata, ToolId.extractText, ToolId.rotate, ToolId.flip, ToolId.grayscale, ToolId.zip],
                FileKind.Pdf => [ToolId.compressPDF, ToolId.split, ToolId.pages, ToolId.rotatePDF, ToolId.watermark, ToolId.numberPages, ToolId.protect, ToolId.unlock, ToolId.extractPDFText, ToolId.longImage, ToolId.zip],
                FileKind.Video when e.FFmpeg != null => [ToolId.compressVideo, ToolId.fitVideo, ToolId.mute, ToolId.frames, ToolId.zip],
                FileKind.Archive => [ToolId.extract],
                _ => [ToolId.zip],
            };
            if (kinds.Contains(FileKind.Pdf) && files.Count > 1) tools.Insert(0, ToolId.merge);
        }
        return tools.Select(KQAction.Use).ToList();
    }

    /// <summary>Every action that can appear for a kind, for Settings.</summary>
    public static (List<KQAction> Convert, List<KQAction> Tools) All(FileKind kind)
    {
        var all = new Engines { FFmpeg = "x", SOffice = "x", Ghostscript = "x" };
        string[] samples = kind switch
        {
            FileKind.Image => ["a.heic"], FileKind.Pdf => ["a.pdf", "b.pdf"], FileKind.Document => ["a.log"],
            FileKind.Data => ["a.vcf"], FileKind.Ebook => ["a.epub"], FileKind.Subtitle => ["a.ass"], FileKind.Office => ["a.xls"],
            FileKind.Video => ["a.flv"], FileKind.Audio => ["a.wma"], FileKind.Archive => ["a.rar"], _ => ["a.unknown"],
        };
        return (Convert(samples, all), Tools(samples, all));
    }
}
