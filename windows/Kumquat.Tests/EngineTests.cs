using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ImageMagick;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace KumquatTests;

public sealed class EngineTests : IDisposable
{
    readonly string dir = Directory.CreateTempSubdirectory("kumquat-tests-").FullName;
    public EngineTests() => Engines.Current = new Engines();
    public void Dispose() { Engines.Refresh(); Directory.Delete(dir, true); }

    string At(string name) => Path.Combine(dir, name);
    string Text(string name, string contents) { File.WriteAllText(At(name), contents); return At(name); }

    string Image(string name, uint side = 64)
    {
        using var image = new MagickImage("plasma:", new MagickReadSettings { Width = side, Height = side });
        image.Write(At(name));
        return At(name);
    }

    string Pdf(string name, int pages)
    {
        using var doc = new PdfDocument();
        for (var i = 0; i < pages; i++)
        {
            var page = doc.AddPage();
            page.Width = PdfSharp.Drawing.XUnit.FromPoint(300 + i * 10);
            page.Height = PdfSharp.Drawing.XUnit.FromPoint(400);
            using var canvas = PdfSharp.Drawing.XGraphics.FromPdfPage(page);
            canvas.DrawString($"This is page {i + 1}", new PdfSharp.Drawing.XFont("Segoe UI", 14), PdfSharp.Drawing.XBrushes.Black, 20, 40);
        }
        doc.Save(At(name));
        return At(name);
    }

    static double[] Widths(string pdf) { using var doc = PdfReader.Open(pdf, PdfDocumentOpenMode.Import); return [.. doc.Pages.Cast<PdfPage>().Select(p => Math.Round(p.Width.Point))]; }

    static async Task<ActionOutcome> Do(KQAction action, ToolParameters? parameters, params string[] files) => await new Engine(new ConversionOptions(), new OutputPlanner()).Run(action, files, parameters);
    static async Task<string> To(OutputFormat format, string file) => (await Do(KQAction.To(format), null, file)).Outputs[0];
    static async Task<string> Use(ToolId tool, string file, ToolParameters? p = null) => (await Do(KQAction.Use(tool), p, file)).Outputs[0];

    [Theory]
    [InlineData(OutputFormat.jpg), InlineData(OutputFormat.webp), InlineData(OutputFormat.tiff), InlineData(OutputFormat.bmp), InlineData(OutputFormat.gif), InlineData(OutputFormat.ico), InlineData(OutputFormat.avif), InlineData(OutputFormat.pdf)]
    public async Task ImagesConvert(OutputFormat format)
    {
        var output = await To(format, Image("a.png"));
        Assert.True(new FileInfo(output).Length > 0);
        if (format == OutputFormat.pdf) { Assert.Single(Widths(output)); return; }
        using var made = new MagickImage(output);
        Assert.True(made.Width > 0);
    }

    [Fact]
    public async Task ImageToolsDoWhatTheySay()
    {
        var source = Image("a.png", 100);
        async Task<(uint, uint)> Size(ToolId tool, ToolParameters? p = null) { using var i = new MagickImage(await Use(tool, source, p)); return (i.Width, i.Height); }
        Assert.Equal((50u, 50u), await Size(ToolId.resize, new ToolParameters.Scale(0.5)));
        Assert.Equal((30u, 20u), await Size(ToolId.crop, new ToolParameters.Crop(10, 10, 30, 20)));
        Assert.Equal((100u, 100u), await Size(ToolId.rotate));
        Assert.True((await Size(ToolId.addBackground, new ToolParameters.Background(new BackgroundStyle()))).Item1 > 100);
    }

    [Fact]
    public async Task FitSizeStaysUnderTheLimit()
    {
        var outcome = await new Engine(new ConversionOptions { TargetBytes = 30_000 }, new OutputPlanner()).Run(KQAction.Use(ToolId.fitSize), [Image("a.png", 500)]);
        Assert.InRange(new FileInfo(outcome.Outputs[0]).Length, 1, 30_000);
    }

    [Fact]
    public async Task NamesNeverCollideAndOriginalsStay()
    {
        var a = Image("a.png");
        var before = File.ReadAllBytes(a);
        Assert.Equal("a.jpg", Path.GetFileName(await To(OutputFormat.jpg, a)));
        Assert.Equal("a 2.jpg", Path.GetFileName(await To(OutputFormat.jpg, a)));
        Assert.Equal(before, File.ReadAllBytes(a));
    }

    [Fact]
    public async Task OneDamagedFileDoesNotStopTheRest()
    {
        var outcome = await Do(KQAction.To(OutputFormat.jpg), null, Image("a.png"), Text("bad.png", "not a picture"), Image("c.png"));
        Assert.Equal(2, outcome.Outputs.Count);
        Assert.Equal("bad.png", Path.GetFileName(Assert.Single(outcome.Failures).File));
        Assert.False(File.Exists(At("bad.jpg")));
    }

    [Fact]
    public async Task PdfPages()
    {
        var pdf = Pdf("a.pdf", 4);
        var picked = await Use(ToolId.pages, pdf, new ToolParameters.Pages("4, 1-2"));
        Assert.Equal("330 300 310", string.Join(" ", Widths(picked)));
        Assert.Equal(4, (await Do(KQAction.Use(ToolId.split), null, pdf)).Outputs.Count);
        Assert.Equal(6, Widths((await Do(KQAction.Use(ToolId.merge), null, pdf, Pdf("b.pdf", 2))).Outputs[0]).Length);
        Assert.Equal(4, (await Do(KQAction.To(OutputFormat.png), null, pdf)).Outputs.Count);
    }

