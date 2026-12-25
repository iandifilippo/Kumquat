using ImageMagick;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace KumquatCore;

/// <summary>Image reading, writing and editing with ImageMagick, which is built into Kumquat.</summary>
public static class Images
{
    static MagickFormat Codec(OutputFormat f) => f switch
    {
        OutputFormat.jpg => MagickFormat.Jpeg,
        OutputFormat.png => MagickFormat.Png,
        OutputFormat.avif => MagickFormat.Avif,
        OutputFormat.webp => MagickFormat.WebP,
        OutputFormat.jxl => MagickFormat.Jxl,
        OutputFormat.tiff => MagickFormat.Tiff,
        OutputFormat.gif => MagickFormat.Gif,
        OutputFormat.bmp => MagickFormat.Bmp,
        OutputFormat.ico => MagickFormat.Ico,
        OutputFormat.psd => MagickFormat.Psd,
        _ => throw new KumquatException(Problem.Unsupported, f.Label()),
    };

    /// <summary>The format named by the extension. Files are never sniffed, so a renamed script can't reach another decoder.</summary>
    static MagickFormat ReaderFor(string path) => FileKinds.Ext(path) switch
    {
        "jpg" or "jpeg" or "jpe" or "jfif" => MagickFormat.Jpeg,
        "tif" or "tiff" => MagickFormat.Tiff,
        "heic" or "heif" => MagickFormat.Heic,
        "svg" => MagickFormat.Svg,
        "ico" => MagickFormat.Ico,
        "psd" => MagickFormat.Psd,
        var ext when Enum.TryParse<MagickFormat>(ext, true, out var f) => f,
        _ => throw new KumquatException(Problem.Unsupported, FileKinds.Ext(path).ToUpperInvariant()),
    };

    /// <summary>Photoshop keeps a picture's layers in its TIFF files; they aren't pages.</summary>
    static MagickReadSettings Tiff()
    {
        var settings = new MagickReadSettings { Format = MagickFormat.Tiff };
        settings.SetDefine(MagickFormat.Tiff, "ignore-layers", true);
        return settings;
    }

    /// <summary>How many pages a scan has; every other picture counts as one.</summary>
    public static int PageCount(string path)
    {
        if (ReaderFor(path) != MagickFormat.Tiff) return 1;
        try
        {
            using var stream = File.OpenRead(path);
            using var pages = new MagickImageCollection();
            pages.Ping(stream, Tiff());
            return pages.Count;
        }
        catch (MagickException) { throw new KumquatException(Problem.Unreadable, path); }
    }

    /// <summary>Decodes the first frame, or one page of a TIFF, upright (EXIF orientation applied).</summary>
    public static MagickImage Load(string path, int page = 0)
    {
        using var stream = File.OpenRead(path);
        return Load(stream, path, page);
    }

    /// <summary>A picture for inside a document: PNG and JPEG stay as they are, the rest becomes PNG. Null if it can't be read.</summary>
    internal static Picture? ForDocument(byte[] data, string name)
    {
        try
        {
            var type = data is [0x89, 0x50, 0x4E, 0x47, ..] ? MagickFormat.Png : data is [0xFF, 0xD8, 0xFF, ..] ? MagickFormat.Jpeg : MagickFormat.Unknown;
            if (type == MagickFormat.Unknown)
            {
                // The name comes from inside the document, which must not choose one of ImageMagick's script-like formats.
                if (FileKinds.Of(name) != FileKind.Image && FileKinds.Ext(name) is not ("emf" or "wmf")) return null;
                using var image = Load(new MemoryStream(data), name, 0);
                return new(image.ToByteArray(MagickFormat.Png), "png", image.Width * 0.75, image.Height * 0.75);
            }
            using var known = new MagickImage();
            known.Ping(data, new MagickReadSettings { Format = type });
            return new(data, type == MagickFormat.Png ? "png" : "jpeg", known.Width * 0.75, known.Height * 0.75);
        }
        catch (Exception e) when (e is KumquatException or MagickException) { return null; }
    }

    static MagickImage Load(Stream stream, string path, int page)
    {
        var format = ReaderFor(path);
        var settings = format == MagickFormat.Tiff ? Tiff() : new MagickReadSettings { Format = format };
        if (format == MagickFormat.Svg)
        {
            settings.Density = new Density(192);
            settings.BackgroundColor = MagickColors.Transparent;
        }
        try
        {
            if (format == MagickFormat.Tiff) (settings.FrameIndex, settings.FrameCount) = ((uint)page, 1);
            if (format is MagickFormat.Ico or MagickFormat.Psd or MagickFormat.Gif)
            {
                using var all = new MagickImageCollection(stream, settings);
                // An icon holds many sizes: take the biggest. Everything else: the first frame (a PSD's is the flattened picture).
                var pick = format == MagickFormat.Ico ? all.MaxBy(i => i.Width)! : all[0];
                return Upright(new MagickImage(pick));
            }
            return Upright(new MagickImage(stream, settings));
        }
        catch (MagickException) { throw new KumquatException(Problem.Unreadable, path); }
    }

