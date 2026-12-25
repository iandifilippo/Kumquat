import AppKit
import AVFoundation
import ImageIO
import PDFKit

/// Runs one ring action on one or more files.
public struct Engine: Sendable {
    public var options: ConversionOptions
    public var planner: OutputPlanner

    public init(options: ConversionOptions = .init(), planner: OutputPlanner = .init()) {
        self.options = options
        self.planner = planner
    }

    /// - Parameter progress: called with (finished, total) after each file.
    public func run(_ action: KQAction, on urls: [URL], parameters: ToolParameters = .none,
                    progress: @escaping @Sendable (Int, Int) -> Void = { _, _ in }) async throws -> ActionOutcome {
        guard !urls.isEmpty else { throw KumquatError.badData("No files were given.") }
        do {
            return try await runBatch(action, on: urls, parameters: parameters, progress: progress)
        } catch {
            if Task.isCancelled { throw KumquatError.cancelled }
            throw error
        }
    }

    /// Runs `work` with a staging folder of its own, then moves what it made into place.
    private func staged(_ work: (Engine) async throws -> ([URL], String?)) async throws -> ([URL], String?) {
        var one = self
        let staging = OutputStaging()
        one.planner.staging = staging
        defer { staging.cleanUp() }
        let (made, detail) = try await work(one)
        return (try made.map(staging.commit), detail)
    }

    /// How many files to work on at once. Video, OCR and page layout already use the whole machine
    /// (or the main thread), so only light, independent work runs side by side.
    static func concurrency(for action: KQAction, kinds: Set<FileKind>) -> Int {
        switch action {
        case .tool(.removeBackground), .tool(.extractText): return 1
        default: break
        }
        guard kinds.isSubset(of: [.image, .audio, .subtitle]) else { return 1 }
        return min(4, max(1, ProcessInfo.processInfo.activeProcessorCount / 2))
    }

    private func runBatch(_ action: KQAction, on urls: [URL], parameters: ToolParameters,
                          progress: @escaping @Sendable (Int, Int) -> Void) async throws -> ActionOutcome {
        let inputBytes = urls.reduce(0) { $0 + $1.fileSize }

        // Group actions that turn many files into one.
        if case .tool(.merge) = action {
            let (made, _) = try await staged { me in
                let out = try me.planner.url(for: urls[0], tool: .merge, ext: "pdf")
                try PDFs.merge(urls, into: out)
                return ([out], nil)
            }
            progress(1, 1)
            return outcome(made, inputBytes)
        }
        if case .convert(.pdf) = action, urls.count > 1, options.combineImagesIntoPDF,
           Set(urls.map(FileKind.of)).isSubset(of: [.image, .pdf]) {
            let (made, _) = try await staged { me in
                let out = try me.planner.url(for: urls[0], tool: urls.allSatisfy { FileKind.of($0) == .pdf } ? .merge : nil, ext: "pdf")
                try PDFs.merge(urls, into: out)
                return ([out], nil)
            }
            progress(1, 1)
            return outcome(made, inputBytes)
        }

        if case .tool(.zip) = action {
            let name = urls.count == 1 ? OutputPlanner.stem(urls[0]) : planner.suffix(.zip)
            let (made, _) = try await staged { me in
                let out = try me.planner.url(for: urls[0], baseName: name, ext: "zip")
                try await Archives.zip(urls, to: out)
                return ([out], nil)
            }
            progress(1, 1)
            return outcome(made, inputBytes)
        }

        // One bad file never stops the others: failures are collected and reported at the end.
        typealias One = Result<([URL], String?), Error>
        var results: [Int: One] = [:]
        let width = min(urls.count, Self.concurrency(for: action, kinds: Set(urls.map(FileKind.of))))
        try await withThrowingTaskGroup(of: (Int, One).self) { group in
            var next = 0
            func startNext() {
                guard next < urls.count else { return }
                let i = next
                next += 1
                group.addTask {
                    do {
                        return (i, .success(try await self.staged { try await $0.runSingle(action, url: urls[i], parameters: parameters) }))
                    } catch {
                        return (i, .failure(error))
                    }
                }
            }
            for _ in 0..<width { startNext() }
            while let (i, result) = try await group.next() {
                try Task.checkCancellation()
                results[i] = result
                progress(results.count, urls.count)
                startNext()
            }
        }

        var outputs: [URL] = [], detail: String?, failures: [ActionOutcome.Failure] = [], unchanged: Error?
        for (i, url) in urls.enumerated() {
            switch results[i] {
            case .success(let (made, info)):
                outputs += made
                detail = info ?? detail
            case .failure(let error):
                switch error {
                // A file that won't shrink isn't a failure; there was just nothing to do.
                case KumquatError.notSmaller, KumquatError.alreadyFits: unchanged = error
                default: failures.append(.init(file: url, error: error))
                }
            case nil: break
            }
        }
        if outputs.isEmpty, let error = failures.first?.error ?? unchanged { throw error }
        var result = outcome(outputs, inputBytes, detail: urls.count == 1 ? detail : nil)
        result.failures = failures
        return result
    }