    [Fact]
    public async Task WatermarkAndNumbersKeepTheText()
    {
        var marked = await Use(ToolId.watermark, Pdf("a.pdf", 3), new ToolParameters.Watermark("DRAFT"));
        var text = File.ReadAllText(await Use(ToolId.extractPDFText, await Use(ToolId.numberPages, marked)));
        Assert.Contains("This is page 2", text);
        Assert.Contains("DRAFT", text);
        Assert.Contains("3 / 3", text);
    }

    [Fact]
    public async Task PasswordsWork()
    {
        var locked = await Use(ToolId.protect, Pdf("a.pdf", 2), new ToolParameters.Password("secret"));
        var refused = await Assert.ThrowsAsync<KumquatException>(() => To(OutputFormat.png, locked));
        Assert.Equal(Problem.Locked, refused.Problem);
        var wrong = await Assert.ThrowsAsync<KumquatException>(() => Use(ToolId.unlock, locked, new ToolParameters.Password("nope")));
        Assert.Equal(Problem.WrongPassword, wrong.Problem);
        Assert.Equal(2, Widths(await Use(ToolId.unlock, locked, new ToolParameters.Password("secret"))).Length);
    }

    [Fact]
    public async Task DocumentsKeepTheirText()
    {
        var md = Text("a.md", "# Título\n\nHola **mundo** y [enlace](https://example.com).\n\n- uno\n- dos\n\n| a | b |\n|---|---|\n| 1 | 2 |\n");
        foreach (var format in new[] { OutputFormat.docx, OutputFormat.html, OutputFormat.rtf, OutputFormat.epub })
        {
            var text = File.ReadAllText(await To(OutputFormat.txt, await To(format, md)));
            Assert.Contains("Título", text);
            Assert.Contains("mundo", text);
            Assert.Contains("dos", text);
        }
    }

    [Fact]
    public async Task LongDocumentsBecomeRealPages()
    {
        var md = Text("long.md", string.Join("\n\n", Enumerable.Range(1, 200).Select(i => $"Línea {i} — 日本語")));
        var pdf = await To(OutputFormat.pdf, md);
        Assert.True(Widths(pdf).Length > 3);
        var text = File.ReadAllText(await Use(ToolId.extractPDFText, pdf));
        Assert.Contains("Línea 200", text);
    }

    [Fact]
    public async Task DataGoesRoundTrip()
    {
        var csv = Text("a.csv", "name,age\n\"Pérez, Ana\",31\nLuis,\n");
        foreach (var format in new[] { OutputFormat.xlsx, OutputFormat.json, OutputFormat.yaml, OutputFormat.jsonl, OutputFormat.tsv })
        {
            var back = File.ReadAllText(await To(OutputFormat.csv, await To(format, csv)));
            Assert.Contains("\"Pérez, Ana\",31", back);
            Assert.Contains("Luis", back);
        }
        using var json = JsonDocument.Parse(File.ReadAllText(await To(OutputFormat.json, csv)));
        Assert.Equal(2, json.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task Subtitles()
    {
        var vtt = File.ReadAllText(await To(OutputFormat.vtt, Text("a.srt", "1\n00:00:01,500 --> 00:00:03,000\nHola\n\n2\n00:00:04,000 --> 00:00:05,000\nAdiós\n")));
        Assert.StartsWith("WEBVTT", vtt);
        Assert.Contains("00:00:01.500 --> 00:00:03.000", vtt);
    }

    [Fact]
    public async Task ArchivesGoRoundTrip()
    {
        Directory.CreateDirectory(At("stuff/deep"));
        Text("stuff/deep/ñ.txt", "hola");
        var zip = (await Do(KQAction.Use(ToolId.zip), null, At("stuff"), Text("b.txt", "b"))).Outputs[0];
        var folder = await Use(ToolId.extract, zip);
        Assert.Equal("hola", File.ReadAllText(Directory.GetFiles(folder, "ñ.txt", SearchOption.AllDirectories).Single()));
        Assert.EndsWith(".tar.gz", await To(OutputFormat.tgz, zip));
    }

    /// <summary>An archive must not be able to write outside the folder it is unpacked to.</summary>
    [Fact]
    public async Task ArchivesCannotEscape()
    {
        using (var zip = ZipFile.Open(At("evil.zip"), ZipArchiveMode.Create))
        using (var w = new StreamWriter(zip.CreateEntry("../../escaped.txt").Open())) w.Write("x");
        await Record.ExceptionAsync(() => Use(ToolId.extract, At("evil.zip")));
        using (var tar = new TarWriter(File.Create(At("evil.tar"))))
            tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "../escaped.txt") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes("x")) });
        await Record.ExceptionAsync(() => Use(ToolId.extract, At("evil.tar")));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(dir)!, "escaped.txt"));
        Assert.False(File.Exists(At("escaped.txt")));
    }

    [Fact]
    public async Task HtmlNeverReachesTheNetwork()
    {
        using var server = new System.Net.HttpListener();
        server.Prefixes.Add("http://localhost:18791/");
        server.Start();
        var visit = server.GetContextAsync();
        var html = Text("a.html", "<h1>Hi</h1><img src='http://localhost:18791/p.png'><script>new Image().src='http://localhost:18791/js'</script>");
        await To(OutputFormat.pdf, html);
        Assert.False(visit.IsCompleted);
    }

    [Fact]
    public async Task CancellingLeavesNothingBehind()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAsync<KumquatException>(() => new Engine(new ConversionOptions(), new OutputPlanner()).Run(KQAction.To(OutputFormat.jpg), [Image("a.png")], null, null, cancel.Token));
        Assert.Single(Directory.GetFiles(dir));
    }
}
