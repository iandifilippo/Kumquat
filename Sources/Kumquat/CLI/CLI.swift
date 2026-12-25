import AppKit
import KumquatCore

/// The `kumquat` command. The app binary runs it when started with a subcommand.
enum CLI {
    /// Returned by commands that keep running (watch) instead of exiting.
    static let keepRunning: Int32 = -1
    /// Keeps the folder watcher alive while `kumquat watch` runs.
    private static var activeWatcher: FolderWatcher?

    static let commands: Set<String> = ["convert", "tool", "formats", "watch", "engines", "find", "sizes", "dupes", "help", "--help", "-h", "version", "--version"]

    static let usage = """
    Kumquat — convert and edit files from Terminal.

    USAGE
      kumquat convert <files…> --to <format> [options]
      kumquat tool <name> <files…> [options]
      kumquat formats <file>              What a file can become
      kumquat watch <folder> (--to <format> | --tool <name>) [--move-originals]
      kumquat engines                     Optional engines found on this Mac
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
      merge, split, one-image, pages (--pages), watermark (--text), number,
      protect, unlock, compress-pdf, frames, mute, zip, extract

    EXAMPLES
      kumquat convert photo.heic --to jpg
      kumquat convert *.png --to webp -o converted
      kumquat tool compress IMG_*.jpg
      kumquat tool fit-size clip.mp4 --max-size 10MB
      kumquat convert ~/Photos --to webp --recursive
      kumquat watch ~/Downloads/Inbox --to pdf --move-originals
    """

    static let toolNames: [String: ToolID] = [
        "compress": .compress, "resize": .resize, "remove-bg": .removeBackground, "removebg": .removeBackground,
        "metadata": .stripMetadata, "text": .extractText, "ocr": .extractText, "rotate": .rotate, "flip": .flip,
        "bw": .grayscale, "grayscale": .grayscale, "background": .addBackground, "merge": .merge, "split": .split,
        "one-image": .longImage, "protect": .protect, "compress-pdf": .compressPDF, "frames": .frames,
        "mute": .mute, "compress-video": .compressVideo, "zip": .zip, "extract": .extract, "crop": .crop, "unlock": .unlock, "pages": .pages, "watermark": .watermark, "number": .numberPages, "fit-size": .fitSize, "fit-video": .fitVideo,
    ]

    /// Runs the command and returns the process exit code.
    @MainActor
    static func run(_ args: [String]) async -> Int32 {
        // Line-buffered so progress shows up immediately, even when piped.
        setvbuf(stdout, nil, _IOLBF, 0)
        var rest = Array(args.dropFirst())
        guard let command = rest.first else { print(usage); return 0 }
        rest.removeFirst()
        do {
            switch command {
            case "help", "--help", "-h": print(usage)
            case "version", "--version": print("Kumquat \(Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "dev")")
            case "engines": printEngines()
            case "find", "sizes", "dupes": return try turbo([command] + rest)
            case "formats": try formats(rest)
            case "convert": return try await convert(rest)
            case "tool": return try await tool(rest)
            case "watch":
                try watch(rest)
                return keepRunning
            default: print(usage); return 2
            }
            return 0
        } catch {
            fputs("kumquat: \(ActionRunner.message(for: error))\n", stderr)
            return 1
        }
    }

    // MARK: Commands

    @MainActor
    static func convert(_ args: [String]) async throws -> Int32 {
        var a = try Args(args)
        guard let to = a.value("--to", "-t"), let format = format(named: to) else {
            throw KumquatError.badData("Choose a format with --to: " + OutputFormat.allCases.map(\.rawValue).joined(separator: ", "))
        }
        let engine = try makeEngine(&a)
        return await runAction({ _ in .convert(format) }, files: expand(a), engine: engine, parameters: .none, json: a.flag("--json"))
    }

