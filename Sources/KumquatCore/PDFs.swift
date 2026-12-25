import AppKit
import ImageIO
import PDFKit

public enum PDFs {
    public static func open(_ url: URL) throws -> PDFDocument {
        guard let doc = PDFDocument(url: url) else { throw KumquatError.unreadable(url) }
        // A locked PDF still reports its pages, but they would all come out blank.
        if doc.isLocked { throw KumquatError.locked(url) }
        return doc
    }

    /// Renders one page at the given DPI, upright and on white.
    public static func render(_ page: PDFPage, dpi: Double) -> CGImage? {
        let bounds = page.bounds(for: .mediaBox)
        let rotated = page.rotation % 180 != 0
        let scale = dpi / 72
        let size = NSSize(width: (rotated ? bounds.height : bounds.width) * scale,
                          height: (rotated ? bounds.width : bounds.height) * scale)
        let image = page.thumbnail(of: size, for: .mediaBox)
        guard let cg = image.cgImage(forProposedRect: nil, context: nil, hints: nil) else { return nil }
        return Images.flatten(cg)
    }

    /// The document's text layer; falls back to on-device OCR for scanned pages.
    public static func text(of doc: PDFDocument) throws -> String {
        var pages: [String] = []
        for i in 0..<doc.pageCount {
            guard let page = doc.page(at: i) else { continue }
            let layer = page.string?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
            if !layer.isEmpty {
                pages.append(layer)
            } else if let img = render(page, dpi: 200) {
                pages.append(try VisionTools.recognizeText(img))
            }
        }
        let text = pages.joined(separator: "\n\n")
        if text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty { throw KumquatError.noText }
        return text
    }

    public static func attributedText(of doc: PDFDocument) -> NSAttributedString {
        let result = NSMutableAttributedString()
        for i in 0..<doc.pageCount {
            guard let s = doc.page(at: i)?.attributedString else { continue }
            if result.length > 0 { result.append(NSAttributedString(string: "\n\u{0C}")) }
            result.append(s)
        }
        return result
    }

    public static func merge(_ urls: [URL], into output: URL) throws {
        let merged = PDFDocument()
        for url in urls {
            if FileKind.of(url) == .image {
                for i in 0..<Images.pageCount(url) {
                    let (img, _) = try Images.load(url, page: i)
                    if let page = PDFPage(image: NSImage(cgImage: img, size: NSSize(width: img.width, height: img.height))) {
                        merged.insert(page, at: merged.pageCount)
                    }
                }
                continue
            }
            let doc = try open(url)
            for i in 0..<doc.pageCount {
                if let page = doc.page(at: i) { merged.insert(page, at: merged.pageCount) }
            }
        }
        guard merged.write(to: output) else { throw KumquatError.writeFailed(output) }
    }

    public static func compress(_ url: URL, to output: URL) throws {
        let doc = try open(url)
        let options: [PDFDocumentWriteOption: Any] = [
            .saveImagesAsJPEGOption: true,
            .optimizeImagesForScreenOption: true,
        ]
        guard doc.write(to: output, withOptions: options) else { throw KumquatError.writeFailed(output) }
        try Engine.keepOnlyIfSmaller(output, than: url)
    }

    /// Rebuilds every page as a JPEG picture. Much smaller for scans and photos,
    /// but the text can no longer be selected.
    public static func compressStrongly(_ url: URL, to output: URL, dpi: Double = 110, quality: Double = 0.55) throws {
        let doc = try open(url)
        let result = PDFDocument()
        for i in 0..<doc.pageCount {
            guard let page = doc.page(at: i), let image = render(page, dpi: dpi) else { continue }
            let data = NSMutableData()
            guard let dest = CGImageDestinationCreateWithData(data, "public.jpeg" as CFString, 1, nil) else { continue }
            CGImageDestinationAddImage(dest, image, [kCGImageDestinationLossyCompressionQuality: quality] as CFDictionary)
            CGImageDestinationFinalize(dest)
            guard let jpeg = NSImage(data: data as Data) else { continue }
            // Keep the page's physical size so it prints the same.
            jpeg.size = page.bounds(for: .mediaBox).size
            if page.rotation % 180 != 0 { jpeg.size = NSSize(width: jpeg.size.height, height: jpeg.size.width) }
            if let newPage = PDFPage(image: jpeg) { result.insert(newPage, at: result.pageCount) }
        }
        guard result.write(to: output) else { throw KumquatError.writeFailed(output) }
        try Engine.keepOnlyIfSmaller(output, than: url)
    }

    public static func protect(_ url: URL, password: String, to output: URL) throws {
        let doc = try open(url)
        let options: [PDFDocumentWriteOption: Any] = [
            .userPasswordOption: password,
            .ownerPasswordOption: password,
        ]
        guard doc.write(to: output, withOptions: options) else { throw KumquatError.writeFailed(output) }
    }

    /// Saves a copy that opens without a password.
    public static func unlock(_ url: URL, password: String, to output: URL) throws {
        guard let doc = PDFDocument(url: url) else { throw KumquatError.unreadable(url) }
        if doc.isLocked, !doc.unlock(withPassword: password) { throw KumquatError.wrongPassword }
        // Writing the same document would keep its encryption, so the pages move to a new one.
        try write(pages: Array(0..<doc.pageCount), of: doc, to: output)
    }

    /// Saves only the pages in `spec` ("1-3, 5"), in that order. Returns how many were kept.
    @discardableResult
    public static func keepPages(_ url: URL, spec: String, to output: URL) throws -> Int {
        let doc = try open(url)
        guard let pages = PageRange.parse(spec, count: doc.pageCount) else {
            throw KumquatError.badData("Pages should look like 1-3, 5 (this PDF has \(doc.pageCount)).")
        }
        try write(pages: pages, of: doc, to: output)
        return pages.count
    }