    private func outcome(_ outputs: [URL], _ inputBytes: Int64, detail: String? = nil) -> ActionOutcome {
        ActionOutcome(outputs: outputs, inputBytes: inputBytes, outputBytes: outputs.reduce(0) { $0 + $1.fileSize }, detail: detail)
    }

    private func runSingle(_ action: KQAction, url: URL, parameters: ToolParameters) async throws -> ([URL], String?) {
        switch action {
        case .convert(let format): return (try await convert(url, to: format), nil)
        case .tool(let tool):
            guard tool != .extractText, FileKind.of(url) == .image, Images.pageCount(url) > 1 else { return try await apply(tool, to: url, parameters: parameters) }
            // A scan with several pages: each page by itself, so none gets lost.
            let temp = try Archives.temporaryFolder()
            defer { try? FileManager.default.removeItem(at: temp) }
            var one = self
            one.planner.location = .folder(try planner.directory(for: url))
            var made: [URL] = []
            for i in 0..<Images.pageCount(url) {
                try Task.checkCancellation()
                let single = temp.appendingPathComponent(OutputPlanner.stem(url) + String(format: " %03d.tiff", i + 1))
                let (image, props) = try Images.load(url, page: i)
                try Images.write(image, to: single, format: .tiff, quality: 1, properties: props)
                made += try await one.apply(tool, to: single, parameters: parameters).0
            }
            return (made, nil)
        }
    }

    // MARK: - Convert

    private func writeImage(_ url: URL, page: Int, to target: URL, format: OutputFormat) async throws {
        let engines = Engines.current
        let external = format == .webp || (format == .jxl && !OutputFormat.writableImageFormats.contains(.jxl))
        if format == .webp, !engines.canWriteWebP { throw KumquatError.needsEngine("WebP") }
        if external, format == .jxl, engines.cjxl == nil { throw KumquatError.needsEngine("JPEG XL") }
        let (image, props) = try Images.load(url, page: page)
        guard external else {
            return try Images.write(image, to: target, format: format, quality: options.imageQuality, properties: options.keepMetadata ? props : nil)
        }
        // The encoders read few camera formats, so ImageIO decodes for them.
        let temp = FileManager.default.temporaryDirectory.appendingPathComponent("kumquat-\(UUID().uuidString).png")
        defer { try? FileManager.default.removeItem(at: temp) }
        try Images.write(image, to: temp, format: .png, quality: 1)
        if format == .webp { return try await FFmpeg.webp(temp, to: target, quality: options.imageQuality) }
        _ = try await Engines.run(engines.cjxl!, ["--quiet", "-q", "\(Int(options.imageQuality * 100))", temp.path, target.path])
    }

