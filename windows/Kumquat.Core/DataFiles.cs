using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace KumquatCore;

/// <summary>Tables (CSV, TSV, XLSX), structured data (JSON, JSON Lines, YAML) and contacts (VCF), without Office.</summary>
public static partial class DataFiles
{
    static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static async Task Convert(string input, string output, OutputFormat format, string title, CancellationToken cancel)
    {
        try
        {
            var ext = FileKinds.Ext(input);
            // Straight from the parsed values, so nested data survives.
            var node = ext is "json" or "jsonl" or "ndjson" ? ReadJson(input) : null;
            var isJson = ext is "json" or "jsonl" or "ndjson";
            if (isJson && format is OutputFormat.json or OutputFormat.jsonl or OutputFormat.yaml && isJson) { WriteNode(node, output, format); return; }
            var table = ext switch
            {
                "csv" or "tsv" => ParseDelimited(Texts.Read(input), ext == "tsv" ? '\t' : null),
                "xlsx" => ReadXlsx(input),
                "vcf" => Contacts(Texts.Read(input)),
                _ => FromJson(node),
            };
            if (table.Count == 0) throw new KumquatException(Problem.BadData, "The table is empty.");
            switch (format)
            {
                case OutputFormat.csv: File.WriteAllText(output, Delimited(table, ','), new UTF8Encoding(true)); break; // Excel needs the mark to read accents.
                case OutputFormat.tsv: File.WriteAllText(output, Delimited(table, '\t')); break;
                case OutputFormat.md: File.WriteAllText(output, Markdown(table)); break;
                case OutputFormat.xlsx: WriteXlsx(table, output); break;
                case OutputFormat.json or OutputFormat.jsonl or OutputFormat.yaml: WriteNode(Objects(table), output, format); break;
                case OutputFormat.html or OutputFormat.pdf:
                    await RichDoc.WriteTable(table, output, format, title, cancel); break;
                default: throw new KumquatException(Problem.Unsupported, format.Label());
            }
        }
        catch (JsonException e) { throw new KumquatException(Problem.BadData, "This JSON is damaged: " + e.Message); }
        catch (Exception e) when (e is InvalidDataException or System.Xml.XmlException) { throw new KumquatException(Problem.Unreadable, input); }
    }

