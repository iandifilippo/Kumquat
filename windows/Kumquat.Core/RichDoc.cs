using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace KumquatCore;

public sealed record Run(string Text, bool Bold = false, bool Italic = false, bool Code = false, string? Link = null);
public enum BlockKind { Paragraph, Heading, Bullet, Numbered, Quote, Code, Table, Picture, PageBreak }

/// <summary>A PNG or JPEG and the size to show it at, in points.</summary>
public sealed record Picture(byte[] Data, string Type, double Width, double Height)
{
    /// <summary>The same picture, no bigger than the text area of a page.</summary>
    public (double Width, double Height) On(double width = 451, double height = 640)
    {
        var scale = Math.Min(1, Math.Min(width / Math.Max(Width, 1), height / Math.Max(Height, 1)));
        return (Math.Max(Width * scale, 1), Math.Max(Height * scale, 1));
    }
}

/// <summary>One paragraph, heading, list item, code block, table or picture (whose text is its description).</summary>
public sealed record Block(BlockKind Kind, List<Run> Runs, int Level = 0, List<List<string>>? Rows = null, Picture? Picture = null)
{
    public string Text => string.Concat(Runs.Select(r => r.Text));
}

/// <summary>A document as Kumquat sees it: text with structure, whatever file it came from.</summary>
public static partial class RichDoc
{
    static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";

    /// <summary>Text that XML can store: PDFs and logs may hold control characters that would make a DOCX or EPUB unreadable.</summary>
    internal static string Clean(string s) => InvalidXml().Replace(s, "");
    [GeneratedRegex(@"[\x00-\x08\x0B\x0C\x0E-\x1F\uFFFE\uFFFF]|[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]")]
    private static partial Regex InvalidXml();

    // MARK: Reading

    public static List<Block> Read(string path)
    {
        try
        {
            return FileKinds.Ext(path) switch
            {
                "md" or "markdown" => FromMarkdown(Texts.Read(path), Beside(path)),
                "html" or "htm" => FromHtml(Texts.Read(path), Beside(path)),
                "docx" => FromDocx(path),
                "rtf" => FromRtf(path),
                "epub" => FromEpub(path),
                "txt" or "text" => FromText(Texts.Read(path)),
                _ => [new Block(BlockKind.Code, [new Run(Texts.Read(path), Code: true)])],
            };
        }
        catch (Exception e) when (e is InvalidDataException or System.Xml.XmlException or KeyNotFoundException) { throw new KumquatException(Problem.Unreadable, path); }
    }

    public static List<Block> FromText(string text) =>
        text.ReplaceLineEndings("\n").Split('\n').Select(line => new Block(BlockKind.Paragraph, [new Run(line)])).ToList();