    @MainActor
    static func tool(_ args: [String]) async throws -> Int32 {
        var a = try Args(args)
        guard let name = a.files.first, let tool = toolNames[name.lowercased()] else {
            throw KumquatError.badData("Unknown tool. Run `kumquat help` for the list.")
        }
        a.files.removeFirst()
        var params = ToolParameters.none
        if tool == .resize { 
            guard let scale = Double(a.value("--scale") ?? "0.5"), (0.01...10).contains(scale) else { throw KumquatError.badData("--scale needs a number like 0.5") }
            params = .scale(scale)
        }
        if tool == .protect || tool == .unlock {
            // The environment variable keeps the password out of the shell history and `ps`.
            guard let pw = a.value("--password") ?? ProcessInfo.processInfo.environment["KUMQUAT_PASSWORD"], !pw.isEmpty else {
                throw KumquatError.badData("Add --password <password>, or set KUMQUAT_PASSWORD")
            }
            params = .password(pw)
        }
        if tool == .pages {
            guard let spec = a.value("--pages") else { throw KumquatError.badData("Add --pages, e.g. --pages \"1-3, 5\"") }
            params = .pages(spec)
        }
        if tool == .watermark {
            guard let text = a.value("--text"), !text.isEmpty else { throw KumquatError.badData("Add --text, e.g. --text DRAFT") }
            params = .watermark(text)
        }
        if tool == .crop { throw KumquatError.badData("Crop needs the app's editor; try it from the ring.") }
        if tool == .addBackground { params = .background(SettingsStore.shared.lastBackground) }
        let engine = try makeEngine(&a)
        // One name for people, whatever the file is: "compress" and "text" also work on PDFs and videos.
        return await runAction({ .tool(variant(of: tool, for: $0)) }, files: expand(a), engine: engine, parameters: params, json: a.flag("--json"))
    }

    /// Searching whole folders is done by kumquat-turbo, a small Rust program that comes inside the app.
    static func turbo(_ args: [String]) throws -> Int32 {
        let here = URL(fileURLWithPath: Bundle.main.executablePath ?? CommandLine.arguments[0]).resolvingSymlinksInPath().deletingLastPathComponent()
        let tool = here.appendingPathComponent("kumquat-turbo")
        guard FileManager.default.isExecutableFile(atPath: tool.path) else {
            throw KumquatError.badData("kumquat-turbo is missing from this copy of Kumquat. Install the latest release.")
        }
        // Replaces this process, so Ctrl-C, pipes and the exit code work as usual.
        var argv: [UnsafeMutablePointer<CChar>?] = ([tool.path] + args).map { strdup($0) }
        argv.append(nil)
        execv(tool.path, &argv)
        throw KumquatError.toolFailed("kumquat-turbo", String(cString: strerror(errno)))
    }

    static func formats(_ args: [String]) throws {
        let urls = try Args(args).files.map { URL(fileURLWithPath: $0) }
        guard !urls.isEmpty else { throw KumquatError.badData("Name a file, e.g. kumquat formats photo.heic") }
        let convert = ActionCatalog.convertActions(for: urls).compactMap { if case .convert(let f) = $0 { return f.rawValue } else { return nil } }
        let tools = ActionCatalog.toolActions(for: urls).compactMap { action -> String? in
            guard case .tool(let t) = action else { return nil }
            return preferredName(t)
        }
        print("Convert to: " + (convert.isEmpty ? "—" : convert.joined(separator: ", ")))
        print("Tools:      " + (tools.isEmpty ? "—" : tools.joined(separator: ", ")))
    }

    static func printEngines() {
        let e = Engines.current
        func line(_ name: String, _ url: URL?, _ hint: String) {
            print(url.map { "✓ \(name)  \($0.path)" } ?? "· \(name)  not installed — \(hint)")
        }
        line("FFmpeg     ", e.ffmpeg, "brew install ffmpeg")
        line("LibreOffice", e.soffice, "https://www.libreoffice.org")
        line("Ghostscript", e.ghostscript, "brew install ghostscript")
        line("cwebp      ", e.cwebp, "brew install webp")
        line("cjxl       ", e.cjxl, "brew install jpeg-xl")
    }