    private func convert(_ url: URL, to format: OutputFormat) async throws -> [URL] {
        let kind = FileKind.of(url)
        let ext = url.pathExtension.lowercased()
        let engines = Engines.current
        let out = { try planner.url(for: url, ext: format.fileExtension) }

        switch (kind, format) {
        case (.image, .pdf) where Images.pageCount(url) > 1:
            let target = try out()
            try PDFs.merge([url], into: target)
            return [target]

        case (.image, _):
            // Scanners put several pages in one TIFF; each becomes a picture, like the pages of a PDF.
            let count = Images.pageCount(url)
            var outs: [URL] = []
            for i in 0..<count {
                try Task.checkCancellation()
                let target = try planner.url(for: url, extra: count > 1 ? String(format: "%03d", i + 1) : nil, ext: format.fileExtension)
                try await writeImage(url, page: i, to: target, format: format)
                outs.append(target)
            }
            return outs

        case (.pdf, .jpg), (.pdf, .png), (.pdf, .tiff):
            let doc = try PDFs.open(url)
            var outs: [URL] = []
            for i in 0..<doc.pageCount {
                guard let page = doc.page(at: i), let image = PDFs.render(page, dpi: options.pdfDPI) else { continue }
                let extra = doc.pageCount > 1 ? String(format: "%03d", i + 1) : nil
                let target = try planner.url(for: url, extra: extra, ext: format.fileExtension)
                try Images.write(image, to: target, format: format, quality: options.imageQuality)
                outs.append(target)
            }
            return outs

        case (.pdf, .txt):
            let target = try out()
            try Data(PDFs.text(of: PDFs.open(url)).utf8).write(to: target)
            return [target]

        case (.pdf, .epub):
            let target = try out()
            try await MainActor.run { PDFs.attributedText(of: try PDFs.open(url)) }
                .write(epubTitled: OutputPlanner.stem(url), to: target)
            return [target]

        case (.pdf, _):
            let target = try out()
            try await MainActor.run {
                try Documents.write(PDFs.attributedText(of: try PDFs.open(url)), to: target, format: format)
            }
            return [target]

        case (.document, .pdf) where options.preferLibreOffice && engines.soffice != nil && ["doc", "docx", "odt", "rtf"].contains(ext):
            // LibreOffice keeps headers, tables and page layout that AppKit flattens.
            let target = try out()
            try await LibreOffice.convert(url, to: target, filter: "pdf")
            return [target]

        case (.document, .epub):
            let target = try out()
            try await MainActor.run { try Documents.read(url) }.write(epubTitled: OutputPlanner.stem(url), to: target)
            return [target]

        case (.document, _):
            let target = try out()
            try await MainActor.run {
                try Documents.write(try Documents.read(url), to: target, format: format)
            }
            return [target]

        case (.ebook, _):
            let target = try out()
            let book = try await EPUB.read(url)
            try await MainActor.run { try Documents.write(book, to: target, format: format) }
            return [target]

        case (.data, .plist) where ext == "json":
            let target = try out()
            try DataFiles.jsonToPlist(url, to: target)
            return [target]

        case (.data, .yaml) where ["json", "plist"].contains(ext):
            // Straight from the parsed values, so nested data survives.
            let target = try out()
            try Data(DataFiles.yaml(try DataFiles.object(url)).utf8).write(to: target)
            return [target]

        case (.data, .jsonl) where ext == "json":
            let target = try out()
            try DataFiles.jsonLines(try DataFiles.object(url)).write(to: target)
            return [target]

        case (.data, .json) where ["jsonl", "ndjson"].contains(ext):
            let target = try out()
            try DataFiles.prettyJSON(try DataFiles.object(url)).write(to: target)
            return [target]

        case (.data, .json) where ext == "plist":
            let target = try out()
            try DataFiles.plistToJSON(url, to: target)
            return [target]

        case (.data, _):
            let target = try out()
            let table = try await DataFiles.readTable(url)
            if table.isEmpty { throw KumquatError.badData("The table is empty.") }
            try await DataFiles.write(table, to: target, format: format, title: OutputPlanner.stem(url))
            return [target]

        case (.office, _):
            let target = try out()
            try await LibreOffice.convert(url, to: target, filter: LibreOffice.filter(for: format))
            return [target]

        case (.subtitle, _):
            let target = try out()
            try Subtitles.write(try Subtitles.read(url), to: target, format: format)
            return [target]

        case (.archive, .zip), (.archive, .tgz):
            let target = try out()
            let temp = try Archives.temporaryFolder()
            defer { try? FileManager.default.removeItem(at: temp) }
            try await Archives.extract(url, into: temp)
            if format == .zip {
                let items = try FileManager.default.contentsOfDirectory(at: temp, includingPropertiesForKeys: nil)
                try await Archives.zip(items, to: target)
            } else {
                try await Archives.tarGz(folder: temp, to: target)
            }
            return [target]

        case (.video, .gif):
            let target = try out()
            if FileKind.isNativeMedia(url) {
                try await Media.gif(url, to: target, fps: options.gifFPS, maxWidth: options.gifMaxWidth, maxSeconds: options.gifMaxSeconds)
            } else {
                try await FFmpeg.gif(url, to: target, fps: options.gifFPS, maxWidth: options.gifMaxWidth, maxSeconds: options.gifMaxSeconds)
            }
            return [target]

        case (.video, _):
            let target = try out()
            if FileKind.isNativeMedia(url), [.mp4, .mov, .m4v, .m4a].contains(format) {
                try await Media.exportVideo(url, to: target, format: format)
            } else {
                try await FFmpeg.convert(url, to: target, format: format)
            }
            return [target]

        case (.audio, _):
            let target = try out()
            if FileKind.isNativeMedia(url), [.m4a, .wav, .aiff, .flac, .caf].contains(format) {
                try await Media.convertAudio(url, to: target, format: format)
            } else {
                try await FFmpeg.convert(url, to: target, format: format)
            }
            return [target]

        default:
            throw KumquatError.unsupported("\(url.pathExtension.uppercased()) → \(format.label)")
        }
    }

