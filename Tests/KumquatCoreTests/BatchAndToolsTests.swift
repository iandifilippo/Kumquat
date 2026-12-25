import AppKit
import ImageIO
import PDFKit
import XCTest
@testable import KumquatCore

/// Batches, names, clean-up and the tools added in 1.1.
final class BatchAndToolsTests: XCTestCase {
    var dir: URL!

    override func setUpWithError() throws {
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("kumquat-tests-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        Engines.override(Engines())
    }

    override func tearDownWithError() throws {
        Engines.override(nil)
        try? FileManager.default.removeItem(at: dir)
    }

    private func names() throws -> [String] { try FileManager.default.contentsOfDirectory(atPath: dir.path).sorted() }

    /// Noise, so compression has real work to do.
    @discardableResult
    private func image(_ name: String, side: Int = 64) throws -> URL {
        let ctx = Images.context(width: side, height: side, opaque: true)!
        let bytes = ctx.data!.bindMemory(to: UInt8.self, capacity: ctx.bytesPerRow * side)
        var seed: UInt32 = 7
        for i in 0..<ctx.bytesPerRow * side { seed = seed &* 1_664_525 &+ 1_013_904_223; bytes[i] = UInt8(truncatingIfNeeded: seed >> 24) }
        let url = dir.appendingPathComponent(name)
        try Images.write(ctx.makeImage()!, to: url, format: url.pathExtension == "bmp" ? .bmp : .png, quality: 1)
        return url
    }

    private func pdf(_ name: String, pages: Int) throws -> URL {
        let doc = PDFDocument()
        for i in 0..<pages {
            // Each page gets its own width, so tests can tell them apart.
            let size = NSSize(width: 100 + i * 10, height: 100)
            let img = NSImage(size: size, flipped: false) { NSColor.white.setFill(); $0.fill(); return true }
            doc.insert(PDFPage(image: img)!, at: i)
        }
        let url = dir.appendingPathComponent(name)
        XCTAssertTrue(doc.write(to: url))
        return url
    }

    private func write(_ name: String, _ text: String) throws -> URL {
        let url = dir.appendingPathComponent(name)
        try Data(text.utf8).write(to: url)
        return url
    }

    private func convert(_ url: URL, _ format: OutputFormat) async throws -> String {
        let out = try await Engine().run(.convert(format), on: [url]).outputs
        return try String(contentsOf: out[0], encoding: .utf8)
    }

    // MARK: Batches

    func testOneBadFileDoesNotStopTheRest() async throws {
        let good = try image("a.png"), good2 = try image("c.png")
        let bad = try write("b.png", "not a picture")
        let outcome = try await Engine().run(.convert(.jpg), on: [good, bad, good2])
        XCTAssertEqual(outcome.outputs.map(\.lastPathComponent), ["a.jpg", "c.jpg"])
        XCTAssertEqual(outcome.failures.map(\.file), [bad])
    }

    func testOnlyBadFilesThrows() async throws {
        let bad = try write("b.png", "not a picture")
        do {
            _ = try await Engine().run(.convert(.jpg), on: [bad])
            XCTFail("should throw")
        } catch KumquatError.unreadable(let url) { XCTAssertEqual(url, bad) }
    }

    func testFilesConvertedTogetherNeverShareAName() async throws {
        // Different sources, same result name: both must survive.
        let files = [try image("same.png"), try image("same.bmp")]
        for _ in 0..<5 {
            let outcome = try await Engine().run(.convert(.jpg), on: files)
            XCTAssertEqual(Set(outcome.outputs.map(\.path)).count, 2)
            for out in outcome.outputs { XCTAssertTrue(FileManager.default.fileExists(atPath: out.path)) }
        }
    }

    func testNothingHalfWrittenIsLeftAfterAFailure() async throws {
        let source = try image("big.png", side: 256)
        var options = ConversionOptions()
        options.targetBytes = 50 // impossible
        let before = try names()
        do {
            _ = try await Engine(options: options).run(.tool(.fitSize), on: [source])
            XCTFail("should throw")
        } catch KumquatError.cannotFit {}
        XCTAssertEqual(try names(), before)
    }

    func testCancellingStopsARunningCommand() async throws {
        let started = Date()
        let task = Task { try await Engines.run(URL(fileURLWithPath: "/bin/sleep"), ["30"]) }
        try await Task.sleep(nanoseconds: 300_000_000)
        task.cancel()
        do {
            _ = try await task.value
            XCTFail("should throw")
        } catch KumquatError.cancelled {}
        XCTAssertLessThan(Date().timeIntervalSince(started), 10)
    }

    // MARK: Fit Size

    func testFitSizeStaysUnderTheLimit() async throws {
        let source = try image("photo.png", side: 600)
        var options = ConversionOptions()
        options.targetBytes = 60_000
        let out = try await Engine(options: options).run(.tool(.fitSize), on: [source]).outputs[0]
        XCTAssertLessThanOrEqual(out.fileSize, 60_000)
        XCTAssertGreaterThan(out.fileSize, 10_000, "shouldn't throw away more quality than needed")
    }

    func testFitSizeLeavesSmallFilesAlone() async throws {
        let source = try image("small.png")
        do {
            _ = try await Engine().run(.tool(.fitSize), on: [source])
            XCTFail("should throw")
        } catch KumquatError.alreadyFits {}
    }

    func testVideoBudget() {
        let short = FFmpeg.FitPlan(seconds: 10, maxBytes: 10_000_000)
        XCTAssertEqual(short?.maxWidth, 1920)
        let long = FFmpeg.FitPlan(seconds: 600, maxBytes: 10_000_000)!
        XCTAssertLessThan(Double(long.videoBitrate + long.audioBitrate) * 600 / 8, 10_000_000)
        XCTAssertNil(FFmpeg.FitPlan(seconds: 7200, maxBytes: 1_000_000))
    }

    // MARK: PDFs

    func testPageRanges() {
        XCTAssertEqual(PageRange.parse("1-3, 5", count: 9), [0, 1, 2, 4])
        XCTAssertEqual(PageRange.parse("8-", count: 9), [7, 8])
        XCTAssertEqual(PageRange.parse("-2", count: 9), [0, 1])
        XCTAssertEqual(PageRange.parse("3-1", count: 9), [2, 1, 0])
        for bad in ["", "0", "10", "a", "1-2-3", "-", "1-99"] { XCTAssertNil(PageRange.parse(bad, count: 9), bad) }
    }

    func testPickPagesKeepsOrder() async throws {
        let source = try pdf("doc.pdf", pages: 4)
        let out = try await Engine().run(.tool(.pages), on: [source], parameters: .pages("4, 1-2")).outputs[0]
        let doc = PDFDocument(url: out)!
        XCTAssertEqual((0..<doc.pageCount).map { doc.page(at: $0)!.bounds(for: .mediaBox).width }, [130, 100, 110])
    }

    func testWatermarkAndPageNumbersKeepTheText() async throws {
        let source = try pdf("doc.pdf", pages: 3)
        let marked = try await Engine().run(.tool(.watermark), on: [source], parameters: .watermark("DRAFT")).outputs[0]
        let numbered = try await Engine().run(.tool(.numberPages), on: [marked]).outputs[0]
        let doc = PDFDocument(url: numbered)!
        XCTAssertEqual(doc.pageCount, 3)
        for i in 0..<3 {
            XCTAssertTrue(doc.page(at: i)!.string!.contains("\(i + 1) / 3"))
            XCTAssertEqual(doc.page(at: i)!.bounds(for: .mediaBox).width, PDFDocument(url: source)!.page(at: i)!.bounds(for: .mediaBox).width)
        }
        XCTAssertTrue(doc.string!.contains("DRAFT"))
    }

    func testLongTextBecomesRealPages() async throws {
        let source = dir.appendingPathComponent("long.md")
        try ("[site](https://example.com)\n\n" + (1...300).map { "Line \($0)" }.joined(separator: "\n\n")).write(to: source, atomically: true, encoding: .utf8)
        let doc = PDFDocument(url: try await Engine().run(.convert(.pdf), on: [source]).outputs[0])!
        XCTAssertGreaterThan(doc.pageCount, 3)
        XCTAssertLessThan(doc.page(at: 0)!.bounds(for: .mediaBox).height, 900)
        for n in [1, 150, 300] { XCTAssertTrue(doc.string!.contains("Line \(n)")) }
        XCTAssertEqual(doc.page(at: 0)!.annotations.first?.url?.host, "example.com")
    }

    func testHTMLWithoutCharsetKeepsAccents() async throws {
        let source = dir.appendingPathComponent("a.html")
        try "<h1>Título</h1><p>Ñandú</p>".write(to: source, atomically: true, encoding: .utf8)
        let text = try String(contentsOf: try await Engine().run(.convert(.txt), on: [source]).outputs[0], encoding: .utf8)
        XCTAssertTrue(text.contains("Título") && text.contains("Ñandú"), text)
    }

    func testSpreadsheetDates() {
        let date = { DataFiles.dateText($0, format: $1, from1904: false) }
        XCTAssertEqual(date("46381", "dd/mm/yyyy"), "2026-12-25")
        XCTAssertEqual(date("46381.5", "yyyy-mm-dd h:mm"), "2026-12-25 12:00:00")
        XCTAssertEqual(date("0.25", "h:mm AM/PM"), "06:00:00")
        XCTAssertEqual(date("1.5", "[h]:mm"), "36:00:00")
        XCTAssertEqual(date("1", "d/m/yy"), "1900-01-01")
        for format in ["0.00", "[Red]0", "#,##0 \"days\"", "General"] { XCTAssertNil(date("12", format), format) }
        XCTAssertEqual(DataFiles.dateText("0", format: "yyyy-mm-dd", from1904: true), "1904-01-01")
    }

    func testScansKeepEveryPage() async throws {
        let scan = dir.appendingPathComponent("scan.tif")
        let destination = try XCTUnwrap(CGImageDestinationCreateWithURL(scan as CFURL, "public.tiff" as CFString, 3, nil))
        for width in [100, 200, 300] {
            let context = try XCTUnwrap(CGContext(data: nil, width: width, height: 50, bitsPerComponent: 8, bytesPerRow: 0, space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue))
            CGImageDestinationAddImage(destination, try XCTUnwrap(context.makeImage()), nil)
        }
        XCTAssertTrue(CGImageDestinationFinalize(destination))
        let pdf = try await Engine().run(.convert(.pdf), on: [scan]).outputs[0]
        XCTAssertEqual(PDFDocument(url: pdf)?.pageCount, 3)
        let pictures = try await Engine().run(.convert(.jpg), on: [scan]).outputs
        XCTAssertEqual(pictures.map(\.lastPathComponent), ["scan 001.jpg", "scan 002.jpg", "scan 003.jpg"])
        XCTAssertEqual(try pictures.map { try Images.load($0).image.width }, [100, 200, 300])
    }

    /// A file that appears while Kumquat works must survive, whether the work succeeds or not.
    func testFilesThatAppearMeanwhileAreSafe() async throws {
        let staging = OutputStaging()
        let final = dir.appendingPathComponent("a.pdf")
        let work = try staging.work(for: final)
        try "made".write(to: work, atomically: true, encoding: .utf8)
        try "mine".write(to: final, atomically: true, encoding: .utf8)
        XCTAssertEqual(try staging.commit(work).lastPathComponent, "a 2.pdf")

        let folder = dir.appendingPathComponent("big", isDirectory: true)
        try FileManager.default.createDirectory(at: try staging.work(for: folder), withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try "mine".write(to: folder.appendingPathComponent("mine.txt"), atomically: true, encoding: .utf8)
        staging.cleanUp()
        XCTAssertEqual(try String(contentsOf: final, encoding: .utf8), "mine")
        XCTAssertEqual(try String(contentsOf: folder.appendingPathComponent("mine.txt"), encoding: .utf8), "mine")
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: dir.path).sorted(), ["a 2.pdf", "a.pdf", "big"])
    }