    @MainActor
    static func watch(_ args: [String]) throws {
        let a = try Args(args)
        let actionID: String
        if let to = a.value("--to", "-t") {
            guard let format = format(named: to) else { throw KumquatError.badData("Unknown format \(to)") }
            actionID = "convert.\(format.rawValue)"
        } else if let name = a.value("--tool"), let t = toolNames[name.lowercased()] {
            actionID = "tool.\(t.rawValue)"
        } else {
            throw KumquatError.badData("Add --to <format> or --tool <name>")
        }
        let move = a.flag("--move-originals")
        guard let path = a.files.first else { throw KumquatError.badData("Name a folder to watch") }
        let folder = URL(fileURLWithPath: (path as NSString).expandingTildeInPath, isDirectory: true)
        let rule = WatchRule(folder: folder.path, action: actionID, moveOriginals: move)
        let watcher = WatchService.watcher(for: rule) { message in print(message) }
        watcher.start()
        activeWatcher = watcher
        print("Watching \(folder.path) — press Ctrl-C to stop.")
    }

    // MARK: Helpers

    static func format(named name: String) -> OutputFormat? {
        let aliases = ["jpeg": "jpg", "tif": "tiff", "aif": "aiff", "markdown": "md", "yml": "yaml", "ndjson": "jsonl", "tar.gz": "tgz", "htm": "html"]
        let key = name.lowercased()
        return OutputFormat(rawValue: aliases[key] ?? key)
    }

    /// The tool that does the same job for another kind of file.
    static func variant(of tool: ToolID, for kind: FileKind) -> ToolID {
        switch (tool, kind) {
        case (.compress, .pdf): return .compressPDF
        case (.compress, .video): return .compressVideo
        case (.fitSize, .video): return .fitVideo
        case (.extractText, .pdf): return .extractPDFText
        case (.rotate, .pdf): return .rotatePDF
        default: return tool
        }
    }

    static func preferredName(_ tool: ToolID) -> String? {
        switch tool {
        case .compressPDF, .compressVideo: return "compress"
        case .fitVideo: return "fit-size"
        case .extractText, .extractPDFText: return "text"
        case .rotatePDF: return "rotate"
        case .grayscale: return "bw"
        case .removeBackground: return "remove-bg"
        default: return toolNames.first { $0.value == tool }?.key
        }
    }

    /// "10MB", "800 KB", "2.5m" or plain bytes.
    static func bytes(_ text: String) -> Int64? {
        let t = text.lowercased().replacingOccurrences(of: " ", with: "")
        let digits = t.prefix { $0.isNumber || $0 == "." }
        let units: [String: Double] = ["": 1, "b": 1, "k": 1e3, "kb": 1e3, "m": 1e6, "mb": 1e6, "g": 1e9, "gb": 1e9]
        guard let n = Double(digits), n > 0, let unit = units[String(t.dropFirst(digits.count))] else { return nil }
        return Int64(n * unit)
    }

    /// The files to work on; with --recursive, everything Kumquat knows inside the given folders.
    static func expand(_ a: Args) -> [String] {
        guard a.flag("--recursive") || a.flag("-r") else { return a.files }
        return a.files.flatMap { path -> [String] in
            let url = URL(fileURLWithPath: (path as NSString).expandingTildeInPath)
            guard FileKind.of(url) == .folder else { return [path] }
            let found = FileManager.default.enumerator(at: url, includingPropertiesForKeys: [.isRegularFileKey], options: [.skipsHiddenFiles, .skipsPackageDescendants])
            return (found?.allObjects as? [URL] ?? []).filter { ![.folder, .other].contains(FileKind.of($0)) }.map(\.path).sorted()
        }
    }

    static func makeEngine(_ a: inout Args) throws -> KumquatCore.Engine {
        var options = SettingsStore.shared.conversionOptions
        if let size = a.value("--max-size") {
            guard let n = bytes(size) else { throw KumquatError.badData("--max-size needs a size like 10MB or 800KB") }
            options.targetBytes = n
        }
        if let text = a.value("--quality", "-q") {
            guard let q = Double(text), (1...100).contains(q) else { throw KumquatError.badData("--quality needs a number from 1 to 100") }
            options.imageQuality = min(max(q / 100, 0.01), 1)
            options.compressQuality = options.imageQuality
        }
        var location = SettingsStore.shared.outputLocation
        if let out = a.value("-o", "--output") {
            location = .folder(URL(fileURLWithPath: (out as NSString).expandingTildeInPath, isDirectory: true))
        }
        let suffixes = Dictionary(uniqueKeysWithValues: ToolID.allCases.map { ($0, $0.fileSuffix) })
        return KumquatCore.Engine(options: options, planner: OutputPlanner(location: location) { suffixes[$0] ?? OutputPlanner.englishSuffix($0) })
    }

