namespace KumquatCore;

/// <summary>Runs one ring action on one or more files.</summary>
public sealed class Engine(ConversionOptions options, OutputPlanner planner)
{
    public ConversionOptions Options => options;

    /// <summary>One bad file never stops the others: failures are collected and reported at the end.</summary>
    /// <param name="progress">Called with (finished, total) after each file.</param>
    public async Task<ActionOutcome> Run(KQAction action, IReadOnlyList<string> files, ToolParameters? parameters = null, Action<int, int>? progress = null, CancellationToken cancel = default)
    {
        if (files.Count == 0) throw new KumquatException(Problem.BadData, "No files were given.");
        try
        {
            // Off the caller's thread: a big folder takes a while to add up.
            var input = await Task.Run(() => files.Sum(f => Size(f, cancel)), cancel);
            var kinds = files.Select(FileKinds.Of).ToHashSet();
            if (IsGroup(action, files))
            {
                var (made, _) = await Staged(p => Task.FromResult<(List<string>, string?)>(([Group(action, files, kinds, p, cancel)], null)));
                progress?.Invoke(1, 1);
                return new(made, input, Size(made[0]), null, []);
            }

            // Video, OCR and PDF pages already use the whole machine, so only light work runs side by side.
            var light = kinds.IsSubsetOf([FileKind.Image, FileKind.Audio, FileKind.Subtitle]) && action.Tool != ToolId.extractText;
            var results = new (List<string>? Made, string? Detail, Exception? Error)[files.Count];
            var done = 0;
            await Parallel.ForAsync(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = light ? Math.Clamp(Environment.ProcessorCount / 2, 1, 4) : 1, CancellationToken = cancel }, async (i, token) =>
            {
                try
                {
                    var (made, detail) = await Staged(p => One(action, files[i], parameters, p, token));
                    results[i] = (made, detail, null);
                }
                catch (Exception e) when (!token.IsCancellationRequested) { results[i] = (null, null, e); }
                progress?.Invoke(Interlocked.Increment(ref done), files.Count);
            });

            var outputs = results.SelectMany(r => r.Made ?? []).ToList();
            // A file that won't shrink isn't a failure; there was just nothing to do.
            static bool Unchanged(Exception? e) => e is KumquatException { Problem: Problem.NotSmaller or Problem.AlreadyFits };
            var failures = results.Select((r, i) => (r.Error, File: files[i])).Where(r => r.Error != null && !Unchanged(r.Error)).Select(r => new Failure(r.File, r.Error!)).ToList();
            if (outputs.Count == 0 && (failures.FirstOrDefault()?.Error ?? results.FirstOrDefault(r => r.Error != null).Error) is { } error)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
            return new(outputs, input, outputs.Sum(o => Size(o)), files.Count == 1 ? results[0].Detail : null, failures);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw new KumquatException(Problem.Cancelled); }
    }

    /// <summary>Whether this action takes all files at once (merge, zip, several pictures → one PDF).</summary>
    public bool IsGroup(KQAction action, IReadOnlyList<string> files) =>
        action.Tool is ToolId.merge or ToolId.zip ||
        action.Format == OutputFormat.pdf && files.Count > 1 && options.CombineImagesIntoPdf && files.All(f => FileKinds.Of(f) is FileKind.Image or FileKind.Pdf);

    /// <summary>Gives the work a planner of its own, then moves what it made into place.</summary>
    async Task<(List<string>, string?)> Staged(Func<OutputPlanner, Task<(List<string>, string?)>> work)
    {
        var mine = planner.Child();
        try
        {
            // Off the caller's thread: most of this is plain computing.
            var (made, detail) = await Task.Run(() => work(mine));
            var places = new List<string>();
            foreach (var path in made) places.Add(await mine.Commit(path));
            return (places, detail);
        }
        finally { await mine.CleanUp(); }
    }

    static long Size(string path, CancellationToken cancel = default) => File.Exists(path) ? new FileInfo(path).Length
        : Directory.Exists(path) ? Archives.Walk(new DirectoryInfo(path)).OfType<FileInfo>().Sum(f => { cancel.ThrowIfCancellationRequested(); return f.Length; }) : 0;

    static string Group(KQAction action, IReadOnlyList<string> files, HashSet<FileKind> kinds, OutputPlanner p, CancellationToken cancel)
    {
        if (action.Tool == ToolId.zip)
        {
            var zip = p.File(files[0], "zip", files.Count == 1 ? FileKinds.Stem(files[0]) : p.Suffix(ToolId.zip));
            Archives.Zip(files, zip, cancel);
            return zip;
        }
        var merged = action.Tool == ToolId.merge || kinds.SetEquals([FileKind.Pdf]);
        var output = p.File(files[0], "pdf", tool: merged ? ToolId.merge : null);
        Pdfs.Merge(files, output, cancel);
        return output;
    }

    async Task<(List<string>, string?)> One(KQAction action, string file, ToolParameters? parameters, OutputPlanner p, CancellationToken cancel)
    {
        if (!Path.Exists(file)) throw new KumquatException(Problem.Unreadable, file);
        if (action.Format is { } format) return (await Convert(file, format, p, cancel), null);
        var tool = action.Tool!.Value;
        var count = tool != ToolId.extractText && FileKinds.Of(file) == FileKind.Image ? Images.PageCount(file) : 1;
        if (count == 1) return await Apply(tool, file, parameters, p, cancel);

        // A scan with several pages: each page by itself, so none gets lost.
        using var temp = new TempFolder();
        p.Folder = p.DirectoryFor(file);
        var made = new List<string>();
        for (var i = 0; i < count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var single = temp.File($"{FileKinds.Stem(file)} {i + 1:000}.tif");
            using (var page = Images.Load(file, i)) Images.Write(page, single, OutputFormat.tiff, 1, true);
            made.AddRange((await Apply(tool, single, parameters, p, cancel)).Item1);
        }
        return (made, null);
    }

    async Task<List<string>> Convert(string file, OutputFormat format, OutputPlanner p, CancellationToken cancel)
    {
        var kind = FileKinds.Of(file);
        var title = FileKinds.Stem(file);
        if (!Catalog.Convert([file], new Engines { FFmpeg = "x", SOffice = "x" }).Contains(KQAction.To(format)) && !format.Matches(file))
            throw new KumquatException(Problem.Unsupported, $"{FileKinds.Ext(file).ToUpperInvariant()} → {format.Label()}");
        if (kind == FileKind.Pdf && format is OutputFormat.jpg or OutputFormat.png or OutputFormat.tiff && kind == FileKind.Pdf) return await Pdfs.ToImages(file, format, p, options, cancel);

        // Scanners put several pages in one TIFF; each becomes a picture, like the pages of a PDF.
        if (kind == FileKind.Image && format != OutputFormat.pdf && Images.PageCount(file) is > 1 and var count)
        {
            var made = new List<string>();
            for (var i = 0; i < count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                using var page = Images.Load(file, i);
                made.Add(p.File(file, format.Extension(), extra: $"{i + 1:000}"));
                Images.Write(page, made[i], format, options.ImageQuality, options.KeepMetadata);
            }
            return made;
        }

        var output = p.File(file, format.Extension());
        switch (kind)
        {
            case FileKind.Image when format == OutputFormat.pdf: Pdfs.Merge([file], output, cancel); break;
            case FileKind.Image:
                using (var image = Images.Load(file)) Images.Write(image, output, format, options.ImageQuality, options.KeepMetadata);
                break;
            case FileKind.Pdf:
                var text = await Pdfs.Text(file, cancel);
                if (format == OutputFormat.txt) await File.WriteAllTextAsync(output, text, cancel);
                else await RichDoc.Write(RichDoc.FromText(text), output, format, title, cancel);
                break;
            // LibreOffice keeps headers, tables and page layout that Kumquat's own reader flattens.
            case FileKind.Document when format == OutputFormat.pdf && options.PreferLibreOffice && Engines.Current.SOffice != null && FileKinds.Ext(file) is "docx" or "rtf":
            case FileKind.Office:
                await LibreOffice.Convert(file, output, format, cancel); break;
            case FileKind.Document or FileKind.Ebook: await RichDoc.Write(RichDoc.Read(file), output, format, title, cancel); break;
            case FileKind.Data: await DataFiles.Convert(file, output, format, title, cancel); break;
            case FileKind.Subtitle: Subtitles.Convert(file, output, format); break;
            case FileKind.Archive:
                using (var temp = new TempFolder())
                {
                    await Archives.Extract(file, temp.Path, cancel);
                    if (format == OutputFormat.zip) Archives.Zip(Directory.GetFileSystemEntries(temp.Path), output, cancel);
                    else Archives.TarGz(temp.Path, output);
                }
                break;
            case FileKind.Video when format == OutputFormat.gif: await FFmpeg.Gif(file, output, options, cancel); break;
            default: await FFmpeg.Convert(file, output, format, cancel); break;
        }
        return [output];
    }

    async Task<(List<string>, string?)> Apply(ToolId tool, string file, ToolParameters? parameters, OutputPlanner p, CancellationToken cancel)
    {
        var ext = FileKinds.Ext(file);
        string Out(string e) => p.File(file, e, tool: tool);
        string output;
        string? detail = null;
        switch (tool)
        {
            case ToolId.compress:
                (output, detail) = Images.Compress(file, p, options);
                OnlyIfSmaller(output, file);
                break;
            case ToolId.fitSize:
                if (Size(file) <= options.TargetBytes) throw new KumquatException(Problem.AlreadyFits);
                (output, detail) = Images.FitBytes(file, p, options, cancel);
                break;
            case ToolId.resize or ToolId.crop or ToolId.rotate or ToolId.flip or ToolId.grayscale or ToolId.addBackground or ToolId.removeBackground:
                (output, detail) = Images.Edit(file, tool, parameters, p, options);
                break;
            case ToolId.stripMetadata: Images.StripMetadata(file, output = Out(Images.Own(file).Extension())); break;
            case ToolId.extractText:
                var read = new List<string>();
                for (int i = 0, count = Images.PageCount(file); i < count; i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    using var image = Images.Load(file, i);
                    read.Add(await Images.Recognize(image));
                }
                var text = string.Join(Environment.NewLine + Environment.NewLine, read).Trim();
                if (text.Length == 0) throw new KumquatException(Problem.NoText);
                await File.WriteAllTextAsync(output = Out("txt"), text, cancel);
                break;
            case ToolId.extractPDFText: await File.WriteAllTextAsync(output = Out("txt"), await Pdfs.Text(file, cancel), cancel); break;
            case ToolId.compressPDF:
                await Pdfs.Compress(file, output = Out("pdf"), options.StrongPdfCompression, cancel);
                OnlyIfSmaller(output, file);
                break;
            case ToolId.longImage: detail = $"{await Pdfs.LongImage(file, output = Out("png"), options.PdfDpi, cancel)} → 1"; break;
            case ToolId.rotatePDF: Pdfs.Rotate(file, output = Out("pdf")); break;
            case ToolId.numberPages: Pdfs.NumberPages(file, output = Out("pdf")); break;
            case ToolId.watermark when parameters is ToolParameters.Watermark { Text.Length: > 0 } mark: Pdfs.Watermark(file, output = Out("pdf"), mark.Text); break;
            case ToolId.protect when parameters is ToolParameters.Password { Value.Length: > 0 } pw: Pdfs.Protect(file, output = Out("pdf"), pw.Value); break;
            case ToolId.unlock when parameters is ToolParameters.Password pw: Pdfs.Unlock(file, output = Out("pdf"), pw.Value); break;
            case ToolId.pages when parameters is ToolParameters.Pages pages: detail = $"{Pdfs.KeepPages(file, output = Out("pdf"), pages.Spec)}"; break;
            case ToolId.split: return (Pdfs.Split(file, p, cancel), null);
            case ToolId.compressVideo:
                await FFmpeg.Compress(file, output = Out("mp4"), cancel);
                OnlyIfSmaller(output, file);
                break;
            case ToolId.fitVideo:
                if (Size(file) <= options.TargetBytes) throw new KumquatException(Problem.AlreadyFits);
                await FFmpeg.Fit(file, output = Out("mp4"), options.TargetBytes, cancel);
                break;
            case ToolId.mute: await FFmpeg.Mute(file, output = Out(ext), cancel); break;
            case ToolId.frames:
                Directory.CreateDirectory(output = p.NewFolder(file, FileKinds.Stem(file) + " " + p.Suffix(ToolId.frames)));
                await FFmpeg.Frames(file, output, options.FramesPerSecond, cancel);
                detail = $"{Directory.GetFiles(output).Length}";
                break;
            case ToolId.extract:
                output = p.NewFolder(file, FileKinds.Stem(file));
                var work = output + ".all";
                await Archives.Extract(file, work, cancel);
                // One folder inside? Use it instead of nesting folder/folder.
                var items = Directory.GetFileSystemEntries(work);
                Directory.Move(items.Length == 1 && Directory.Exists(items[0]) ? items[0] : work, output);
                break;
            default: throw new KumquatException(Problem.Cancelled);
        }
        return ([output], detail);
    }

    static void OnlyIfSmaller(string output, string source)
    {
        if (Size(output) >= Size(source)) throw new KumquatException(Problem.NotSmaller);
    }
}