    func testLockedPDFs() async throws {
        let source = try pdf("doc.pdf", pages: 2)
        let locked = try await Engine().run(.tool(.protect), on: [source], parameters: .password("secret")).outputs[0]
        do {
            _ = try await Engine().run(.convert(.jpg), on: [locked])
            XCTFail("a locked PDF would give blank pages")
        } catch KumquatError.locked {}
        do {
            _ = try await Engine().run(.tool(.unlock), on: [locked], parameters: .password("wrong"))
            XCTFail("wrong password")
        } catch KumquatError.wrongPassword {}
        let open = try await Engine().run(.tool(.unlock), on: [locked], parameters: .password("secret")).outputs[0]
        let doc = PDFDocument(url: open)!
        XCTAssertFalse(doc.isLocked)
        XCTAssertFalse(doc.isEncrypted)
        XCTAssertEqual(doc.pageCount, 2)
    }

    // MARK: ZIP

    func testZipKeepsFilesWithTheSameName() async throws {
        var files: [URL] = []
        for folder in ["one", "two"] {
            let sub = dir.appendingPathComponent(folder)
            try FileManager.default.createDirectory(at: sub, withIntermediateDirectories: true)
            files.append(try write("\(folder)/-notes.txt", folder))
        }
        let zip = try await Engine().run(.tool(.zip), on: files).outputs[0]
        let out = dir.appendingPathComponent("unzipped")
        try await Archives.extract(zip, into: out)
        let contents = try FileManager.default.contentsOfDirectory(at: out, includingPropertiesForKeys: nil).map { try String(contentsOf: $0, encoding: .utf8) }
        XCTAssertEqual(Set(contents), ["one", "two"])
    }

