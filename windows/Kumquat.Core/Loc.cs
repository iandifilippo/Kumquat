using System.Globalization;
using System.Text;
using System.Text.Json;

namespace KumquatCore;

/// <summary>
/// Looks up translations. English text is the key, shared with the Mac app:
/// scripts/export-translations.py turns its tables into the JSON files embedded here.
/// </summary>
public static class Loc
{
    public static readonly (string Code, string Name)[] Languages =
    [
        ("en", "English"), ("es", "Español"), ("pt", "Português (Brasil)"), ("fr", "Français"), ("de", "Deutsch"), ("it", "Italiano"),
        ("nl", "Nederlands"), ("pl", "Polski"), ("tr", "Türkçe"), ("uk", "Українська"), ("ru", "Русский"), ("id", "Bahasa Indonesia"),
        ("vi", "Tiếng Việt"), ("ja", "日本語"), ("ko", "한국어"), ("zh-Hans", "简体中文"), ("zh-Hant", "繁體中文"),
    ];

    static Dictionary<string, string> table = [];
    static string? loaded;

    /// <summary>A code from <see cref="Languages"/>, or "system".</summary>
    public static void Use(string code)
    {
        var resolved = Resolve(code, CultureInfo.CurrentUICulture.Name);
        if (resolved == loaded) return;
        loaded = resolved;
        table = Table(resolved);
    }

    internal static Dictionary<string, string> Table(string code)
    {
        using var stream = typeof(Loc).Assembly.GetManifestResourceStream($"i18n.{code}.json");
        return stream == null ? [] : JsonSerializer.Deserialize<Dictionary<string, string>>(stream) ?? [];
    }

    internal static string Resolve(string code, string culture)
    {
        if (code != "system") return code;
        if (culture.StartsWith("zh")) return new[] { "Hant", "TW", "HK", "MO" }.Any(culture.Contains) ? "zh-Hant" : "zh-Hans";
        var two = culture.Split('-')[0];
        return Languages.Any(l => l.Code == two) ? two : "en";
    }

    public static string L(string english) => table.GetValueOrDefault(english, english);

    /// <summary>Fills %@ and %d in order, like the Mac app's String(format:).</summary>
    public static string L(string english, params object[] args)
    {
        var text = L(english);
        var result = new StringBuilder();
        var next = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '%' || i + 1 == text.Length) { result.Append(text[i]); continue; }
            i++;
            if (text[i] is '@' or 'd' && next < args.Length) result.Append(args[next++]);
            else if (text[i] == '%') result.Append('%');
            else result.Append('%').Append(text[i]);
        }
        return result.ToString();
    }

    public static string Bytes(long bytes)
    {
        double value = bytes;
        string[] units = ["B", "KB", "MB", "GB"];
        var u = 0;
        while (value >= 1000 && u < units.Length - 1) { value /= 1000; u++; }
        return value.ToString(u == 0 || value >= 100 ? "0" : "0.#", CultureInfo.CurrentCulture) + " " + units[u];
    }

    /// <summary>"2.4 MB → 610 KB · 75% smaller"</summary>
    public static string Change(long from, long to)
    {
        if (from <= 0 || to <= 0) return Bytes(to);
        var text = $"{Bytes(from)} → {Bytes(to)}";
        var pct = (int)((1 - (double)to / from) * 100);
        return pct >= 1 ? $"{text} · {L("%d%% smaller", pct)}" : pct <= -1 ? $"{text} · {L("%d%% larger", -pct)}" : text;
    }
}
