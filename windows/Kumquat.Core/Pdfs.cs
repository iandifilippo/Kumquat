using System.Text;
using ImageMagick;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using WinPdf = Windows.Data.Pdf;

namespace KumquatCore;

/// <summary>PDFs: PDFsharp edits them, PdfPig reads their text and Windows' own renderer draws the pages.</summary>
public static class Pdfs
{
    static Pdfs() => PdfSharp.Fonts.GlobalFontSettings.FontResolver = new WindowsFonts();

    /// <summary>"Import" is for taking pages out; "Modify" keeps bookmarks, forms and everything else in the file.</summary>
    static PdfDocument Open(string path, string? password = null, PdfDocumentOpenMode mode = PdfDocumentOpenMode.Import)
    {
        try { return password == null ? PdfReader.Open(path, mode) : PdfReader.Open(path, password, mode); }
        catch (PdfReaderException e) when (e.Message.Contains("password", StringComparison.OrdinalIgnoreCase))
        {
            throw new KumquatException(password == null ? Problem.Locked : Problem.WrongPassword, path);
        }
        catch (Exception e) when (e is not (KumquatException or IOException or OutOfMemoryException)) { throw new KumquatException(Problem.Unreadable, path); }
    }

    public static int PageCount(string path)
    {
        using var doc = Open(path);
        return doc.PageCount;
    }

    static void Take(PdfDocument from, IEnumerable<int> pages, string output)
    {
        using var result = new PdfDocument();
        foreach (var i in pages) result.AddPage(from.Pages[i]);
        result.Save(output);
    }

    /// <summary>
    /// Opens a PDF to change it. One that anyone may read but that has a separate password for changes can only
    /// give its pages, so those go into a new document, without bookmarks and forms.
    /// </summary>
    static PdfDocument Edit(string input)
    {
        try { return Open(input, mode: PdfDocumentOpenMode.Modify); }
        catch (KumquatException)
        {
            using var from = Open(input);
            var copy = new PdfDocument();
            foreach (var page in from.Pages) copy.AddPage(page);
            return copy;
        }
    }

    public static void Rotate(string input, string output)
    {
        using var doc = Edit(input);
        foreach (var page in doc.Pages) page.Rotate = (page.Rotate + 90) % 360;
        doc.Save(output);
    }

    public static void Protect(string input, string output, string password)
    {
        using var doc = Edit(input);
        doc.SecurityHandler.SetEncryptionToV5();
        doc.SecuritySettings.UserPassword = password;
        doc.SecuritySettings.OwnerPassword = password;
        doc.Save(output);
    }

    public static void Unlock(string input, string output, string password)
    {
        // Says whether the password is right, whichever of the two a PDF can have it is.
        using var pages = Open(input, password);
        PdfDocument whole;
        try { whole = PdfReader.Open(input, password, PdfDocumentOpenMode.Modify); }
        // With the password for reading only, the pages are what can be saved.
        catch (PdfReaderException) { Take(pages, Enumerable.Range(0, pages.PageCount), output); return; }
        using (whole)
        {
            whole.SecurityHandler.SetEncryptionToNoneAndResetPasswords();
            whole.Save(output);
        }
    }