    /// <summary>
    /// Finds the pictures a page refers to, only in the page's own folder: a page from the internet must not be
    /// able to pull in other files, or make Windows contact another computer.
    /// </summary>
    static Func<string, byte[]?> Beside(string path)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        // A drive's own folder (E:\) already ends in one.
        if (!Path.EndsInDirectorySeparator(folder)) folder += Path.DirectorySeparatorChar;
        return address =>
        {
            try
            {
                var file = Path.GetFullPath(Path.Combine(folder, Uri.UnescapeDataString(address.Split('?', '#')[0])));
                return file.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && File.Exists(file) ? File.ReadAllBytes(file) : null;
            }
            catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException) { return null; }
        };
    }

    public static List<Block> FromMarkdown(string text, Func<string, byte[]?>? files = null)
    {
        var pipeline = new Markdig.MarkdownPipelineBuilder();
        Markdig.MarkdownExtensions.UsePipeTables(pipeline);
        Markdig.MarkdownExtensions.UseEmphasisExtras(pipeline);
        return FromHtml(Markdig.Markdown.ToHtml(text, pipeline.Build()), files);
    }

    /// <param name="files">Returns the contents of a picture the page refers to.</param>
    public static List<Block> FromHtml(string html, Func<string, byte[]?>? files = null)
    {
        var body = new HtmlParser().ParseDocument(html).Body;
        var walker = new HtmlWalker(files);
        if (body != null) walker.Children(body, new Run(""));
        walker.Flush();
        return walker.Blocks;
    }

    sealed partial class HtmlWalker(Func<string, byte[]?>? files)
    {
        public readonly List<Block> Blocks = [];
        List<Run> runs = [];
        BlockKind kind = BlockKind.Paragraph;
        int level;

        [GeneratedRegex(@"\s+")] private static partial Regex Spaces();

        public void Flush()
        {
            if (runs.Count > 0 && runs[^1] is var last) runs[^1] = last with { Text = kind == BlockKind.Code ? last.Text.TrimEnd('\n') : last.Text.TrimEnd() };
            if (runs.Any(r => r.Text.Trim().Length > 0)) Blocks.Add(new Block(kind, runs, level));
            runs = [];
        }

        void Start(BlockKind k, int l = 0) { Flush(); kind = k; level = l; }

        void Add(string text, Run style)
        {
            if (kind != BlockKind.Code)
            {
                text = Spaces().Replace(text, " ");
                if (runs.Count == 0 || runs[^1].Text.EndsWith(' ') || runs[^1].Text.EndsWith('\n')) text = text.TrimStart(' ');
            }
            if (text.Length > 0) runs.Add(style with { Text = text });
        }

        public void Children(INode node, Run style)
        {
            foreach (var child in node.ChildNodes)
            {
                if (child is IText t) Add(t.Data, style);
                else if (child is IElement e) Element(e, style);
            }
        }

        void Picture(IElement e, Run style)
        {
            var address = e.GetAttribute("src") ?? e.GetAttribute("xlink:href") ?? e.GetAttribute("href") ?? "";
            var alt = Spaces().Replace(e.GetAttribute("alt") ?? "", " ").Trim();
            byte[]? data = null;
            var name = address.Split('?', '#')[0];
            if (address.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) && address.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase) is > 0 and var at)
            {
                name = "picture." + address["data:image/".Length..at].Split('+', ';')[0];
                try { data = System.Convert.FromBase64String(Uri.UnescapeDataString(address[(at + 8)..])); }
                catch (FormatException) { }
            }
            else if (!address.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) data = files?.Invoke(address);
            else name = "";
            if ((data == null ? null : Images.ForDocument(data, name)) is not { } picture)
            {
                // Say what is missing instead of dropping it silently.
                var label = alt.Length > 0 ? alt : name[(name.LastIndexOf('/') + 1)..];
                if (label.Length > 0) Add($"[{label}]", style);
                return;
            }
            if (double.TryParse(e.GetAttribute("width"), CultureInfo.InvariantCulture, out var width) && width is > 0 and < 10_000)
                picture = picture with { Width = width * 0.75, Height = picture.Height * width * 0.75 / picture.Width };
            Flush();
            Blocks.Add(new Block(BlockKind.Picture, [new Run(alt)], Picture: picture));
            if (kind is BlockKind.Bullet or BlockKind.Numbered) (kind, level) = (BlockKind.Paragraph, 0);
        }

        void Element(IElement e, Run style)
        {
            switch (e.LocalName)
            {
                case "script" or "style" or "head" or "template" or "noscript": return;
                case "img" or "image": Picture(e, style); return;
                case "br": runs.Add(style with { Text = "\n" }); return;
                case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
                    Start(BlockKind.Heading, e.LocalName[1] - '0'); Children(e, style); Start(BlockKind.Paragraph); return;
                case "blockquote":
                    var before = Blocks.Count;
                    Start(BlockKind.Paragraph); Children(e, style); Flush();
                    for (var i = Math.Min(before, Blocks.Count); i < Blocks.Count; i++) if (Blocks[i].Kind == BlockKind.Paragraph) Blocks[i] = Blocks[i] with { Kind = BlockKind.Quote };
                    return;
                case "pre": Start(BlockKind.Code); Children(e, style with { Code = true }); Start(BlockKind.Paragraph); return;
                case "li":
                    var depth = 0;
                    for (var p = e.ParentElement; p != null; p = p.ParentElement) if (p.LocalName is "ul" or "ol") depth++;
                    Start(e.ParentElement?.LocalName == "ol" ? BlockKind.Numbered : BlockKind.Bullet, Math.Max(0, depth - 1));
                    foreach (var child in e.ChildNodes)
                    {
                        // A <p> directly inside a list item is the item's own text.
                        if (child is IElement { LocalName: "p" } p) { if (runs.Count > 0) Flush(); Children(p, style); }
                        else if (child is IText t) Add(t.Data, style);
                        else if (child is IElement c) Element(c, style);
                    }
                    Start(BlockKind.Paragraph);
                    return;
                case "table":
                    Flush();
                    var rows = e.QuerySelectorAll("tr").Select(r => r.Children.Where(c => c.LocalName is "td" or "th").Select(c => Spaces().Replace(c.TextContent, " ").Trim()).ToList()).Where(r => r.Count > 0).ToList();
                    if (rows.Count > 0) Blocks.Add(new Block(BlockKind.Table, [], Rows: rows));
                    // Cells hold text only, so their pictures follow the table.
                    foreach (var picture in e.QuerySelectorAll("img")) Picture(picture, style);
                    Flush();
                    return;
                case "b" or "strong": Children(e, style with { Bold = true }); return;
                case "i" or "em": Children(e, style with { Italic = true }); return;
                case "code" or "kbd" or "samp" or "tt": Children(e, style with { Code = true }); return;
                case "a": Children(e, style with { Link = SafeLink(e.GetAttribute("href")) }); return;
                case "p" or "div" or "section" or "article" or "main" or "header" or "footer" or "ul" or "ol" or "figure" or "hr" or "dl" or "dt" or "dd" or "address" or "aside" or "nav":
                    Flush();
                    if (kind is not BlockKind.Code) { kind = BlockKind.Paragraph; level = 0; }
                    Children(e, style); Flush(); return;
                default: Children(e, style); return;
            }
        }
    }

    static string? SafeLink(string? href) =>
        Uri.TryCreate(href, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto" ? uri.AbsoluteUri : null;

    static XDocument Xml(ZipArchive zip, string name)
    {
        using var stream = (zip.GetEntry(name) ?? throw new InvalidDataException(name)).Open();
        return XDocument.Load(stream, LoadOptions.PreserveWhitespace);
    }

    static List<Block> FromDocx(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var body = Xml(zip, "word/document.xml").Root!.Element(W + "body")!;
        var links = zip.GetEntry("word/_rels/document.xml.rels") == null ? [] :
            Xml(zip, "word/_rels/document.xml.rels").Descendants(Rel + "Relationship").ToDictionary(r => (string)r.Attribute("Id")!, r => (string?)r.Attribute("Target"));
        // Styles are named in the writer's language, but their ids or outline levels say which are headings.
        var headings = new Dictionary<string, int>();
        if (zip.GetEntry("word/styles.xml") != null)
            foreach (var style in Xml(zip, "word/styles.xml").Descendants(W + "style"))
            {
                var name = (string?)style.Element(W + "name")?.Attribute(W + "val") ?? "";
                if ((string?)style.Descendants(W + "outlineLvl").FirstOrDefault()?.Attribute(W + "val") is { } l && int.TryParse(l, out var n) && n < 6) headings[(string)style.Attribute(W + "styleId")!] = n + 1;
                else if (name.Equals("title", StringComparison.OrdinalIgnoreCase)) headings[(string)style.Attribute(W + "styleId")!] = 1;
            }
        // Lists: which numbering definitions are bullets.
        var bullets = new HashSet<string>();
        if (zip.GetEntry("word/numbering.xml") != null)
        {
            var numbering = Xml(zip, "word/numbering.xml").Root!;
            var kinds = numbering.Elements(W + "abstractNum").ToDictionary(a => (string)a.Attribute(W + "abstractNumId")!, a => (string?)a.Descendants(W + "numFmt").FirstOrDefault()?.Attribute(W + "val"));
            foreach (var num in numbering.Elements(W + "num"))
                if (kinds.GetValueOrDefault((string?)num.Element(W + "abstractNumId")?.Attribute(W + "val") ?? "") == "bullet") bullets.Add((string)num.Attribute(W + "numId")!);
        }

        static bool On(XElement? props, string name) => props?.Element(W + name) is { } e && (string?)e.Attribute(W + "val") is not ("0" or "false" or "none");

        List<Run> Runs(XElement paragraph)
        {
            var runs = new List<Run>();
            foreach (var r in paragraph.Descendants(W + "r").Where(r => !r.Ancestors(W + "del").Any()))
            {
                var text = string.Concat(r.Elements().Select(e => e.Name.LocalName switch { "t" => e.Value, "tab" => "\t", "br" or "cr" => "\n", _ => "" }));
                if (text.Length == 0) continue;
                var props = r.Element(W + "rPr");
                var id = (string?)r.Ancestors(W + "hyperlink").FirstOrDefault()?.Attribute(R + "id");
                runs.Add(new Run(text, On(props, "b"), On(props, "i"), Link: id == null ? null : SafeLink(links.GetValueOrDefault(id))));
            }
            return runs;
        }

        var blocks = new List<Block>();
        void Pictures(XElement parent)
        {
            // Word stores a newer and an older version of the same drawing; the older one only counts on its own.
            var found = parent.Descendants().Where(e => e.Name.LocalName == "blip" && e.Attribute(R + "embed") != null).Select(e => (e, Id: (string)e.Attribute(R + "embed")!)).ToList();
            if (found.Count == 0) found = parent.Descendants().Where(e => e.Name.LocalName == "imagedata" && e.Attribute(R + "id") != null).Select(e => (e, Id: (string)e.Attribute(R + "id")!)).ToList();
            foreach (var (e, id) in found)
            {
                var target = links.GetValueOrDefault(id) ?? "";
                var frame = e.Ancestors().FirstOrDefault(a => a.Name.LocalName is "inline" or "anchor");
                var alt = (string?)frame?.Elements().FirstOrDefault(x => x.Name.LocalName == "docPr")?.Attribute("descr") ?? "";
                Picture? picture = null;
                if (zip.GetEntry(target.StartsWith('/') ? target[1..] : "word/" + target) is { } entry)
                {
                    using var stream = entry.Open();
                    using var data = new MemoryStream();
                    stream.CopyTo(data);
                    picture = Images.ForDocument(data.ToArray(), target);
                }
                if (picture == null) { blocks.Add(new Block(BlockKind.Paragraph, [new Run($"[{(alt.Length > 0 ? alt : target[(target.LastIndexOf('/') + 1)..])}]")])); continue; }
                var size = frame?.Elements().FirstOrDefault(x => x.Name.LocalName == "extent");
                // Word measures in 1/12700 of a point.
                if ((double?)size?.Attribute("cx") is > 0 and var cx && (double?)size?.Attribute("cy") is > 0 and var cy) picture = picture with { Width = cx / 12700, Height = cy / 12700 };
                blocks.Add(new Block(BlockKind.Picture, [new Run(alt)], Picture: picture));
            }
        }

        void Walk(XElement parent)
        {
            foreach (var e in parent.Elements())
            {
                if (e.Name == W + "tbl")
                {
                    blocks.Add(new Block(BlockKind.Table, [], Rows: e.Elements(W + "tr").Select(tr => tr.Elements(W + "tc").Select(tc => string.Join("\n", tc.Elements(W + "p").Select(p => string.Concat(Runs(p).Select(r => r.Text))))).ToList()).ToList()));
                    Pictures(e);
                }
                else if (e.Name == W + "sdt" && e.Element(W + "sdtContent") is { } content) Walk(content);
                else if (e.Name == W + "p")
                {
                    var props = e.Element(W + "pPr");
                    var num = props?.Element(W + "numPr");
                    var numId = (string?)num?.Element(W + "numId")?.Attribute(W + "val");
                    _ = int.TryParse((string?)num?.Element(W + "ilvl")?.Attribute(W + "val"), out var level);
                    if (headings.TryGetValue((string?)props?.Element(W + "pStyle")?.Attribute(W + "val") ?? "", out var h)) blocks.Add(new Block(BlockKind.Heading, Runs(e), h));
                    else if (numId is not (null or "0")) blocks.Add(new Block(bullets.Contains(numId) ? BlockKind.Bullet : BlockKind.Numbered, Runs(e), level));
                    else if (Runs(e) is var runs && (runs.Count > 0 || !e.Descendants().Any(d => d.Name.LocalName is "blip" or "imagedata"))) blocks.Add(new Block(BlockKind.Paragraph, runs));
                    Pictures(e);
                }
            }
        }
        Walk(body);
        return blocks;
    }

    /// <summary>Windows reads RTF itself; the parser needs a single-threaded apartment.</summary>
    static List<Block> FromRtf(string path)
    {
        List<Block> blocks = [];
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var doc = new System.Windows.Documents.FlowDocument();
                using (var stream = File.OpenRead(path))
                    new System.Windows.Documents.TextRange(doc.ContentStart, doc.ContentEnd).Load(stream, System.Windows.DataFormats.Rtf);
                foreach (var block in doc.Blocks) Rtf(block, blocks, BlockKind.Paragraph, 0);
            }
            catch (Exception e) { error = e; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) throw new KumquatException(Problem.Unreadable, path);
        return blocks;
    }

    static void Rtf(System.Windows.Documents.Block block, List<Block> blocks, BlockKind kind, int level)
    {
        switch (block)
        {
            case System.Windows.Documents.Paragraph p:
                var runs = new List<Run>();
                var pictures = new List<System.Windows.Controls.Image>();
                void Inlines(System.Windows.Documents.InlineCollection inlines, string? link)
                {
                    foreach (var inline in inlines)
                        switch (inline)
                        {
                            case System.Windows.Documents.Run r:
                                runs.Add(new Run(r.Text, r.FontWeight.ToOpenTypeWeight() >= 600, r.FontStyle != System.Windows.FontStyles.Normal, Link: link)); break;
                            case System.Windows.Documents.Hyperlink h: Inlines(h.Inlines, SafeLink(h.NavigateUri?.OriginalString)); break;
                            case System.Windows.Documents.Span s: Inlines(s.Inlines, link); break;
                            case System.Windows.Documents.LineBreak: runs.Add(new Run("\n")); break;
                            case System.Windows.Documents.InlineUIContainer { Child: System.Windows.Controls.Image i }: pictures.Add(i); break;
                        }
                }
                Inlines(p.Inlines, null);
                var size = p.Inlines.FirstInline?.FontSize ?? 0;
                // RTF has no headings of its own: short lines in clearly bigger type are treated as such (sizes are in 1/96 inch).
                var heading = kind == BlockKind.Paragraph && runs.Sum(r => r.Text.Length) is > 0 and < 200 ? size switch { >= 29 => 1, >= 23 => 2, >= 19 => 3, _ => 0 } : 0;
                blocks.Add(heading > 0 ? new Block(BlockKind.Heading, runs.Select(r => r with { Bold = false }).ToList(), heading) : new Block(kind, runs, level));
                foreach (var picture in pictures) RtfPicture(picture, blocks);
                break;
            case System.Windows.Documents.BlockUIContainer { Child: System.Windows.Controls.Image i }: RtfPicture(i, blocks); break;
            case System.Windows.Documents.List list:
                var ordered = list.MarkerStyle >= System.Windows.TextMarkerStyle.LowerRoman;
                foreach (var item in list.ListItems) foreach (var b in item.Blocks) Rtf(b, blocks, ordered ? BlockKind.Numbered : BlockKind.Bullet, b is System.Windows.Documents.List ? level + 1 : level);
                break;
            case System.Windows.Documents.Section s: foreach (var b in s.Blocks) Rtf(b, blocks, kind, level); break;
            case System.Windows.Documents.Table t:
                blocks.Add(new Block(BlockKind.Table, [], Rows: t.RowGroups.SelectMany(g => g.Rows).Select(r => r.Cells.Select(c => new System.Windows.Documents.TextRange(c.ContentStart, c.ContentEnd).Text.Trim()).ToList()).ToList()));
                break;
        }
    }

    static void RtfPicture(System.Windows.Controls.Image image, List<Block> blocks)
    {
        if (image.Source is not System.Windows.Media.Imaging.BitmapSource source) return;
        var png = new System.Windows.Media.Imaging.PngBitmapEncoder { Frames = { System.Windows.Media.Imaging.BitmapFrame.Create(source) } };
        using var data = new MemoryStream();
        png.Save(data);
        // Sizes come in 1/96 inch.
        var (w, h) = (double.IsNaN(image.Width) ? source.Width : image.Width, double.IsNaN(image.Height) ? source.Height : image.Height);
        blocks.Add(new Block(BlockKind.Picture, [], Picture: new Picture(data.ToArray(), "png", w * 0.75, h * 0.75)));
    }

    static List<Block> FromEpub(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        static IEnumerable<XElement> Named(XContainer x, string name) => x.Descendants().Where(e => e.Name.LocalName == name);
        var opfPath = (string)Named(Xml(zip, "META-INF/container.xml"), "rootfile").First().Attribute("full-path")!;
        var opf = Xml(zip, opfPath);
        var folder = opfPath.Contains('/') ? opfPath[..(opfPath.LastIndexOf('/') + 1)] : "";
        var manifest = Named(opf, "item").Where(i => i.Attribute("id") != null).ToDictionary(i => (string)i.Attribute("id")!, i => Uri.UnescapeDataString((string?)i.Attribute("href") ?? ""));
        var blocks = new List<Block>();
        foreach (var item in Named(opf, "itemref"))
        {
            if (!manifest.TryGetValue((string?)item.Attribute("idref") ?? "", out var href)) continue;
            var full = new Uri(new Uri("zip:///" + folder), href).AbsolutePath.TrimStart('/');
            if ((zip.GetEntry(folder + href) ?? zip.GetEntry(Uri.UnescapeDataString(full))) is not { } entry) continue;
            byte[]? File(string address)
            {
                var from = new Uri("zip:///" + string.Join('/', entry.FullName.Split('/').Select(Uri.EscapeDataString)));
                if (!Uri.TryCreate(from, address, out var there) || there.Scheme != "zip" || zip.GetEntry(Uri.UnescapeDataString(there.AbsolutePath).TrimStart('/')) is not { } picture) return null;
                using var stream = picture.Open();
                using var data = new MemoryStream();
                stream.CopyTo(data);
                return data.ToArray();
            }
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            if (blocks.Count > 0) blocks.Add(new Block(BlockKind.PageBreak, []));
            blocks.AddRange(FromHtml(reader.ReadToEnd(), File));
        }
        return blocks.Count == 0 ? throw new KumquatException(Problem.NoText) : blocks;
    }

    // MARK: Writing

    public static async Task Write(List<Block> doc, string path, OutputFormat format, string title, CancellationToken cancel)
    {
        // Plain text and Markdown are a single text file: there is nowhere to put pictures.
        if (format is OutputFormat.txt or OutputFormat.md) doc = doc.Where(b => b.Kind != BlockKind.Picture).ToList();
        switch (format)
        {
            case OutputFormat.txt: await File.WriteAllTextAsync(path, ToText(doc), cancel); break;
            case OutputFormat.md: await File.WriteAllTextAsync(path, ToMarkdown(doc), cancel); break;
            case OutputFormat.html: await File.WriteAllTextAsync(path, Page(ToHtml(doc), title), cancel); break;
            case OutputFormat.rtf: await File.WriteAllTextAsync(path, ToRtf(doc), Encoding.ASCII, cancel); break;
            case OutputFormat.docx: WriteDocx(doc, path); break;
            case OutputFormat.epub: WriteEpub(doc, path, title); break;
            case OutputFormat.pdf: await HtmlPdf.Write(Page(ToHtml(doc), title), path, cancel); break;
            default: throw new KumquatException(Problem.Unsupported, format.Label());
        }
    }

    /// <summary>Numbers for numbered items, restarting after anything that isn't part of the list.</summary>
    static IEnumerable<(Block Block, int Number)> Numbered(List<Block> doc)
    {
        var counters = new int[10];
        foreach (var b in doc)
        {
            // A picture inside a step doesn't end the list.
            if (b.Kind == BlockKind.Picture) { yield return (b, 0); continue; }
            var level = Math.Clamp(b.Level, 0, 9);
            if (b.Kind is BlockKind.Numbered) counters[level]++;
            if (b.Kind is not (BlockKind.Numbered or BlockKind.Bullet)) Array.Clear(counters);
            else Array.Clear(counters, level + 1, 9 - level);
            yield return (b, counters[level]);
        }
    }

    static string ToText(List<Block> doc) => string.Join(Environment.NewLine, Numbered(doc).Select(x => x.Block.Kind switch
    {
        BlockKind.Bullet => new string(' ', x.Block.Level * 2) + "• " + x.Block.Text,
        BlockKind.Numbered => new string(' ', x.Block.Level * 2) + $"{x.Number}. " + x.Block.Text,
        BlockKind.Table => string.Join(Environment.NewLine, x.Block.Rows!.Select(r => string.Join("\t", r))),
        _ => x.Block.Text,
    })) + Environment.NewLine;

    static string ToMarkdown(List<Block> doc)
    {
        var result = new StringBuilder();
        Block? previous = null;
        foreach (var (b, number) in Numbered(doc))
        {
            if (b.Kind != BlockKind.Table && b.Text.Trim().Length == 0) continue;
            var list = b.Kind is BlockKind.Bullet or BlockKind.Numbered;
            if (previous != null) result.Append(list && previous.Kind is BlockKind.Bullet or BlockKind.Numbered && list ? "\n" : "\n\n");
            var indent = new string(' ', b.Level * 3);
            result.Append(b.Kind switch
            {
                BlockKind.Heading => new string('#', Math.Clamp(b.Level, 1, 6)) + " " + b.Text.Trim(),
                BlockKind.Bullet => indent + "- " + Inline(b),
                BlockKind.Numbered => indent + $"{number}. " + Inline(b),
                BlockKind.Quote => "> " + Inline(b).Replace("\n", "\n> "),
                BlockKind.Code => $"```\n{b.Text}\n```",
                BlockKind.Table => DataFiles.Markdown(b.Rows!).TrimEnd('\n'),
                _ => Inline(b),
            });
            previous = b;
        }
        return result.Append('\n').ToString();

        static string Inline(Block b) => string.Concat(b.Runs.Select(r =>
        {
            var core = r.Text.Trim(' ');
            if (core.Trim().Length == 0) return r.Text;
            // Markers must touch the words, not the spaces around them.
            var start = r.Text.IndexOf(core, StringComparison.Ordinal);
            var word = r.Code ? $"`{core}`" : r.Italic ? $"*{core}*" : core;
            if (r.Bold && !r.Code) word = $"**{word}**";
            if (r.Link != null) word = $"[{word}]({r.Link})";
            return r.Text[..start] + word + r.Text[(start + core.Length)..];
        })).Trim();
    }

    internal static string Esc(string s) => Clean(s).Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    /// <summary>Well-formed XHTML, so the same markup works in HTML files, e-books and PDF.</summary>
    /// <param name="address">Where a picture is; by default it goes into the page itself.</param>
    static string ToHtml(List<Block> doc, Func<Picture, string>? address = null)
    {
        address ??= p => $"data:image/{p.Type};base64,{System.Convert.ToBase64String(p.Data)}";
        var html = new StringBuilder();
        foreach (var (b, number) in Numbered(doc))
        {
            var text = string.Concat(b.Runs.Select(r =>
            {
                var t = Esc(r.Text);
                if (b.Kind != BlockKind.Code) t = t.Replace("\n", "<br/>");
                if (r.Code && b.Kind != BlockKind.Code) t = $"<code>{t}</code>";
                if (r.Italic) t = $"<em>{t}</em>";
                if (r.Bold) t = $"<strong>{t}</strong>";
                return r.Link != null ? $"<a href=\"{Esc(r.Link)}\">{t}</a>" : t;
            }));
            var indent = $"margin:.2em 0 .2em {(b.Level * 1.5 + 1.5).ToString(CultureInfo.InvariantCulture)}em";
            html.Append(b.Kind switch
            {
                BlockKind.Heading => $"<h{Math.Clamp(b.Level, 1, 6)}>{text}</h{Math.Clamp(b.Level, 1, 6)}>\n",
                BlockKind.Bullet => $"<ul style=\"{indent}\"><li>{text}</li></ul>\n",
                BlockKind.Numbered => $"<ol start=\"{number}\" style=\"{indent}\"><li>{text}</li></ol>\n",
                BlockKind.Quote => $"<blockquote><p>{text}</p></blockquote>\n",
                BlockKind.Code => $"<pre>{text}</pre>\n",
                BlockKind.Table => "<table>" + string.Concat(b.Rows!.Select((r, i) => "<tr>" + string.Concat(r.Select(c => i == 0 ? $"<th>{Esc(c)}</th>" : $"<td>{Esc(c)}</td>")) + "</tr>\n")) + "</table>\n",
                BlockKind.Picture => $"<p><img src=\"{address(b.Picture!)}\" alt=\"{Esc(b.Text)}\" width=\"{Math.Round(b.Picture!.On().Width / 0.75)}\" height=\"{Math.Round(b.Picture!.On().Height / 0.75)}\"/></p>\n",
                BlockKind.PageBreak => "<div style=\"page-break-after:always\"></div>\n",
                _ => text.Length == 0 ? "<p>&#160;</p>\n" : $"<p>{text}</p>\n",
            });
        }
        return html.ToString();
    }

    const string Css = "body{font-family:'Segoe UI',system-ui,-apple-system,sans-serif;font-size:11pt;line-height:1.45;color:#1c1c1e}p{margin:.35em 0}"
        + "ul,ol{padding:0}pre,code{font-family:Consolas,monospace;font-size:10pt}pre{white-space:pre-wrap;overflow-wrap:anywhere}blockquote{margin:.5em 0 .5em 1em;padding-left:.8em;border-left:3px solid #ccc;color:#555}"
        + "table{border-collapse:collapse;margin:.6em 0;font-size:10pt}th,td{border:1px solid #ccc;padding:4px 8px;text-align:left;vertical-align:top;overflow-wrap:anywhere}th{background:#f3f3f3}tr,img{break-inside:avoid}img{max-width:100%;object-fit:contain}";

    internal static string Page(string body, string title, bool landscape = false) =>
        $"<!doctype html>\n<html><head><meta charset=\"utf-8\"/><title>{Esc(title)}</title><style>@page{{margin:2cm{(landscape ? ";size:landscape" : "")}}}{Css}</style></head><body>\n{body}</body></html>\n";

    static string ToRtf(List<Block> doc)
    {
        var rtf = new StringBuilder(@"{\rtf1\ansi\deff0{\fonttbl{\f0 Segoe UI;}{\f1 Consolas;}}\fs22 ");
        static string E(string s)
        {
            var o = new StringBuilder();
            foreach (var c in s)
                o.Append(c switch { '\\' or '{' or '}' => "\\" + c, '\n' => @"\line ", '\t' => @"\tab ", '\r' => "", < ' ' => "", <= '~' => c.ToString(), _ => $@"\u{(short)c}?" });
            return o.ToString();
        }
        foreach (var (b, number) in Numbered(doc))
        {
            if (b.Kind == BlockKind.PageBreak) { rtf.Append(@"\page "); continue; }
            if (b.Picture is { } picture)
            {
                // Sizes are in 1/20 of a point.
                var (w, h) = picture.On();
                rtf.Append($@"\pard\sa120 {{\pict\{picture.Type}blip\picwgoal{w * 20:0}\pichgoal{h * 20:0} ").Append(System.Convert.ToHexString(picture.Data)).Append("}\\par\n");
                continue;
            }
            if (b.Kind == BlockKind.Table)
            {
                var columns = Math.Max(1, b.Rows!.Max(r => r.Count));
                foreach (var row in b.Rows!)
                {
                    rtf.Append(@"\trowd\trgaph80");
                    for (var i = 1; i <= columns; i++) rtf.Append($@"\clbrdrt\brdrs\clbrdrl\brdrs\clbrdrb\brdrs\clbrdrr\brdrs\cellx{9000 * i / columns}");
                    for (var i = 0; i < columns; i++) rtf.Append($@"\pard\intbl {E(i < row.Count ? row[i] : "")}\cell");
                    rtf.Append("\\row\n");
                }
                rtf.Append(@"\pard ");
                continue;
            }
            var indent = b.Kind is BlockKind.Bullet or BlockKind.Numbered ? $@"\li{(b.Level + 1) * 360}\fi-360" : b.Kind == BlockKind.Quote ? @"\li500" : "";
            rtf.Append($@"\pard{indent}\sa120 ");
            if (b.Kind == BlockKind.Bullet) rtf.Append(@"\bullet\tab ");
            if (b.Kind == BlockKind.Numbered) rtf.Append($@"{number}.\tab ");
            foreach (var r in b.Runs)
            {
                var size = b.Kind == BlockKind.Heading ? new[] { 52, 42, 34, 30, 26, 24 }[Math.Clamp(b.Level, 1, 6) - 1] : r.Code ? 20 : 22;
                var run = $@"{{\fs{size}{(r.Code ? @"\f1" : "")}{(r.Bold || b.Kind == BlockKind.Heading ? @"\b" : "")}{(r.Italic ? @"\i" : "")} {E(r.Text)}}}";
                rtf.Append(r.Link != null ? $@"{{\field{{\*\fldinst HYPERLINK ""{E(r.Link)}""}}{{\fldrslt {run}}}}}" : run);
            }
            rtf.Append("\\par\n");
        }
        return rtf.Append('}').ToString();
    }

    static void Put(ZipArchive zip, string name, string content, CompressionLevel level = CompressionLevel.Optimal)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name, level).Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    static void Put(ZipArchive zip, string name, byte[] data)
    {
        // PNG and JPEG are compressed already.
        using var stream = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
        stream.Write(data);
    }

    const string XmlHead = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n";

    static void WriteDocx(List<Block> doc, string path)
    {
        var links = new List<string>();
        var pictures = new List<Picture>();
        var lists = 1; // numId 1 is bullets; every numbered list gets its own so it starts at 1.
        var inNumbers = false;
        var body = new StringBuilder();
        string Run(Run r, bool heading)
        {
            var props = (r.Bold && !heading ? "<w:b/>" : "") + (r.Italic ? "<w:i/>" : "") + (r.Code ? "<w:rFonts w:ascii=\"Consolas\" w:hAnsi=\"Consolas\"/>" : "") + (r.Link != null ? "<w:color w:val=\"0563C1\"/><w:u w:val=\"single\"/>" : "");
            // The schema wants fonts before bold and italic.
            if (r.Code) props = "<w:rFonts w:ascii=\"Consolas\" w:hAnsi=\"Consolas\"/>" + props.Replace("<w:rFonts w:ascii=\"Consolas\" w:hAnsi=\"Consolas\"/>", "");
            var text = string.Join("<w:br/>", r.Text.ReplaceLineEndings("\n").Split('\n').Select(line => string.Join("<w:tab/>", line.Split('\t').Select(t => $"<w:t xml:space=\"preserve\">{Esc(t)}</w:t>"))));
            var run = $"<w:r>{(props.Length > 0 ? $"<w:rPr>{props}</w:rPr>" : "")}{text}</w:r>";
            if (r.Link == null) return run;
            links.Add(r.Link);
            return $"<w:hyperlink r:id=\"link{links.Count}\">{run}</w:hyperlink>";
        }
        foreach (var b in doc)
        {
            if (b.Kind == BlockKind.Numbered && !inNumbers) lists++;
            inNumbers = b.Kind == BlockKind.Numbered || inNumbers && b.Kind is BlockKind.Bullet or BlockKind.Picture;
            if (b.Picture is { } picture)
            {
                pictures.Add(picture);
                var (w, h) = picture.On();
                var (n, size) = (pictures.Count, $"cx=\"{w * 12700:0}\" cy=\"{h * 12700:0}\"");
                body.Append($"<w:p><w:r><w:drawing><wp:inline distT=\"0\" distB=\"0\" distL=\"0\" distR=\"0\"><wp:extent {size}/><wp:docPr id=\"{n}\" name=\"Picture {n}\" descr=\"{Esc(b.Text)}\"/>"
                    + $"<a:graphic><a:graphicData uri=\"http://schemas.openxmlformats.org/drawingml/2006/picture\"><pic:pic><pic:nvPicPr><pic:cNvPr id=\"{n}\" name=\"Picture {n}\"/><pic:cNvPicPr/></pic:nvPicPr>"
                    + $"<pic:blipFill><a:blip r:embed=\"picture{n}\"/><a:stretch><a:fillRect/></a:stretch></pic:blipFill><pic:spPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext {size}/></a:xfrm><a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom></pic:spPr></pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r></w:p>");
                continue;
            }
            if (b.Kind == BlockKind.PageBreak) { body.Append("<w:p><w:r><w:br w:type=\"page\"/></w:r></w:p>"); continue; }
            if (b.Kind == BlockKind.Table)
            {
                var columns = Math.Max(1, b.Rows!.Max(r => r.Count));
                body.Append("<w:tbl><w:tblPr><w:tblW w:w=\"5000\" w:type=\"pct\"/><w:tblBorders>" + string.Concat(new[] { "top", "left", "bottom", "right", "insideH", "insideV" }.Select(s => $"<w:{s} w:val=\"single\" w:sz=\"4\" w:space=\"0\" w:color=\"BFBFBF\"/>")) + "</w:tblBorders></w:tblPr><w:tblGrid>" + string.Concat(Enumerable.Repeat($"<w:gridCol w:w=\"{9000 / columns}\"/>", columns)) + "</w:tblGrid>");
                foreach (var row in b.Rows!) body.Append("<w:tr>" + string.Concat(Enumerable.Range(0, columns).Select(i => $"<w:tc><w:tcPr><w:tcW w:w=\"{9000 / columns}\" w:type=\"dxa\"/></w:tcPr><w:p>{Run(new Run(i < row.Count ? row[i] : ""), false)}</w:p></w:tc>")) + "</w:tr>");
                body.Append("</w:tbl><w:p/>");
                continue;
            }
            var props = b.Kind switch
            {
                BlockKind.Heading => $"<w:pStyle w:val=\"Heading{Math.Clamp(b.Level, 1, 6)}\"/>",
                BlockKind.Bullet => $"<w:numPr><w:ilvl w:val=\"{Math.Clamp(b.Level, 0, 8)}\"/><w:numId w:val=\"1\"/></w:numPr>",
                BlockKind.Numbered => $"<w:numPr><w:ilvl w:val=\"{Math.Clamp(b.Level, 0, 8)}\"/><w:numId w:val=\"{lists}\"/></w:numPr>",
                BlockKind.Quote => "<w:ind w:left=\"500\"/>",
                _ => "",
            };
            body.Append($"<w:p>{(props.Length > 0 ? $"<w:pPr>{props}</w:pPr>" : "")}{string.Concat(b.Runs.Select(r => Run(r, b.Kind == BlockKind.Heading)))}</w:p>");
        }
        const string ns = "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" xmlns:wp=\"http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:pic=\"http://schemas.openxmlformats.org/drawingml/2006/picture\"";
        string Levels(bool bullet) => string.Concat(Enumerable.Range(0, 9).Select(i => $"<w:lvl w:ilvl=\"{i}\"><w:start w:val=\"1\"/><w:numFmt w:val=\"{(bullet ? "bullet" : "decimal")}\"/><w:lvlText w:val=\"{(bullet ? "•" : $"%{i + 1}.")}\"/><w:lvlJc w:val=\"left\"/><w:pPr><w:ind w:left=\"{(i + 1) * 425}\" w:hanging=\"360\"/></w:pPr></w:lvl>"));
        var sizes = new[] { 52, 42, 34, 30, 26, 24 };
        using var zip = new ZipArchive(File.Create(path), ZipArchiveMode.Create);
        Put(zip, "[Content_Types].xml", XmlHead + "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Default Extension=\"png\" ContentType=\"image/png\"/><Default Extension=\"jpeg\" ContentType=\"image/jpeg\"/><Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/><Override PartName=\"/word/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml\"/><Override PartName=\"/word/numbering.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.numbering+xml\"/></Types>");
        Put(zip, "_rels/.rels", XmlHead + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/></Relationships>");
        Put(zip, "word/_rels/document.xml.rels", XmlHead + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/><Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/numbering\" Target=\"numbering.xml\"/>" + string.Concat(links.Select((l, i) => $"<Relationship Id=\"link{i + 1}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink\" Target=\"{Esc(l)}\" TargetMode=\"External\"/>")) + string.Concat(pictures.Select((p, i) => $"<Relationship Id=\"picture{i + 1}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/image\" Target=\"media/{i + 1}.{p.Type}\"/>")) + "</Relationships>");
        for (var i = 0; i < pictures.Count; i++) Put(zip, $"word/media/{i + 1}.{pictures[i].Type}", pictures[i].Data);
        Put(zip, "word/styles.xml", XmlHead + $"<w:styles {ns}><w:docDefaults><w:rPrDefault><w:rPr><w:rFonts w:ascii=\"Calibri\" w:hAnsi=\"Calibri\" w:cs=\"Calibri\"/><w:sz w:val=\"22\"/></w:rPr></w:rPrDefault><w:pPrDefault><w:pPr><w:spacing w:after=\"120\"/></w:pPr></w:pPrDefault></w:docDefaults><w:style w:type=\"paragraph\" w:default=\"1\" w:styleId=\"Normal\"><w:name w:val=\"Normal\"/></w:style>" + string.Concat(sizes.Select((s, i) => $"<w:style w:type=\"paragraph\" w:styleId=\"Heading{i + 1}\"><w:name w:val=\"heading {i + 1}\"/><w:basedOn w:val=\"Normal\"/><w:next w:val=\"Normal\"/><w:qFormat/><w:pPr><w:keepNext/><w:spacing w:before=\"240\" w:after=\"80\"/><w:outlineLvl w:val=\"{i}\"/></w:pPr><w:rPr><w:b/><w:sz w:val=\"{s}\"/></w:rPr></w:style>")) + "</w:styles>");
        Put(zip, "word/numbering.xml", XmlHead + $"<w:numbering {ns}><w:abstractNum w:abstractNumId=\"0\">{Levels(true)}</w:abstractNum><w:abstractNum w:abstractNumId=\"1\">{Levels(false)}</w:abstractNum><w:num w:numId=\"1\"><w:abstractNumId w:val=\"0\"/></w:num>" + string.Concat(Enumerable.Range(2, lists - 1).Select(i => $"<w:num w:numId=\"{i}\"><w:abstractNumId w:val=\"1\"/><w:lvlOverride w:ilvl=\"0\"><w:startOverride w:val=\"1\"/></w:lvlOverride></w:num>")) + "</w:numbering>");
        Put(zip, "word/document.xml", XmlHead + $"<w:document {ns}><w:body>{body}<w:sectPr><w:pgSz w:w=\"11906\" w:h=\"16838\"/><w:pgMar w:top=\"1440\" w:right=\"1440\" w:bottom=\"1440\" w:left=\"1440\" w:header=\"708\" w:footer=\"708\" w:gutter=\"0\"/></w:sectPr></w:body></w:document>");
    }

    static void WriteEpub(List<Block> doc, string path, string title)
    {
        var t = Esc(title);
        var pictures = new List<Picture>();
        var text = ToHtml(doc, p => { pictures.Add(p); return $"images/{pictures.Count}.{p.Type}"; });
        const string head = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n";
        using var zip = new ZipArchive(File.Create(path), ZipArchiveMode.Create);
        // "mimetype" must come first and uncompressed.
        Put(zip, "mimetype", "application/epub+zip", CompressionLevel.NoCompression);
        Put(zip, "META-INF/container.xml", head + "<container version=\"1.0\" xmlns=\"urn:oasis:names:tc:opendocument:xmlns:container\"><rootfiles><rootfile full-path=\"OEBPS/content.opf\" media-type=\"application/oebps-package+xml\"/></rootfiles></container>");
        Put(zip, "OEBPS/content.opf", head + $"<package xmlns=\"http://www.idpf.org/2007/opf\" version=\"3.0\" unique-identifier=\"uid\"><metadata xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><dc:identifier id=\"uid\">urn:uuid:{Guid.NewGuid()}</dc:identifier><dc:title>{t}</dc:title><dc:language>{CultureInfo.CurrentUICulture.TwoLetterISOLanguageName}</dc:language><meta property=\"dcterms:modified\">{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}</meta></metadata><manifest><item id=\"nav\" href=\"nav.xhtml\" media-type=\"application/xhtml+xml\" properties=\"nav\"/><item id=\"text\" href=\"text.xhtml\" media-type=\"application/xhtml+xml\"/>{string.Concat(pictures.Select((p, i) => $"<item id=\"picture{i + 1}\" href=\"images/{i + 1}.{p.Type}\" media-type=\"image/{p.Type}\"/>"))}</manifest><spine><itemref idref=\"text\"/></spine></package>");
        Put(zip, "OEBPS/nav.xhtml", head + $"<html xmlns=\"http://www.w3.org/1999/xhtml\" xmlns:epub=\"http://www.idpf.org/2007/ops\"><head><title>{t}</title></head><body><nav epub:type=\"toc\"><ol><li><a href=\"text.xhtml\">{t}</a></li></ol></nav></body></html>");
        Put(zip, "OEBPS/text.xhtml", head + $"<html xmlns=\"http://www.w3.org/1999/xhtml\"><head><title>{t}</title><style>body{{line-height:1.5}}pre{{white-space:pre-wrap}}td,th{{border:1px solid #ccc;padding:4px}}img{{max-width:100%;height:auto}}</style></head><body>\n{text}</body></html>");
        for (var i = 0; i < pictures.Count; i++) Put(zip, $"OEBPS/images/{i + 1}.{pictures[i].Type}", pictures[i].Data);
    }
}

