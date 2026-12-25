using System.Buffers.Binary;
using System.Text.RegularExpressions;
using PdfSharp.Fonts;

namespace KumquatCore;

/// <summary>Gives PDFsharp the fonts that come with Windows; on its own it only knows a few old ones.</summary>
public sealed class WindowsFonts : IFontResolver
{
    static readonly string Folder = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);

    /// <summary>A font that has the letters of this text.</summary>
    public static string For(string text) =>
        Regex.IsMatch(text, @"[\u1100-\u11FF\u3130-\u318F\uAC00-\uD7AF]") ? "Malgun Gothic"
        : Regex.IsMatch(text, @"[\u3040-\u30FF\uFF66-\uFF9F]") ? "Yu Gothic"
        : Regex.IsMatch(text, @"[\u2E80-\u9FFF\uF900-\uFAFF\uFF00-\uFF60]") ? "Microsoft YaHei"
        : "Segoe UI";

    public FontResolverInfo? ResolveTypeface(string family, bool bold, bool italic)
    {
        string[] files = (family, bold) switch
        {
            ("Malgun Gothic", true) => ["malgunbd.ttf", "malgun.ttf"],
            ("Malgun Gothic", false) => ["malgun.ttf"],
            ("Yu Gothic", true) => ["YuGothB.ttc", "YuGothM.ttc", "msgothic.ttc", "msyh.ttc"],
            ("Yu Gothic", false) => ["YuGothM.ttc", "msgothic.ttc", "msyh.ttc"],
            ("Microsoft YaHei", true) => ["msyhbd.ttc", "msyh.ttc", "simsun.ttc"],
            ("Microsoft YaHei", false) => ["msyh.ttc", "simsun.ttc"],
            (_, true) => ["segoeuib.ttf", "arialbd.ttf"],
            _ => ["segoeui.ttf", "arial.ttf"],
        };
        var file = files.Append("segoeui.ttf").Append("arial.ttf").FirstOrDefault(f => File.Exists(Path.Combine(Folder, f)));
        return file == null ? null : new FontResolverInfo(file);
    }

    public byte[]? GetFont(string file) => First(File.ReadAllBytes(Path.Combine(Folder, file)));

    /// <summary>The first font of a .ttc collection as a font of its own, which is all that PDFsharp reads.</summary>
    static byte[] First(byte[] data)
    {
        if (!data.AsSpan(0, 4).SequenceEqual("ttcf"u8)) return data;
        int Int(int at) => (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
        var start = Int(12);
        var count = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(start + 4));
        var header = data.AsSpan(start, 12 + count * 16).ToArray();
        using var font = new MemoryStream();
        font.Write(header);
        for (var i = 0; i < count; i++)
        {
            // Each entry is a tag, a checksum, where the table starts in the file, and its length.
            var entry = 12 + i * 16;
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(entry + 8), (uint)font.Length);
            font.Write(data, Int(start + entry + 8), Int(start + entry + 12));
            while (font.Length % 4 != 0) font.WriteByte(0);
        }
        font.Position = 0;
        font.Write(header);
        return font.ToArray();
    }
}