    // MARK: - Tools

    private func sameFormat(_ url: URL) -> OutputFormat {
        OutputFormat.writableImageFormats.first { $0.matches(url) } ?? .png
    }

    private func dimensions(_ a: CGImage, _ b: CGImage) -> String {
        "\(a.width)×\(a.height) → \(b.width)×\(b.height)"
    }

    private func apply(_ tool: ToolID, to url: URL, parameters: ToolParameters) async throws -> ([URL], String?) {
        switch tool {
        case .compress:
            let (image, props) = try Images.load(url)
            var scaled = image
            if let maxSide = options.compressMaxDimension { scaled = Images.fit(image, maxSide: maxSide) }
            // Lossy formats stay as they are; lossless ones become JPG (or HEIC if they have transparency).
            var format = sameFormat(url)
            if ![.jpg, .heic, .avif].contains(format) { format = Images.hasAlpha(scaled) ? .heic : .jpg }
            let out = try planner.url(for: url, tool: .compress, ext: format.fileExtension)
            try Images.write(scaled, to: out, format: format, quality: options.compressQuality, properties: options.keepMetadata ? props : nil)
            try Self.keepOnlyIfSmaller(out, than: url)
            return ([out], scaled.width != image.width ? dimensions(image, scaled) : nil)

        case .fitSize:
            guard url.fileSize > options.targetBytes else { throw KumquatError.alreadyFits }
            let (image, props) = try Images.load(url)
            var format = sameFormat(url)
            if ![.jpg, .heic, .avif].contains(format) { format = Images.hasAlpha(image) ? .heic : .jpg }
            let out = try planner.url(for: url, tool: .fitSize, ext: format.fileExtension)
            let made = try Images.writeFitting(image, to: out, format: format, maxBytes: options.targetBytes, properties: options.keepMetadata ? props : nil)
            return ([out], made.width != image.width ? dimensions(image, made) : nil)

        case .resize, .crop, .rotate, .flip, .grayscale, .addBackground, .removeBackground:
            let (image, props) = try Images.load(url)
            var format = sameFormat(url)
            let result: CGImage
            switch (tool, parameters) {
            case (.resize, .resize(let w, let h)): result = Images.resized(image, width: w, height: h)
            case (.resize, .scale(let f)):
                result = Images.resized(image, width: max(1, Int(Double(image.width) * f)), height: max(1, Int(Double(image.height) * f)))
            case (.resize, _): result = Images.resized(image, width: image.width / 2, height: image.height / 2)
            case (.crop, .crop(let rect)): result = Images.cropped(image, to: rect)
            case (.rotate, _): result = Images.rotatedClockwise(image)
            case (.flip, _): result = Images.flippedHorizontally(image)
            case (.grayscale, _): result = Images.grayscale(image)
            case (.addBackground, .background(let style)):
                result = BackgroundRenderer.render(image, style: style)
                format = .png
            case (.addBackground, _):
                result = BackgroundRenderer.render(image, style: BackgroundStyle())
                format = .png
            case (.removeBackground, _):
                result = try VisionTools.removeBackground(image)
                format = .png
            default:
                throw KumquatError.unsupported(tool.rawValue)
            }
            let out = try planner.url(for: url, tool: tool, ext: format.fileExtension)
            try Images.write(result, to: out, format: format, quality: 0.95, properties: options.keepMetadata ? props : nil)
            let changesSize = [.resize, .crop, .addBackground].contains(tool)
            return ([out], changesSize ? dimensions(image, result) : nil)

        case .stripMetadata:
            let out = try planner.url(for: url, tool: .stripMetadata, ext: url.pathExtension.isEmpty ? "png" : url.pathExtension)
            try stripMetadata(url, to: out)
            return ([out], nil)

        case .extractText:
            let text = try (0..<Images.pageCount(url)).map { try VisionTools.recognizeText(try Images.load(url, page: $0).image) }.joined(separator: "\n\n")
            if text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty { throw KumquatError.noText }
            let out = try planner.url(for: url, tool: .extractText, ext: "txt")
            try Data(text.utf8).write(to: out)
            return ([out], nil)

        case .extractPDFText:
            let out = try planner.url(for: url, tool: .extractPDFText, ext: "txt")
            try Data(PDFs.text(of: PDFs.open(url)).utf8).write(to: out)
            return ([out], nil)

        case .compressPDF:
            let out = try planner.url(for: url, tool: .compressPDF, ext: "pdf")
            if options.pdfCompression == .strong {
                try PDFs.compressStrongly(url, to: out)
            } else if Engines.current.ghostscript != nil {
                try await Ghostscript.compress(url, to: out, setting: "ebook")
                try Self.keepOnlyIfSmaller(out, than: url)
            } else {
                try PDFs.compress(url, to: out)
            }
            return ([out], nil)

        case .longImage:
            let doc = try PDFs.open(url)
            let pages = (0..<doc.pageCount).compactMap { doc.page(at: $0).flatMap { PDFs.render($0, dpi: options.pdfDPI) } }
            guard let tall = Images.stacked(pages) else { throw KumquatError.unreadable(url) }
            let out = try planner.url(for: url, tool: .longImage, ext: "png")
            try Images.write(tall, to: out, format: .png, quality: 1)
            return ([out], "\(pages.count) → 1")

        case .frames:
            let folder = try planner.folder(for: url, name: OutputPlanner.stem(url) + " " + planner.suffix(.frames))
            if FileKind.isNativeMedia(url) {
                _ = try await Media.frames(url, into: folder, fps: options.framesPerSecond)
            } else {
                try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
                try await FFmpeg.frames(url, into: folder, fps: options.framesPerSecond)
            }
            let count = (try? FileManager.default.contentsOfDirectory(atPath: folder.path).count) ?? 0
            return ([folder], "\(count)")

        case .extract:
            let folder = try planner.folder(for: url, name: Archives.baseName(url))
            let temp = try Archives.temporaryFolder()
            defer { try? FileManager.default.removeItem(at: temp) }
            try await Archives.extract(url, into: temp)
            // One folder inside? Use it instead of nesting folder/folder.
            try FileManager.default.moveItem(at: try Archives.flatten(temp), to: folder)
            return ([folder], nil)

        case .rotatePDF:
            let out = try planner.url(for: url, tool: .rotatePDF, ext: "pdf")
            try PDFs.rotate(url, to: out)
            return ([out], nil)

        case .protect:
            guard case .password(let pw) = parameters, !pw.isEmpty else { throw KumquatError.cancelled }
            let out = try planner.url(for: url, tool: .protect, ext: "pdf")
            try PDFs.protect(url, password: pw, to: out)
            return ([out], nil)

        case .unlock:
            guard case .password(let pw) = parameters else { throw KumquatError.cancelled }
            let out = try planner.url(for: url, tool: .unlock, ext: "pdf")
            try PDFs.unlock(url, password: pw, to: out)
            return ([out], nil)

        case .pages:
            guard case .pages(let spec) = parameters else { throw KumquatError.cancelled }
            let out = try planner.url(for: url, tool: .pages, ext: "pdf")
            let count = try PDFs.keepPages(url, spec: spec, to: out)
            return ([out], "\(count)")

        case .watermark:
            guard case .watermark(let text) = parameters, !text.isEmpty else { throw KumquatError.cancelled }
            let out = try planner.url(for: url, tool: .watermark, ext: "pdf")
            try PDFs.watermark(url, text: text, to: out)
            return ([out], nil)

        case .numberPages:
            let out = try planner.url(for: url, tool: .numberPages, ext: "pdf")
            try PDFs.numberPages(url, to: out)
            return ([out], nil)

        case .split:
            let doc = try PDFs.open(url)
            var outs: [URL] = []
            for i in 0..<doc.pageCount {
                guard let page = doc.page(at: i) else { continue }
                let single = PDFDocument()
                single.insert(page, at: 0)
                let out = try planner.url(for: url, tool: .split, extra: "\(i + 1)", ext: "pdf")
                guard single.write(to: out) else { throw KumquatError.writeFailed(out) }
                outs.append(out)
            }
            return (outs, nil)

        case .compressVideo:
            let out = try planner.url(for: url, tool: .compressVideo, ext: "mp4")
            if FileKind.isNativeMedia(url) {
                try await Media.exportVideo(url, to: out, format: .mp4, preset: AVAssetExportPresetHEVC1920x1080)
            } else {
                try await FFmpeg.compress(url, to: out)
            }
            try Self.keepOnlyIfSmaller(out, than: url)
            return ([out], nil)

        case .fitVideo:
            guard url.fileSize > options.targetBytes else { throw KumquatError.alreadyFits }
            let out = try planner.url(for: url, tool: .fitVideo, ext: "mp4")
            try await FFmpeg.fit(url, to: out, maxBytes: options.targetBytes)
            return ([out], nil)

        case .mute:
            if !FileKind.isNativeMedia(url) {
                let out = try planner.url(for: url, tool: .mute, ext: url.pathExtension)
                try await FFmpeg.mute(url, to: out)
                return ([out], nil)
            }
            let format: OutputFormat = url.pathExtension.lowercased() == "mov" ? .mov : .mp4
            let out = try planner.url(for: url, tool: .mute, ext: format.fileExtension)
            try await Media.exportVideo(url, to: out, format: format, preset: AVAssetExportPresetPassthrough, removeAudio: true)
            return ([out], nil)

        case .merge, .zip:
            throw KumquatError.unsupported("This tool needs several files")
        }
    }