    /// <summary>Draws on top of every page, upright even when the page is stored rotated.</summary>
    static void Stamp(string input, string output, Action<XGraphics, double, double, int, int> draw)
    {
        using var result = Edit(input);
        for (var i = 0; i < result.PageCount; i++)
        {
            var page = result.Pages[i];
            var rotation = page.Rotate;
            page.Rotate = 0;
            double w = page.Width.Point, h = page.Height.Point;
            using (var canvas = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append))
            {
                canvas.TranslateTransform(w / 2, h / 2);
                canvas.RotateTransform(-rotation);
                var (vw, vh) = rotation % 180 == 0 ? (w, h) : (h, w);
                canvas.TranslateTransform(-vw / 2, -vh / 2);
                draw(canvas, vw, vh, i + 1, result.PageCount);
            }
            page.Rotate = rotation;
        }
        result.Save(output);
    }

    public static void Watermark(string input, string output, string text) => Stamp(input, output, (canvas, w, h, _, _) =>
    {
        // As big as fits along the diagonal.
        var probe = canvas.MeasureString(text, new XFont(WindowsFonts.For(text), 100, XFontStyleEx.Bold));
        var size = Math.Clamp(Math.Sqrt(w * w + h * h) * 0.7 / Math.Max(probe.Width, 1) * 100, 8, Math.Min(w, h) * 0.25);
        canvas.TranslateTransform(w / 2, h / 2);
        canvas.RotateTransform(-Math.Atan2(h, w) * 180 / Math.PI);
        canvas.DrawString(text, new XFont(WindowsFonts.For(text), size, XFontStyleEx.Bold), new XSolidBrush(XColor.FromArgb(46, 90, 90, 90)), 0, 0, XStringFormats.Center);
    });

    public static void NumberPages(string input, string output) => Stamp(input, output, (canvas, w, h, page, count) =>
        canvas.DrawString($"{page} / {count}", new XFont("Segoe UI", 10), XBrushes.DimGray, w / 2, h - 24, XStringFormats.Center));

    public static int KeepPages(string input, string output, string spec)
    {
        using var doc = Open(input);
        var pages = PageRange.Parse(spec, doc.PageCount) ?? throw new KumquatException(Problem.BadData, $"Pages should look like 1-3, 5 (this PDF has {doc.PageCount}).");
        Take(doc, pages, output);
        return pages.Count;
    }

    public static List<string> Split(string input, OutputPlanner planner, CancellationToken cancel)
    {
        var outputs = new List<string>();
        using var doc = Open(input);
        for (var i = 0; i < doc.PageCount; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var output = planner.File(input, "pdf", tool: ToolId.split, extra: $"{i + 1}");
            Take(doc, [i], output);
            outputs.Add(output);
        }
        return outputs;
    }

    /// <summary>Joins PDFs and pictures, in order, into one PDF.</summary>
    public static void Merge(IReadOnlyList<string> files, string output, CancellationToken cancel)
    {
        using var result = new PdfDocument();
        foreach (var file in files)
        {
            cancel.ThrowIfCancellationRequested();
            if (FileKinds.Of(file) == FileKind.Image)
            {
                for (int i = 0, count = Images.PageCount(file); i < count; i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    using var image = Images.Load(file, i);
                    AddImage(result, image, image.Width, image.Height, 92);
                }
                continue;
            }
            using var doc = Open(file);
            for (var i = 0; i < doc.PageCount; i++) result.AddPage(doc.Pages[i]);
        }
        result.Save(output);
    }

    static void AddImage(PdfDocument doc, MagickImage image, double width, double height, uint quality)
    {
        using var copy = new MagickImage(image);
        Images.Flatten(copy);
        copy.ColorSpace = ColorSpace.sRGB;
        copy.Quality = quality;
        // PDFsharp reads the picture when the PDF is saved, so the stream must stay open until then.
        var stream = new MemoryStream(copy.ToByteArray(MagickFormat.Jpeg));
        var page = doc.AddPage();
        page.Width = XUnit.FromPoint(width);
        page.Height = XUnit.FromPoint(height);
        using var canvas = XGraphics.FromPdfPage(page);
        canvas.DrawImage(XImage.FromStream(stream), 0, 0, width, height);
    }

    /// <summary>Draws pages one by one with Windows' PDF renderer. Sizes are in points.</summary>
    static async IAsyncEnumerable<(MagickImage Image, double Width, double Height)> Render(string path, double dpi)
    {
        using var file = File.OpenRead(path);
        WinPdf.PdfDocument doc;
        try { doc = await WinPdf.PdfDocument.LoadFromStreamAsync(file.AsRandomAccessStream()); }
        catch (Exception e) when (e.HResult == unchecked((int)0x8007052B)) { throw new KumquatException(Problem.Locked, path); }
        catch (Exception e) when (e is not OutOfMemoryException) { throw new KumquatException(Problem.Unreadable, path); }
        for (uint i = 0; i < doc.PageCount; i++)
        {
            using var page = doc.GetPage(i);
            // Page sizes come in 1/96 inch.
            var scale = Math.Min(dpi / 96, 12000 / Math.Max(page.Size.Width, page.Size.Height));
            using var stream = new MemoryStream();
            await page.RenderToStreamAsync(stream.AsRandomAccessStream(), new WinPdf.PdfPageRenderOptions
            {
                DestinationWidth = (uint)Math.Max(1, Math.Round(page.Size.Width * scale)),
                DestinationHeight = (uint)Math.Max(1, Math.Round(page.Size.Height * scale)),
            });
            stream.Position = 0;
            var image = new MagickImage(stream, MagickFormat.Png);
            Images.Flatten(image);
            yield return (image, page.Size.Width * 0.75, page.Size.Height * 0.75);
        }
    }

    public static async Task<List<string>> ToImages(string input, OutputFormat format, OutputPlanner planner, ConversionOptions o, CancellationToken cancel)
    {
        var many = PageCount(input) > 1;
        var outputs = new List<string>();
        await foreach (var (image, _, _) in Render(input, o.PdfDpi).WithCancellation(cancel))
        {
            using (image)
            {
                cancel.ThrowIfCancellationRequested();
                var output = planner.File(input, format.Extension(), extra: many ? $"{outputs.Count + 1:000}" : null);
                Images.Write(image, output, format, o.ImageQuality, false);
                outputs.Add(output);
            }
        }
        return outputs;
    }

    public static async Task<int> LongImage(string input, string output, double dpi, CancellationToken cancel)
    {
        using var pages = new MagickImageCollection();
        // JPEG stops at 65,500 pixels and many viewers earlier, so very long PDFs use fewer dots per inch.
        double height = 0;
        await foreach (var (image, _, h) in Render(input, 10)) { image.Dispose(); height += h; }
        await foreach (var (image, _, _) in Render(input, Math.Min(dpi, 32000 * 72 / Math.Max(height, 1))))
        {
            cancel.ThrowIfCancellationRequested();
            image.BackgroundColor = MagickColors.White;
            pages.Add(image);
        }
        if (pages.Count == 0) throw new KumquatException(Problem.Unreadable, input);
        var width = pages.Max(p => p.Width);
        foreach (var page in pages) page.Extent(width, page.Height, Gravity.Center, MagickColors.White);
        using var tall = pages.AppendVertically();
        tall.Write(output, MagickFormat.Png);
        return pages.Count;
    }

    public static async Task Compress(string input, string output, bool strong, CancellationToken cancel)
    {
        if (!strong && Engines.Current.Ghostscript is { } gs)
        {
            await Engines.Run(gs, ["-sDEVICE=pdfwrite", "-dCompatibilityLevel=1.5", "-dPDFSETTINGS=/ebook", "-dNOPAUSE", "-dQUIET", "-dBATCH", "-dSAFER", $"-sOutputFile={output.Replace("%", "%%")}", input], cancel);
            return;
        }
        if (!strong)
        {
            // Rewriting drops unused objects and packs the rest; text stays selectable.
            using var doc = Edit(input);
            doc.Options.FlateEncodeMode = PdfFlateEncodeMode.BestCompression;
            doc.Options.CompressContentStreams = true;
            doc.Save(output);
            return;
        }
        using var pictures = new PdfDocument();
        await foreach (var (image, w, h) in Render(input, 110))
        {
            using (image)
            {
                cancel.ThrowIfCancellationRequested();
                AddImage(pictures, image, w, h, 55);
            }
        }
        pictures.Save(output);
    }

    /// <summary>The text layer page by page; pages without one (scans) go through OCR.</summary>
    public static async Task<string> Text(string path, CancellationToken cancel)
    {
        var pages = new List<string>();
        try
        {
            using var doc = UglyToad.PdfPig.PdfDocument.Open(path);
            foreach (var page in doc.GetPages()) pages.Add(ContentOrderTextExtractor.GetText(page, true).Trim());
        }
        catch (UglyToad.PdfPig.Exceptions.PdfDocumentEncryptedException) { throw new KumquatException(Problem.Locked, path); }
        catch (Exception e) when (e is not (IOException or OutOfMemoryException)) { throw new KumquatException(Problem.Unreadable, path); }
        if (pages.Any(p => p.Length == 0))
        {
            var i = 0;
            await foreach (var (image, _, _) in Render(path, 200))
            {
                using (image)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (i < pages.Count && pages[i].Length == 0) pages[i] = await Images.Recognize(image);
                }
                i++;
            }
        }
        var text = string.Join("\n\n", pages).Trim();
        return text.Length == 0 ? throw new KumquatException(Problem.NoText) : text;
    }
}