    // MARK: Data, subtitles, Markdown

    func testYAMLKeepsNestingAndQuotes() async throws {
        let source = try write("d.json", #"[{"name":"yes","tags":["a"],"n":{"x":1}},{"name":"Ana: B","tags":[],"n":null}]"#)
        let yaml = try await convert(source, .yaml)
        XCTAssertEqual(yaml, """
        - "n":
            x: 1
          name: "yes"
          tags:
            - a
        - "n": null
          name: "Ana: B"
          tags: []

        """)
    }

    func testJSONLinesRoundTrip() async throws {
        let source = try write("d.json", #"[{"a":1},{"a":{"b":[2]}}]"#)
        let lines = try await convert(source, .jsonl)
        XCTAssertEqual(lines, "{\"a\":1}\n{\"a\":{\"b\":[2]}}\n")
        let back = try await convert(try write("e.jsonl", lines), .json)
        let object = try JSONSerialization.jsonObject(with: Data(back.utf8)) as? [[String: Any]]
        XCTAssertEqual(object?.count, 2)
    }

    func testMarkdownTableEscapesPipes() async throws {
        let md = try await convert(try write("t.csv", "name,qty\na|b,2\n"), .md)
        XCTAssertEqual(md, "| name | qty |\n| --- | --- |\n| a\\|b | 2 |\n")
    }

    func testContacts() async throws {
        let card = "BEGIN:VCARD\r\nN:Pérez;Ana;;;\r\nTEL:1\r\nTEL:2\r\nitem1.EMAIL:a@example.com\r\nNOTE:one\r\n  two\\, three\r\nEND:VCARD\r\n"
        let csv = try await convert(try write("c.vcf", card), .csv)
        XCTAssertTrue(csv.contains("Ana Pérez,,,\"1, 2\",a@example.com"), csv)
        XCTAssertTrue(csv.contains("\"one two, three\""), csv)
    }

    func testASSSubtitles() async throws {
        let ass = "[Events]\nFormat: Layer, Start, End, Style, Text\nDialogue: 0,0:00:01.50,0:00:03.25,D,{\\i1}Hi{\\i0}, you\\Nthere\n"
        let srt = try await convert(try write("s.ass", ass), .srt)
        XCTAssertEqual(srt, "1\n00:00:01,500 --> 00:00:03,250\nHi, you\nthere\n")
    }

    func testMarkdownFromStyledText() async throws {
        let source = try write("m.md", "# Title\n\nHello **bold** and *it*.\n\n- one\n- two\n")
        let rtf = try await Engine().run(.convert(.rtf), on: [source]).outputs[0]
        let md = try await convert(rtf, .md)
        XCTAssertEqual(md, "# Title\n\nHello **bold** and *it*.\n\n- one\n- two\n")
    }
}
