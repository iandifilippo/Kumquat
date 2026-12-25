import AppKit

/// Text documents (TXT, Markdown, RTF, Word, HTML, ODT) via NSAttributedString.
public enum Documents {
    static let bodyFont = NSFont.systemFont(ofSize: 12)

    public static func read(_ url: URL) throws -> NSAttributedString {
        let ext = url.pathExtension.lowercased()
        if ["md", "markdown"].contains(ext) {
            guard let text = try? String(contentsOf: url, encoding: .utf8) else { throw KumquatError.unreadable(url) }
            return markdown(text)
        }
        if ["txt", "text", "csv", "json", "log", "xml", "yaml", "yml"].contains(ext) {
            guard let text = (try? String(contentsOf: url, encoding: .utf8)) ?? (try? String(contentsOf: url, encoding: .isoLatin1)) else {
                throw KumquatError.unreadable(url)
            }
            let font = ext == "txt" || ext == "text" ? bodyFont : NSFont.monospacedSystemFont(ofSize: 11, weight: .regular)
            return NSAttributedString(string: text, attributes: [.font: font, .foregroundColor: NSColor.black])
        }
        var options: [NSAttributedString.DocumentReadingOptionKey: Any] = [:]
        // Pages that don't say their encoding are nearly always UTF-8, but would be read as Latin-1.
        if ["html", "htm"].contains(ext), let data = try? Data(contentsOf: url), let page = String(data: data, encoding: .utf8),
           !page.prefix(2048).lowercased().contains("charset") {
            options[.characterEncoding] = String.Encoding.utf8.rawValue
        }
        guard let doc = try? NSAttributedString(url: url, options: options, documentAttributes: nil) else {
            throw KumquatError.unreadable(url)
        }
        return doc
    }

    @MainActor
    public static func write(_ text: NSAttributedString, to url: URL, format: OutputFormat) throws {
        let range = NSRange(location: 0, length: text.length)
        let data: Data
        switch format {
        case .txt:
            data = Data(text.string.utf8)
        case .md:
            data = Data(MarkdownWriter.string(from: text).utf8)
        case .rtf:
            guard let d = text.rtf(from: range, documentAttributes: [:]) else { throw KumquatError.writeFailed(url) }
            data = d
        case .docx:
            data = try text.data(from: range, documentAttributes: [.documentType: NSAttributedString.DocumentType.officeOpenXML])
        case .odt:
            data = try text.data(from: range, documentAttributes: [.documentType: NSAttributedString.DocumentType.openDocument])
        case .html:
            data = try text.data(from: range, documentAttributes: [.documentType: NSAttributedString.DocumentType.html])
        case .pdf:
            try writePDF(text, to: url)
            return
        default:
            throw KumquatError.unsupported(format.label)
        }
        try data.write(to: url)
    }

    /// Lays text out on real pages, US Letter or A4 depending on the region, with 1-inch margins.
    @MainActor
    public static func writePDF(_ text: NSAttributedString, to url: URL, landscape: Bool = false) throws {
        var paper = Locale.current.measurementSystem == .us ? CGSize(width: 612, height: 792) : CGSize(width: 595, height: 842)
        if landscape { paper = CGSize(width: paper.height, height: paper.width) }
        let margin: CGFloat = 72
        let room = CGSize(width: paper.width - margin * 2, height: paper.height - margin * 2)
        guard let context = CGContext(url as CFURL, mediaBox: nil, nil) else { throw KumquatError.writeFailed(url) }

        let storage = NSTextStorage(attributedString: fittingPictures(in: text, to: room))
        let layout = NSLayoutManager()
        storage.addLayoutManager(layout)
        var next = 0
        repeat {
            func container(height: CGFloat) -> NSTextContainer {
                let c = NSTextContainer(size: CGSize(width: room.width, height: height))
                c.lineFragmentPadding = 0
                layout.addTextContainer(c)
                return c
            }
            var glyphs = layout.glyphRange(for: container(height: room.height))
            if glyphs.length == 0, next < layout.numberOfGlyphs {
                // One line taller than the page: give it the room it asks for instead of trying forever.
                layout.removeTextContainer(at: layout.textContainers.count - 1)
                glyphs = layout.glyphRange(for: container(height: 100_000))
            }
            var box = CGRect(origin: .zero, size: paper)
            context.beginPage(mediaBox: &box)
            context.saveGState()
            context.translateBy(x: 0, y: paper.height)
            context.scaleBy(x: 1, y: -1)
            NSGraphicsContext.saveGraphicsState()
            NSGraphicsContext.current = NSGraphicsContext(cgContext: context, flipped: true)
            // Always black on white, also while the Mac is in Dark Mode.
            NSAppearance(named: .aqua)?.performAsCurrentDrawingAppearance {
                let corner = NSPoint(x: margin, y: margin)
                layout.drawBackground(forGlyphRange: glyphs, at: corner)
                layout.drawGlyphs(forGlyphRange: glyphs, at: corner)
            }
            NSGraphicsContext.restoreGraphicsState()
            context.restoreGState()
            let page = layout.textContainers[layout.textContainers.count - 1]
            storage.enumerateAttribute(.link, in: layout.characterRange(forGlyphRange: glyphs, actualGlyphRange: nil)) { value, range, _ in
                guard let target = value as? URL ?? (value as? String).flatMap(URL.init(string:)) else { return }
                let words = layout.glyphRange(forCharacterRange: range, actualCharacterRange: nil)
                layout.enumerateEnclosingRects(forGlyphRange: words, withinSelectedGlyphRange: NSRange(location: NSNotFound, length: 0), in: page) { rect, _ in
                    context.setURL(target as CFURL, for: CGRect(x: rect.minX + margin, y: paper.height - margin - rect.maxY, width: rect.width, height: rect.height))
                }
            }
            context.endPage()
            guard glyphs.length > 0 else { break }
            next = NSMaxRange(glyphs)
        } while next < layout.numberOfGlyphs
        context.closePDF()
        guard FileManager.default.fileExists(atPath: url.path) else { throw KumquatError.writeFailed(url) }
    }