    private static func write(pages: [Int], of doc: PDFDocument, to output: URL) throws {
        let result = PDFDocument()
        for i in pages {
            // Copied, so a page can appear twice.
            if let page = doc.page(at: i)?.copy() as? PDFPage { result.insert(page, at: result.pageCount) }
        }
        guard result.pageCount > 0, result.write(to: output) else { throw KumquatError.writeFailed(output) }
    }

    /// Writes `text` diagonally across every page, light enough to read what is under it.
    public static func watermark(_ url: URL, text: String, to output: URL) throws {
        try stamp(url, to: output) { size, _, _ in
            func line(_ points: CGFloat) -> NSAttributedString {
                NSAttributedString(string: text, attributes: [
                    .font: NSFont.systemFont(ofSize: points, weight: .bold),
                    .foregroundColor: NSColor(white: 0.35, alpha: 0.18),
                ])
            }
            // As big as fits along the diagonal.
            let room = hypot(size.width, size.height) * 0.7
            let points = min(max(room / max(line(100).size().width, 1) * 100, 8), min(size.width, size.height) * 0.25)
            let words = line(points), box = words.size()
            let turn = NSAffineTransform()
            turn.translateX(by: size.width / 2, yBy: size.height / 2)
            turn.rotate(byRadians: atan2(size.height, size.width))
            turn.concat()
            words.draw(at: NSPoint(x: -box.width / 2, y: -box.height / 2))
        }
    }

    /// Writes "1 / 5" at the bottom of every page.
    public static func numberPages(_ url: URL, to output: URL) throws {
        try stamp(url, to: output) { size, number, count in
            let text = NSAttributedString(string: "\(number) / \(count)", attributes: [
                .font: NSFont.systemFont(ofSize: 10), .foregroundColor: NSColor(white: 0.35, alpha: 1),
            ])
            text.draw(at: NSPoint(x: (size.width - text.size().width) / 2, y: 18))
        }
    }

    /// Redraws every page as it is and lets `draw` add something on top. Text stays text.
    private static func stamp(_ url: URL, to output: URL, draw: (_ size: CGSize, _ number: Int, _ count: Int) -> Void) throws {
        let doc = try open(url)
        guard doc.pageCount > 0, let context = CGContext(output as CFURL, mediaBox: nil, nil) else { throw KumquatError.writeFailed(output) }
        for i in 0..<doc.pageCount {
            guard let page = doc.page(at: i) else { continue }
            let bounds = page.bounds(for: .cropBox)
            // Pages come out upright, so what is added reads the right way up.
            let size = page.rotation % 180 == 0 ? bounds.size : CGSize(width: bounds.height, height: bounds.width)
            var box = CGRect(origin: .zero, size: size)
            context.beginPage(mediaBox: &box)
            context.saveGState()
            page.draw(with: .cropBox, to: context)
            context.restoreGState()
            NSGraphicsContext.saveGraphicsState()
            NSGraphicsContext.current = NSGraphicsContext(cgContext: context, flipped: false)
            draw(size, i + 1, doc.pageCount)
            NSGraphicsContext.restoreGraphicsState()
            context.endPage()
        }
        context.closePDF()
        try keepLinks(from: doc, in: output)
    }

    /// Redrawing a page leaves its links behind; this puts the web links back.
    private static func keepLinks(from doc: PDFDocument, in output: URL) throws {
        guard let result = PDFDocument(url: output), result.pageCount == doc.pageCount else { throw KumquatError.writeFailed(output) }
        var found = false
        for i in 0..<doc.pageCount {
            guard let page = doc.page(at: i), let copy = result.page(at: i), page.rotation % 360 == 0 else { continue }
            let origin = page.bounds(for: .cropBox).origin
            for old in page.annotations where old.type == "Link" {
                guard let target = old.url else { continue }
                let link = PDFAnnotation(bounds: old.bounds.offsetBy(dx: -origin.x, dy: -origin.y), forType: .link, withProperties: nil)
                link.url = target
                copy.addAnnotation(link)
                found = true
            }
        }
        if found, !result.write(to: output) { throw KumquatError.writeFailed(output) }
    }

    public static func rotate(_ url: URL, to output: URL) throws {
        let doc = try open(url)
        for i in 0..<doc.pageCount { doc.page(at: i)?.rotation += 90 }
        guard doc.write(to: output) else { throw KumquatError.writeFailed(output) }
    }
}

/// Page lists as people write them: "1-3, 5, 8-" (open end), "-4" (open start) or "5-1" (backwards).
public enum PageRange {
    /// Zero-based page indexes, or nil when the text makes no sense or names a page that doesn't exist.
    public static func parse(_ spec: String, count: Int) -> [Int]? {
        var pages: [Int] = []
        for raw in spec.split(whereSeparator: { $0 == "," || $0 == ";" }) {
            let part = raw.trimmingCharacters(in: .whitespaces).replacingOccurrences(of: "–", with: "-")
            if part.isEmpty { continue }
            let ends = part.split(separator: "-", omittingEmptySubsequences: false).map { $0.trimmingCharacters(in: .whitespaces) }
            guard ends.count <= 2, ends.contains(where: { !$0.isEmpty }) else { return nil }
            func number(_ s: String, _ fallback: Int) -> Int? { s.isEmpty ? fallback : Int(s) }
            guard let from = number(ends[0], 1), let to = ends.count == 1 ? from : number(ends[1], count),
                  (1...max(count, 1)).contains(from), (1...max(count, 1)).contains(to) else { return nil }
            pages += from <= to ? (from...to).map { $0 - 1 } : (to...from).reversed().map { $0 - 1 }
        }
        return pages.isEmpty ? nil : pages
    }
}