    /// Deletes a "compressed" file that came out no smaller than its source.
    static func keepOnlyIfSmaller(_ output: URL, than source: URL) throws {
        guard output.fileSize >= source.fileSize else { return }
        try? FileManager.default.removeItem(at: output)
        throw KumquatError.notSmaller
    }

    /// Removes location and camera data without re-encoding when ImageIO allows it.
    private func stripMetadata(_ url: URL, to out: URL) throws {
        guard let source = CGImageSourceCreateWithURL(url as CFURL, nil), let type = CGImageSourceGetType(source),
              let dest = CGImageDestinationCreateWithURL(out as CFURL, type, 1, nil) else { throw KumquatError.unreadable(url) }
        let props = (CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any]) ?? [:]
        let metadata = CGImageMetadataCreateMutable()
        if let orientation = props[kCGImagePropertyOrientation] as? Int {
            CGImageMetadataSetValueMatchingImageProperty(metadata, kCGImagePropertyTIFFDictionary, kCGImagePropertyTIFFOrientation, orientation as CFNumber)
        }
        let options: [CFString: Any] = [
            kCGImageDestinationMetadata: metadata,
            kCGImageDestinationMergeMetadata: false,
            kCGImageMetadataShouldExcludeGPS: true,
            kCGImageMetadataShouldExcludeXMP: true,
        ]
        var error: Unmanaged<CFError>?
        if CGImageDestinationCopyImageSource(dest, source, options as CFDictionary, &error) { return }
        // Fall back to re-encoding the pixels with no metadata at all.
        try? FileManager.default.removeItem(at: out)
        let (image, _) = try Images.load(url)
        try Images.write(image, to: out, format: sameFormat(url), quality: 0.95, properties: nil)
    }
}

extension NSAttributedString {
    /// Small helper so conversions read naturally: `text.write(epubTitled:to:)`.
    func write(epubTitled title: String, to url: URL) async throws {
        try await EPUB.write(self, title: title, to: url)
    }
}