    static MagickImage Upright(MagickImage image)
    {
        image.AutoOrient();
        image.ResetPage();
        return image;
    }

    public static void Write(MagickImage image, string path, OutputFormat format, double quality, bool keepMetadata)
    {
        using var copy = new MagickImage(image);
        if (!keepMetadata) Strip(copy);
        if (format is OutputFormat.jpg or OutputFormat.bmp) Flatten(copy);
        if (format == OutputFormat.ico)
        {
            Fit(copy, 256);
            copy.BackgroundColor = MagickColors.Transparent;
            var side = Math.Max(copy.Width, copy.Height);
            copy.Extent(side, side, Gravity.Center, MagickColors.Transparent);
            copy.Settings.SetDefine(MagickFormat.Icon, "auto-resize", string.Join(",", new[] { 256, 128, 64, 48, 32, 16 }.Where(s => s <= Math.Max(side, 16))));
        }
        copy.Quality = (uint)Math.Clamp(Math.Round(quality * 100), 1, 100);
        // For PNG the number means zlib level and filter, not quality.
        if (format == OutputFormat.png) copy.Quality = 95;
        copy.Write(path, Codec(format));
    }

    /// <summary>Removes EXIF, GPS, XMP and IPTC but keeps the color profile, so colors don't shift.</summary>
    static void Strip(MagickImage image)
    {
        var color = image.GetColorProfile();
        image.Strip();
        if (color != null) image.SetProfile(color);
    }

    public static void StripMetadata(string input, string output)
    {
        using var image = Load(input);
        var own = Own(input);
        // Quality isn't set for JPEG: ImageMagick then keeps the original's own.
        using var copy = new MagickImage(image);
        Strip(copy);
        if (own != OutputFormat.jpg) copy.Quality = own == OutputFormat.png ? 95u : 92u;
        else Flatten(copy);
        copy.Write(output, Codec(own));
    }

    /// <summary>The file's own format when Kumquat can write it, otherwise PNG.</summary>
    public static OutputFormat Own(string path) =>
        Enum.GetValues<OutputFormat>().Where(f => f <= OutputFormat.psd).Cast<OutputFormat?>().FirstOrDefault(f => f!.Value.Matches(path)) ?? OutputFormat.png;

    static OutputFormat Lossy(MagickImage image, string path) => Own(path) switch
    {
        OutputFormat.jpg => OutputFormat.jpg,
        OutputFormat.webp => OutputFormat.webp,
        OutputFormat.avif => OutputFormat.avif,
        OutputFormat.jxl => OutputFormat.jxl,
        // Lossless files become JPG, or WebP if they have transparency.
        _ => image.IsOpaque ? OutputFormat.jpg : OutputFormat.webp,
    };

    public static (string Output, string? Detail) Compress(string input, OutputPlanner planner, ConversionOptions o)
    {
        using var image = Load(input);
        var before = Size(image);
        if (o.CompressMaxDimension is { } max) Fit(image, (uint)max);
        var format = Lossy(image, input);
        var output = planner.File(input, format.Extension(), tool: ToolId.compress);
        Write(image, output, format, o.CompressQuality, o.KeepMetadata);
        return (output, Size(image) != before ? $"{before} → {Size(image)}" : null);
    }

    /// <summary>The best quality that fits, shrinking the picture only when quality alone isn't enough.</summary>
    public static (string Output, string? Detail) FitBytes(string input, OutputPlanner planner, ConversionOptions o, CancellationToken cancel)
    {
        using var image = Load(input);
        var before = Size(image);
        var format = Lossy(image, input);
        var output = planner.File(input, format.Extension(), tool: ToolId.fitSize);
        bool Fits(double quality)
        {
            cancel.ThrowIfCancellationRequested();
            Write(image, output, format, quality, o.KeepMetadata);
            return new FileInfo(output).Length <= o.TargetBytes;
        }
        while (Math.Max(image.Width, image.Height) >= 64)
        {
            if (Fits(0.4))
            {
                double low = 0.4, high = 0.95;
                for (var i = 0; i < 5; i++)
                {
                    var mid = (low + high) / 2;
                    if (Fits(mid)) low = mid; else high = mid;
                }
                Fits(low);
                return (output, Size(image) != before ? $"{before} → {Size(image)}" : null);
            }
            image.Resize(new MagickGeometry(Math.Max(1, image.Width * 4 / 5), Math.Max(1, image.Height * 4 / 5)) { IgnoreAspectRatio = true });
        }
        throw new KumquatException(Problem.CannotFit);
    }