    static JsonNode? ReadJson(string path)
    {
        var text = Texts.Read(path);
        if (FileKinds.Ext(path) == "json") return JsonNode.Parse(text, documentOptions: new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        return new JsonArray(text.Split('\n').Where(l => l.Trim().Length > 0).Select(l => JsonNode.Parse(l)).ToArray());
    }

    static void WriteNode(JsonNode? node, string output, OutputFormat format) => File.WriteAllText(output, format switch
    {
        OutputFormat.json => (node?.ToJsonString(Pretty) ?? "null") + "\n",
        OutputFormat.jsonl => string.Concat((node is JsonArray a ? a.ToList() : [node]).Select(n => (n?.ToJsonString(Compact) ?? "null") + "\n")),
        _ => string.Join("\n", Yaml(node)) + "\n",
    });

    // MARK: Tables

    /// <summary>RFC 4180: quoted fields, doubled quotes, newlines inside quotes. Without a separator, the first line decides between , and ;</summary>
    internal static List<List<string>> ParseDelimited(string text, char? given = null)
    {
        var first = text.Split('\n')[0];
        var separator = given ?? (first.Count(c => c == ';') > first.Count(c => c == ',') ? ';' : ',');
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        void EndRow()
        {
            row.Add(field.ToString()); field.Clear();
            if (row.Count > 1 || row[0].Length > 0) rows.Add(row);
            row = [];
        }
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c != '"') field.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"' && field.Length == 0) quoted = true;
            else if (c == separator) { row.Add(field.ToString()); field.Clear(); }
            else if (c == '\n') EndRow();
            else if (c != '\r') field.Append(c);
        }
        if (field.Length > 0 || row.Count > 0) EndRow();
        return rows;
    }

    internal static string Delimited(List<List<string>> table, char separator) => string.Concat(table.Select(row =>
        string.Join(separator, row.Select(f => f.Contains(separator) || f.AsSpan().IndexOfAny("\"\r\n") >= 0 ? $"\"{f.Replace("\"", "\"\"")}\"" : f)) + "\r\n"));

    internal static string Markdown(List<List<string>> table)
    {
        var width = table.Max(r => r.Count);
        string Line(List<string> row) => "| " + string.Join(" | ", Enumerable.Range(0, width).Select(i => i < row.Count ? row[i].Replace("|", "\\|").ReplaceLineEndings("<br>") : "")) + " |\n";
        return Line(table[0]) + "|" + string.Concat(Enumerable.Repeat(" --- |", width)) + "\n" + string.Concat(table.Skip(1).Select(Line));
    }

    static string Cell(JsonNode? n) => n switch
    {
        null => "",
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        _ => n.ToJsonString(Compact),
    };

    /// <summary>A list of objects becomes rows with a header of all keys; a list of lists stays as it is.</summary>
    static List<List<string>> FromJson(JsonNode? node)
    {
        if (node is JsonObject single)
        {
            if (single.Count == 1 && single.First().Value is JsonArray inner) node = inner;
            else return [["key", "value"], .. single.Select(p => new List<string> { p.Key, Cell(p.Value) })];
        }
        if (node is not JsonArray items) throw new KumquatException(Problem.BadData, "This JSON isn't a list of rows.");
        if (items.Count > 0 && items.All(i => i is JsonArray)) return items.Select(i => i!.AsArray().Select(Cell).ToList()).ToList();
        var keys = items.OfType<JsonObject>().SelectMany(o => o.Select(p => p.Key)).Distinct().ToList();
        if (keys.Count == 0) return items.Select(i => new List<string> { Cell(i) }).ToList();
        return [keys, .. items.Select(i => keys.Select(k => i is JsonObject o ? Cell(o[k]) : "").ToList())];
    }

    static JsonArray Objects(List<List<string>> table) => new(table.Skip(1).Select(row =>
    {
        var o = new JsonObject();
        for (var i = 0; i < table[0].Count; i++) o[table[0][i].Length == 0 ? $"column{i + 1}" : table[0][i]] = Typed(i < row.Count ? row[i] : "");
        return (JsonNode?)o;
    }).ToArray());

    /// <summary>Numbers and booleans become real values; "007" stays text.</summary>
    static JsonNode Typed(string s)
    {
        if (s is "true" or "false") return s == "true";
        if (long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var i) && i.ToString(CultureInfo.InvariantCulture) == s) return i;
        if (Decimal().IsMatch(s) && double.TryParse(s, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d)) return d;
        return s;
    }

    [GeneratedRegex(@"^-?(0|[1-9]\d*)\.\d+$")] private static partial Regex Decimal();
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_./ -]*(?<! )$")] private static partial Regex PlainYaml();
    [GeneratedRegex(@"\n[ \t]")] private static partial Regex Folded();

    // MARK: YAML

    internal static List<string> Yaml(JsonNode? value)
    {
        switch (value)
        {
            case JsonArray { Count: 0 }: return ["[]"];
            case JsonObject { Count: 0 }: return ["{}"];
            case JsonArray list: return list.SelectMany(item => Yaml(item).Select((l, i) => (i == 0 ? "- " : "  ") + l)).ToList();
            case JsonObject o:
                return o.SelectMany(p =>
                {
                    var child = Yaml(p.Value);
                    return p.Value is JsonArray { Count: > 0 } or JsonObject { Count: > 0 } ? child.Select(l => "  " + l).Prepend(YamlText(p.Key) + ":") : [$"{YamlText(p.Key)}: {child[0]}"];
                }).ToList();
            case JsonValue v when v.GetValueKind() == JsonValueKind.String: return [YamlText(v.GetValue<string>())];
            default: return [value?.ToJsonString() ?? "null"];
        }
    }

    /// <summary>Plain when that is unambiguous, otherwise double-quoted (JSON strings are valid YAML).</summary>
    static string YamlText(string s) =>
        PlainYaml().IsMatch(s) && s.ToLowerInvariant() is not ("true" or "false" or "null" or "yes" or "no" or "on" or "off" or "y" or "n") ? s : JsonSerializer.Serialize(s, Compact);

    // MARK: Contacts

    /// <summary>vCards become one row per contact. Repeated fields (two phones) share a cell.</summary>
    internal static List<List<string>> Contacts(string source)
    {
        (string Field, string Title)[] columns = [("FN", "Name"), ("ORG", "Organization"), ("TITLE", "Title"), ("TEL", "Phone"), ("EMAIL", "Email"), ("ADR", "Address"), ("BDAY", "Birthday"), ("URL", "Website"), ("NOTE", "Note")];
        // Long lines are folded: the next one starts with a space.
        var lines = Folded().Replace(source.ReplaceLineEndings("\n"), "").Split('\n');
        var rows = new List<List<string>> { columns.Select(c => c.Title).ToList() };
        var card = new Dictionary<string, List<string>>();
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            // Quoted-printable values (old Android exports) continue after a trailing "=".
            var qp = line.Contains("QUOTED-PRINTABLE", StringComparison.OrdinalIgnoreCase);
            while (qp && line.EndsWith('=') && i + 1 < lines.Length) line = line[..^1] + lines[++i];
            var colon = line.IndexOf(':');
            if (colon < 0) continue;
            var name = line[..colon].Split(';')[0].Split('.')[^1].ToUpperInvariant();
            var value = line[(colon + 1)..];
            if (qp) value = Uri.UnescapeDataString(value.Replace("%", "%25").Replace('=', '%'));
            if (name == "BEGIN") { card = []; continue; }
            if (name == "END")
            {
                if (!card.ContainsKey("FN") && card.TryGetValue("N", out var n)) card["FN"] = [string.Join(" ", n[0].Split(' ', StringSplitOptions.RemoveEmptyEntries).Reverse())];
                if (card.Count > 0) rows.Add(columns.Select(c => card.TryGetValue(c.Field, out var v) ? string.Join(", ", v) : "").ToList());
                continue;
            }
            // ";" separates parts; "\," and "\n" are escapes.
            var clean = string.Join(" ", value.Replace("\\;", "\u0001").Split(';').Where(p => p.Length > 0)).Replace('\u0001', ';').Replace("\\,", ",").Replace("\\n", "\n").Replace("\\N", "\n").Trim();
            if (clean.Length == 0) continue;
            if (!card.TryGetValue(name, out var values)) card[name] = values = [];
            values.Add(clean);
        }
        return rows.Count == 1 ? throw new KumquatException(Problem.BadData, "No contacts were found.") : rows;
    }

    // MARK: XLSX

    /// <summary>Reads the first worksheet of an Excel file.</summary>
    internal static List<List<string>> ReadXlsx(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        XDocument? Load(string name)
        {
            if (zip.GetEntry(name) is not { } entry) return null;
            using var stream = entry.Open();
            return XDocument.Load(stream);
        }
        // Phonetic guides (rPh) in Japanese files aren't part of the text.
        static string Text(XElement e) => string.Concat(e.Descendants(S + "t").Where(t => !t.Ancestors(S + "rPh").Any()).Select(t => t.Value));
        var shared = Load("xl/sharedStrings.xml")?.Root!.Elements(S + "si").Select(Text).ToList() ?? [];
        var id = (string?)Load("xl/workbook.xml")?.Descendants(S + "sheet").FirstOrDefault()?.Attribute(R + "id");
        var target = (string?)Load("xl/_rels/workbook.xml.rels")?.Root!.Elements().FirstOrDefault(r => (string?)r.Attribute("Id") == id)?.Attribute("Target") ?? "worksheets/sheet1.xml";
        var sheet = Load(target.StartsWith('/') ? target[1..] : "xl/" + target) ?? throw new KumquatException(Problem.Unreadable, path);
        // Excel stores dates as numbers of days; only the cell's style says that it is a date.
        var styles = Load("xl/styles.xml")?.Root;
        var codes = styles?.Element(S + "numFmts")?.Elements(S + "numFmt").ToDictionary(f => (int)f.Attribute("numFmtId")!, f => (string?)f.Attribute("formatCode") ?? "") ?? [];
        var formats = styles?.Element(S + "cellXfs")?.Elements(S + "xf").Select(x => (int?)x.Attribute("numFmtId") is { } n ? codes.GetValueOrDefault(n) ?? BuiltInDate(n) : null).ToList() ?? [];
        var from1904 = (string?)Load("xl/workbook.xml")?.Descendants(S + "workbookPr").FirstOrDefault()?.Attribute("date1904") is "1" or "true";
        var cells = new SortedDictionary<int, SortedDictionary<int, string>>();
        int row = -1;
        foreach (var r in sheet.Descendants(S + "row"))
        {
            row = (int?)r.Attribute("r") - 1 ?? row + 1;
            var column = -1;
            foreach (var c in r.Elements(S + "c"))
            {
                column = (string?)c.Attribute("r") is { } name ? ColumnIndex(name) : column + 1;
                var value = c.Element(S + "v")?.Value ?? "";
                var text = (string?)c.Attribute("t") switch
                {
                    "s" => int.TryParse(value, out var i) && i < shared.Count ? shared[i] : "",
                    "inlineStr" => Text(c),
                    "b" => value == "1" ? "TRUE" : "FALSE",
                    null or "n" when (int?)c.Attribute("s") is { } style && style < formats.Count && formats[style] is { } format => DateText(value, format, from1904) ?? value,
                    _ => value,
                };
                if (text.Length == 0) continue;
                if (!cells.TryGetValue(row, out var line)) cells[row] = line = [];
                line[column] = text;
            }
        }
        if (cells.Count == 0) return [];
        var width = cells.Values.Max(l => l.Keys.Max()) + 1;
        return cells.Values.Select(l => Enumerable.Range(0, width).Select(i => l.GetValueOrDefault(i, "")).ToList()).ToList();
    }

    /// <summary>What Excel's own date styles look like; they have a number instead of a code.</summary>
    static string? BuiltInDate(int id) => id switch
    {
        >= 14 and <= 17 or >= 27 and <= 31 or 36 or >= 50 and <= 54 or 57 or 58 => "yyyy-mm-dd",
        >= 18 and <= 21 or >= 32 and <= 35 or 55 or 56 or >= 45 and <= 47 => "h:mm:ss",
        22 => "yyyy-mm-dd h:mm",
        _ => null,
    };

    /// <summary>A date as 2026-12-25, with the time if the style shows it; null when the style isn't for dates.</summary>
    internal static string? DateText(string value, string format, bool from1904)
    {
        // Quoted words, escaped characters, and colors or locales in brackets aren't date letters; [h] is.
        var code = Regex.Replace(format.Split(';')[0], "\"[^\"]*\"|\\\\.|_.|\\*.|\\[(?!h+\\]|m+\\]|s+\\])[^\\]]*\\]", "", RegexOptions.IgnoreCase).ToLowerInvariant();
        if (code.Contains("general")) return null;
        var time = code.Contains('h') || code.Contains('s');
        var day = code.Contains('y') || code.Contains('d') || code.Contains('m') && !time;
        if (!(time || day) || !double.TryParse(value, CultureInfo.InvariantCulture, out var days) || days is < 0 or > 2_950_000) return null;
        var span = TimeSpan.FromSeconds(Math.Round(days * 86400));
        if (!day) return $"{(int)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}";
        // Excel believes that 1900 was a leap year, so its first two months are one day off.
        var date = (from1904 ? new DateTime(1904, 1, 1) : new DateTime(1899, 12, days < 60 ? 31 : 30)) + span;
        return date.ToString(time ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    internal static void WriteXlsx(List<List<string>> table, string path)
    {
        const string head = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n";
        using var zip = new ZipArchive(File.Create(path), ZipArchiveMode.Create);
        void Put(string name, string content)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
            writer.Write(head + content);
        }
        Put("[Content_Types].xml", "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/><Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/></Types>");
        Put("_rels/.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
        Put("xl/workbook.xml", "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Sheet1\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
        Put("xl/_rels/workbook.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/><Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/></Relationships>");
        Put("xl/styles.xml", "<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><fonts count=\"2\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font><font><b/><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts><fills count=\"2\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill></fills><borders count=\"1\"><border/></borders><cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs><cellXfs count=\"2\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/><xf numFmtId=\"0\" fontId=\"1\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyFont=\"1\"/></cellXfs></styleSheet>");
        var rows = new StringBuilder();
        for (var r = 0; r < table.Count; r++)
        {
            rows.Append($"<row r=\"{r + 1}\">");
            for (var c = 0; c < table[r].Count; c++)
            {
                var value = table[r][c];
                if (value.Length == 0) continue;
                var at = $"r=\"{ColumnName(c)}{r + 1}\"{(r == 0 ? " s=\"1\"" : "")}";
                // Long numbers (cards, IDs) and leading zeros would be changed by Excel, so they stay text.
                var number = r > 0 && Typed(value) is JsonValue v && v.GetValueKind() == JsonValueKind.Number && value.Count(char.IsDigit) <= 15;
                rows.Append(number ? $"<c {at}><v>{value}</v></c>" : $"<c {at} t=\"inlineStr\"><is><t xml:space=\"preserve\">{RichDoc.Esc(value)}</t></is></c>");
            }
            rows.Append("</row>");
        }
        Put("xl/worksheets/sheet1.xml", $"<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetViews><sheetView workbookViewId=\"0\"><pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/></sheetView></sheetViews><sheetData>{rows}</sheetData></worksheet>");
    }

    internal static string ColumnName(int index)
    {
        var name = "";
        for (var n = index + 1; n > 0; n = (n - 1) / 26) name = (char)('A' + (n - 1) % 26) + name;
        return name;
    }

    internal static int ColumnIndex(string reference) => Math.Max(0, reference.TakeWhile(char.IsAsciiLetterUpper).Aggregate(0, (n, c) => n * 26 + c - 'A' + 1) - 1);
}

public static partial class RichDoc
{
    internal static Task WriteTable(List<List<string>> table, string path, OutputFormat format, string title, CancellationToken cancel)
    {
        var html = Page(ToHtml([new Block(BlockKind.Table, [], Rows: table)]), title, table.Max(r => r.Count) > 6);
        return format == OutputFormat.pdf ? HtmlPdf.Write(html, path, cancel) : File.WriteAllTextAsync(path, html, cancel);
    }
}
