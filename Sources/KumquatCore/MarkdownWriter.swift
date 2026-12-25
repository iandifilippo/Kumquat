import AppKit

/// Turns styled text into Markdown: headings, bold, italic, code, links and lists.
enum MarkdownWriter {
    static func string(from text: NSAttributedString) -> String {
        let body = bodySize(text)
        let source = text.string as NSString
        var blocks: [(text: String, isList: Bool)] = []
        var location = 0
        while location < source.length {
            let range = source.paragraphRange(for: NSRange(location: location, length: 0))
            location = NSMaxRange(range)
            let paragraph = text.attributedSubstring(from: range)
            let plain = paragraph.string.trimmingCharacters(in: .whitespacesAndNewlines.union(.controlCharacters))
            if plain.isEmpty { continue }
            let level = headingLevel(paragraph, bodySize: body)
            var line = level > 0 ? plain : inline(paragraph)
            var isList = false
            if level > 0 {
                line = String(repeating: "#", count: level) + " " + line
            } else if let bullet = line.range(of: #"^[•◦▪‣⁃]\s*"#, options: .regularExpression) {
                line = "- " + line[bullet.upperBound...]
                isList = true
            } else if line.range(of: #"^\d+[.)]\s+"#, options: .regularExpression) != nil {
                isList = true
            }
            blocks.append((line, isList))
        }
        var out = ""
        for (i, block) in blocks.enumerated() {
            if i > 0 { out += block.isList && blocks[i - 1].isList ? "\n" : "\n\n" }
            out += block.text
        }
        return out + "\n"
    }

    /// The size most of the text uses; anything clearly bigger is a heading.
    private static func bodySize(_ text: NSAttributedString) -> CGFloat {
        var counts: [CGFloat: Int] = [:]
        text.enumerateAttribute(.font, in: NSRange(location: 0, length: text.length)) { value, range, _ in
            counts[(value as? NSFont)?.pointSize ?? 12, default: 0] += range.length
        }
        return counts.max { $0.value < $1.value }?.key ?? 12
    }

    private static func headingLevel(_ paragraph: NSAttributedString, bodySize: CGFloat) -> Int {
        let attributes = paragraph.attributes(at: 0, effectiveRange: nil)
        if let level = (attributes[.paragraphStyle] as? NSParagraphStyle)?.headerLevel, level > 0 { return min(level, 6) }
        guard let font = attributes[.font] as? NSFont, paragraph.length < 200 else { return 0 }
        switch font.pointSize / bodySize {
        case 1.9...: return 1
        case 1.5..<1.9: return 2
        case 1.2..<1.5: return 3
        default: return 0
        }
    }

    private static func inline(_ paragraph: NSAttributedString) -> String {
        var out = ""
        let trimmed = NSMutableAttributedString(attributedString: paragraph)
        while let c = trimmed.string.unicodeScalars.last, CharacterSet.whitespacesAndNewlines.union(.controlCharacters).contains(c) {
            trimmed.deleteCharacters(in: NSRange(location: trimmed.length - String(c).utf16.count, length: String(c).utf16.count))
        }
        trimmed.enumerateAttributes(in: NSRange(location: 0, length: trimmed.length)) { attributes, range, _ in
            let run = (trimmed.string as NSString).substring(with: range).replacingOccurrences(of: "\t", with: " ")
            // Markers must touch the words, not the spaces around them.
            let core = run.trimmingCharacters(in: .whitespaces)
            guard !core.isEmpty else { out += run; return }
            let lead = run.prefix { $0 == " " }, trail = run.reversed().prefix { $0 == " " }
            let traits = (attributes[.font] as? NSFont)?.fontDescriptor.symbolicTraits ?? []
            var word = core
            if traits.contains(.monoSpace) {
                word = "`\(word)`"
            } else {
                if traits.contains(.italic) { word = "*\(word)*" }
                if traits.contains(.bold) { word = "**\(word)**" }
            }
            if let link = attributes[.link] {
                word = "[\(word)](\((link as? URL)?.absoluteString ?? "\(link)"))"
            }
            out += lead + word + String(trail)
        }
        return out.trimmingCharacters(in: .whitespaces)
    }
}