    @MainActor
    static func runAction(_ actionFor: (FileKind) -> KQAction, files: [String], engine: KumquatCore.Engine, parameters: ToolParameters, json: Bool) async -> Int32 {
        let urls = files.map { URL(fileURLWithPath: ($0 as NSString).expandingTildeInPath) }
        guard !urls.isEmpty else { fputs("kumquat: no files given\n", stderr); return 2 }
        let action = actionFor(FileKind.of(urls[0]))
        var failures: Int32 = 0
        // Group actions (merge, zip, several images → PDF) take all files at once.
        let grouped: Bool = {
            if case .tool(let t) = action { return t == .merge || t == .zip }
            if case .convert(.pdf) = action { return urls.count > 1 && engine.options.combineImagesIntoPDF }
            return false
        }()
        let batches = grouped ? [urls] : urls.map { [$0] }
        for batch in batches {
            do {
                for file in batch where !FileManager.default.fileExists(atPath: file.path) { throw KumquatError.unreadable(file) }
                let outcome = try await engine.run(grouped ? action : actionFor(FileKind.of(batch[0])), on: batch, parameters: parameters)
                if json {
                    printJSON(["ok": true, "input": batch.map(\.path), "output": outcome.outputs.map(\.path),
                               "inputBytes": outcome.inputBytes, "outputBytes": outcome.outputBytes])
                    continue
                }
                for out in outcome.outputs {
                    print("✓ \(batch.map(\.lastPathComponent).joined(separator: ", ")) → \(out.path)")
                }
            } catch {
                failures += 1
                if json {
                    printJSON(["ok": false, "input": batch.map(\.path), "error": ActionRunner.message(for: error)])
                    continue
                }
                fputs("✗ \(batch.map(\.lastPathComponent).joined(separator: ", ")): \(ActionRunner.message(for: error))\n", stderr)
            }
        }
        return failures == 0 ? 0 : 1
    }
}

private func printJSON(_ object: [String: Any]) {
    let data = (try? JSONSerialization.data(withJSONObject: object, options: [.sortedKeys, .withoutEscapingSlashes])) ?? Data()
    print(String(decoding: data, as: UTF8.self))
}

/// Minimal argument parsing: options with values, flags, and the remaining file names.
struct Args {
    var files: [String] = []
    private var options: [String: String] = [:]
    private var flags: Set<String> = []
    private static let valued: Set<String> = ["--to", "-t", "-o", "--output", "--quality", "-q", "--scale", "--password", "--tool", "--max-size", "--pages", "--text"]
    private static let known: Set<String> = ["--move-originals", "--json", "--recursive", "-r"]

    /// Unknown options are errors: a typo like `--qualty 50` must not be ignored.
    init(_ args: [String]) throws {
        var onlyFiles = false
        var i = 0
        while i < args.count {
            let a = args[i]
            // Everything after "--" is a file, even if it starts with a dash.
            if a == "--", !onlyFiles { onlyFiles = true; i += 1; continue }
            if !onlyFiles, Self.valued.contains(a) {
                guard i + 1 < args.count else { throw KumquatError.badData("\(a) needs a value") }
                options[a] = args[i + 1]
                i += 2
                continue
            }
            if !onlyFiles, a.hasPrefix("-"), a.count > 1 {
                guard Self.known.contains(a) else { throw KumquatError.badData("Unknown option \(a). Run `kumquat help`.") }
                flags.insert(a)
            } else {
                files.append(a)
            }
            i += 1
        }
    }

    func value(_ names: String...) -> String? { names.lazy.compactMap { options[$0] }.first }
    func flag(_ name: String) -> Bool { flags.contains(name) }
}