    public static (string Output, string? Detail) Edit(string input, ToolId tool, ToolParameters? parameters, OutputPlanner planner, ConversionOptions o)
    {
        using var image = Load(input);
        var before = Size(image);
        var format = Own(input);
        MagickImage result = image;
        switch (tool)
        {
            case ToolId.resize:
                var (w, h) = parameters switch
                {
                    ToolParameters.Resize r => (r.Width, r.Height),
                    ToolParameters.Scale s => ((int)(image.Width * s.Factor), (int)(image.Height * s.Factor)),
                    _ => ((int)image.Width / 2, (int)image.Height / 2),
                };
                image.Resize(new MagickGeometry((uint)Math.Max(1, w), (uint)Math.Max(1, h)) { IgnoreAspectRatio = true });
                break;
            case ToolId.crop when parameters is ToolParameters.Crop c:
                image.Crop(new MagickGeometry(c.X, c.Y, (uint)Math.Max(1, c.Width), (uint)Math.Max(1, c.Height)));
                image.ResetPage();
                break;
            case ToolId.rotate: image.Rotate(90); image.ResetPage(); break;
            case ToolId.flip: image.Flop(); break;
            case ToolId.grayscale: image.Grayscale(); break;
            case ToolId.addBackground:
                result = BackgroundRenderer.Render(image, (parameters as ToolParameters.Background)?.Style ?? new());
                format = OutputFormat.png;
                break;
            case ToolId.removeBackground: RemovePlainBackground(image); format = OutputFormat.png; break;
            default: throw new KumquatException(Problem.Unsupported, tool.ToString());
        }
        var output = planner.File(input, format.Extension(), tool: tool);
        Write(result, output, format, 0.95, o.KeepMetadata);
        var detail = tool is ToolId.resize or ToolId.crop or ToolId.addBackground ? $"{before} → {Size(result)}" : null;
        if (!ReferenceEquals(result, image)) result.Dispose();
        return (output, detail);
    }

    static string Size(MagickImage i) => $"{i.Width}×{i.Height}";

    public static void Flatten(MagickImage image)
    {
        if (!image.HasAlpha) return;
        image.BackgroundColor = MagickColors.White;
        image.Alpha(AlphaAction.Remove);
        image.Alpha(AlphaAction.Off);
    }

    static void Fit(MagickImage image, uint maxSide)
    {
        if (Math.Max(image.Width, image.Height) > maxSide) image.Resize(new MagickGeometry(maxSide, maxSide));
    }

    /// <summary>
    /// "Color to alpha" for signatures, logos and products on a plain backdrop: pixels close to it fade out,
    /// and edges are un-mixed from it so they don't keep a light fringe.
    /// </summary>
    static void RemovePlainBackground(MagickImage image)
    {
        image.ColorSpace = ColorSpace.sRGB;
        image.ColorType = ColorType.TrueColorAlpha;
        int w = (int)image.Width, h = (int)image.Height;
        using var pixels = image.GetPixels();
        var p = pixels.ToByteArray(0, 0, image.Width, image.Height, "RGBA") ?? throw new KumquatException(Problem.NoSubject);

        // The border's color, if nearly all of it is the same.
        var border = new List<int>();
        for (var x = 0; x < w; x++) { border.Add(x); border.Add((h - 1) * w + x); }
        for (var y = 0; y < h; y++) { border.Add(y * w); border.Add(y * w + w - 1); }
        var bg = new double[3];
        for (var c = 0; c < 3; c++) bg[c] = border.Average(i => p[i * 4 + c]) / 255;
        var close = border.Count(i => Enumerable.Range(0, 3).Sum(c => Math.Abs(p[i * 4 + c] / 255.0 - bg[c])) < 0.12);
        if (close < border.Count * 0.9 || border.Average(i => p[i * 4 + 3]) < 128) throw new KumquatException(Problem.NoSubject);

        const double tolerance = 0.10, soft = 0.30;
        for (var i = 0; i < p.Length; i += 4)
        {
            var d = Math.Max(Math.Abs(p[i] / 255.0 - bg[0]), Math.Max(Math.Abs(p[i + 1] / 255.0 - bg[1]), Math.Abs(p[i + 2] / 255.0 - bg[2])));
            var alpha = Math.Clamp((d - tolerance) / (soft - tolerance), 0, 1);
            if (alpha >= 1) continue;
            for (var c = 0; c < 3; c++)
                p[i + c] = alpha <= 0 ? (byte)0 : (byte)(Math.Clamp((p[i + c] / 255.0 - (1 - alpha) * bg[c]) / alpha, 0, 1) * 255);
            p[i + 3] = (byte)(p[i + 3] * alpha);
        }
        image.ImportPixels(p, new PixelImportSettings(image.Width, image.Height, StorageType.Char, "RGBA"));
    }