    /// Pictures wider or taller than the page are shrunk to fit on it.
    private static func fittingPictures(in text: NSAttributedString, to room: CGSize) -> NSAttributedString {
        let result = NSMutableAttributedString(attributedString: text)
        text.enumerateAttribute(.attachment, in: NSRange(location: 0, length: text.length)) { value, _, _ in
            guard let picture = value as? NSTextAttachment else { return }
            var size = picture.bounds.size
            if size == .zero { size = picture.attachmentCell?.cellSize() ?? picture.image?.size ?? .zero }
            // A little less than the page, because the line it sits on needs room too.
            let scale = min(room.width / max(size.width, 1), (room.height - 20) / max(size.height, 1))
            guard scale < 1 else { return }
            if picture.image == nil { picture.image = picture.fileWrapper?.regularFileContents.flatMap(NSImage.init(data:)) }
            guard picture.image != nil else { return }
            picture.attachmentCell = nil
            picture.bounds = CGRect(x: 0, y: 0, width: size.width * scale, height: size.height * scale)
        }
        return result
    }

    /// A small Markdown renderer: headings, bullets, quotes, code blocks and inline styles.
    public static func markdown(_ source: String) -> NSAttributedString {
        let out = NSMutableAttributedString()
        var inCode = false
        let body: [NSAttributedString.Key: Any] = [.font: bodyFont, .foregroundColor: NSColor.black]
        for rawLine in source.components(separatedBy: .newlines) {
            var line = rawLine
            if line.trimmingCharacters(in: .whitespaces).hasPrefix("```") { inCode.toggle(); continue }
            if inCode {
                out.append(NSAttributedString(string: line + "\n", attributes: [.font: NSFont.monospacedSystemFont(ofSize: 11, weight: .regular), .foregroundColor: NSColor.darkGray]))
                continue
            }
            var attrs = body
            var level = 0
            while line.hasPrefix("#") { level += 1; line.removeFirst() }
            if level > 0 {
                line = line.trimmingCharacters(in: .whitespaces)
                let size: CGFloat = [26, 21, 17, 15, 13, 12][min(level, 6) - 1]
                attrs[.font] = NSFont.systemFont(ofSize: size, weight: .bold)
                let para = NSMutableParagraphStyle()
                para.paragraphSpacingBefore = 8
                para.paragraphSpacing = 4
                attrs[.paragraphStyle] = para
            } else if let match = line.range(of: #"^\s*[-*+]\s+"#, options: .regularExpression) {
                line = "•  " + line[match.upperBound...]
            } else if line.hasPrefix(">") {
                line = String(line.dropFirst()).trimmingCharacters(in: .whitespaces)
                attrs[.foregroundColor] = NSColor.gray
            }
            let inline = (try? AttributedString(markdown: line, options: .init(interpretedSyntax: .inlineOnlyPreservingWhitespace)))
                .map { NSMutableAttributedString(attributedString: NSAttributedString($0)) } ?? NSMutableAttributedString(string: line)
            let full = NSRange(location: 0, length: inline.length)
            inline.addAttributes(attrs, range: full)
            // Bring back bold/italic/code from the inline Markdown pass.
            inline.enumerateAttribute(.inlinePresentationIntent, in: full) { value, range, _ in
                guard let raw = value as? UInt else { return }
                let intent = InlinePresentationIntent(rawValue: raw)
                let base = (attrs[.font] as? NSFont) ?? bodyFont
                var traits: NSFontDescriptor.SymbolicTraits = []
                if intent.contains(.stronglyEmphasized) { traits.insert(.bold) }
                if intent.contains(.emphasized) { traits.insert(.italic) }
                if intent.contains(.code) {
                    inline.addAttribute(.font, value: NSFont.monospacedSystemFont(ofSize: base.pointSize - 1, weight: .regular), range: range)
                } else if !traits.isEmpty {
                    let desc = base.fontDescriptor.withSymbolicTraits(traits)
                    inline.addAttribute(.font, value: NSFont(descriptor: desc, size: base.pointSize) ?? base, range: range)
                }
            }
            out.append(inline)
            out.append(NSAttributedString(string: "\n", attributes: attrs))
        }
        return out
    }
}