/// <summary>
/// Lays pages out with the Microsoft Edge that comes with Windows, in the background. It handles every
/// language, tables and long documents. Kumquat's pages contain no scripts and no remote content.
/// </summary>
static class HtmlPdf
{
    static string? Browser => new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.LocalApplicationData }
        .Select(Environment.GetFolderPath).SelectMany(p => new[] { Path.Combine(p, @"Microsoft\Edge\Application\msedge.exe"), Path.Combine(p, @"Google\Chrome\Application\chrome.exe") })
        .OrderBy(p => p.EndsWith("chrome.exe")).FirstOrDefault(File.Exists);

    public static async Task Write(string html, string output, CancellationToken cancel)
    {
        var browser = Browser ?? throw new KumquatException(Problem.NeedsEngine, "Microsoft Edge");
        using var work = new TempFolder();
        var page = work.File("page.html");
        var pdf = work.File("page.pdf");
        // The page is Kumquat's own, without scripts or links to elsewhere, but Edge is told to refuse them anyway.
        await File.WriteAllTextAsync(page, html.Replace("<meta charset=\"utf-8\"/>", "<meta charset=\"utf-8\"/><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; img-src data:; style-src 'unsafe-inline'\"/>"), cancel);
        await Engines.Run(browser, ["--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check", "--disable-extensions", "--disable-sync", "--disable-background-networking",
            "--host-resolver-rules=MAP * ~NOTFOUND",
            $"--user-data-dir={work.File("profile")}", "--no-pdf-header-footer", $"--print-to-pdf={pdf}", new Uri(page).AbsoluteUri], cancel);
        // The launcher can return a moment before the file is there.
        for (var i = 0; i < 100 && !(File.Exists(pdf) && new FileInfo(pdf).Length > 0); i++) await Task.Delay(100, cancel);
        if (!File.Exists(pdf)) throw new KumquatException(Problem.ToolFailed, "Microsoft Edge", "no PDF was made");
        for (var i = 0; ; i++)
        {
            try { File.Move(pdf, output); return; }
            catch (IOException) when (i < 30 && !File.Exists(output)) { await Task.Delay(100, cancel); }
        }
    }
}

static class Texts
{
    static Texts() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>UTF-8 or UTF-16 when it is valid, otherwise Windows-1252.</summary>
    public static string Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes is [0xFF, 0xFE, ..]) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes is [0xFE, 0xFF, ..]) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        try { return new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException) { return Encoding.GetEncoding(1252).GetString(bytes); }
    }
}