    /// <summary>Text in a picture, read by Windows' own OCR on this PC.</summary>
    public static async Task<string> Recognize(MagickImage image)
    {
        var engine = OcrEngine.TryCreateFromUserProfileLanguages() ?? OcrEngine.AvailableRecognizerLanguages.Select(OcrEngine.TryCreateFromLanguage).FirstOrDefault()
            ?? throw new KumquatException(Problem.NeedsEngine, "Windows OCR");
        using var copy = new MagickImage(image);
        Flatten(copy);
        Fit(copy, Math.Min(OcrEngine.MaxImageDimension, 4000));
        using var stream = new MemoryStream();
        copy.Write(stream, MagickFormat.Bmp);
        stream.Position = 0;
        var decoder = await BitmapDecoder.CreateAsync(stream.AsRandomAccessStream());
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        var result = await engine.RecognizeAsync(bitmap);
        return string.Join("\n", result.Lines.Select(l => l.Text));
    }
}

/// <summary>The "Add BG" look: a screenshot on a gradient with padding, round corners and a shadow.</summary>
public sealed record BackgroundStyle
{
    /// <summary>One color, two for a gradient, or none for a transparent backdrop.</summary>
    public string[] Colors { get; init; } = ["#FFB347", "#FF5E62"];
    public double Padding { get; init; } = 0.12;
    public double Corners { get; init; } = 0.03;
    public double Shadow { get; init; } = 0.04;
    /// <summary>Width ÷ height, or 0 to follow the image.</summary>
    public double Ratio { get; init; }

    public static readonly string[][] Presets =
    [
        ["#FFB347", "#FF5E62"], ["#F6D365", "#FDA085"], ["#A18CD1", "#FBC2EB"], ["#84FAB0", "#8FD3F4"], ["#4FACFE", "#00F2FE"],
        ["#43E97B", "#38F9D7"], ["#FA709A", "#FEE140"], ["#30CFD0", "#330867"], ["#0F2027", "#2C5364"], ["#FF9A9E", "#FAD0C4"],
        ["#FFFFFF"], ["#F2F2F7"], ["#FFE8CC"], ["#D6E8FF"], ["#1C1C1E"], [],
    ];
}

public static class BackgroundRenderer
{
    public static MagickImage Render(MagickImage image, BackgroundStyle style)
    {
        double w = image.Width, h = image.Height, unit = Math.Min(w, h), pad = unit * style.Padding;
        double cw = w + pad * 2, ch = h + pad * 2;
        if (style.Ratio > 0) { if (cw / ch < style.Ratio) cw = ch * style.Ratio; else ch = cw / style.Ratio; }
        uint width = (uint)Math.Round(cw), height = (uint)Math.Round(ch);

        MagickImage canvas;
        if (style.Colors.Length > 1)
        {
            var settings = new MagickReadSettings { Width = width, Height = height };
            settings.SetDefine("gradient:angle", "135");
            canvas = new MagickImage($"gradient:{style.Colors[0]}-{style.Colors[1]}", settings);
        }
        else canvas = new MagickImage(style.Colors.Length == 1 ? new MagickColor(style.Colors[0]) : MagickColors.Transparent, width, height);

        int x = (int)Math.Round((cw - w) / 2), y = (int)Math.Round((ch - h) / 2);
        var radius = unit * style.Corners;
        using var mask = new MagickImage(MagickColors.Transparent, image.Width, image.Height);
        new ImageMagick.Drawing.Drawables().FillColor(MagickColors.White).RoundRectangle(0, 0, w - 1, h - 1, radius, radius).Draw(mask);

        if (style.Shadow > 0)
        {
            using var shadow = new MagickImage(MagickColors.Transparent, width, height);
            var drop = unit * style.Shadow * 0.35;
            new ImageMagick.Drawing.Drawables().FillColor(new MagickColor("#00000059")).RoundRectangle(x, y + drop, x + w - 1, y + h - 1 + drop, radius, radius).Draw(shadow);
            shadow.Blur(0, Math.Max(0.5, unit * style.Shadow * 0.8));
            canvas.Composite(shadow, CompositeOperator.Over);
        }
        using var rounded = new MagickImage(image);
        rounded.Alpha(AlphaAction.Set);
        rounded.Composite(mask, CompositeOperator.DstIn);
        canvas.Composite(rounded, x, y, CompositeOperator.Over);
        return canvas;
    }
}
