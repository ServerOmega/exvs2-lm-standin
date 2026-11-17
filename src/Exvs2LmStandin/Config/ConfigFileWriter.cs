using System.Text.Json;
using System.Text.RegularExpressions;

namespace Exvs2LmStandin.Config;

/// <summary>
/// Changes one key in standin.json text and keeps everything else (comments, order, spacing).
/// Works on the flat objects this app uses: the value may be a string, number, true/false/null,
/// or a flat array. A key that is not there yet is added before the closing brace.
/// </summary>
public static class ConfigFileWriter
{
    private static readonly Regex ValueAfterKey = new(
        "^(?<pre>\\s*)\"(?<key>[A-Za-z0-9_]+)\"\\s*:\\s*(?<val>\"(?:[^\"\\\\]|\\\\.)*\"|\\[[^\\]]*\\]|-?[0-9][0-9.eE+-]*|true|false|null)",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    /// <summary>JSON literal for a value (string, bool, number, list of strings, or null).</summary>
    public static string Literal(object? value) => value switch
    {
        null => "null",
        bool b => b ? "true" : "false",
        string s => JsonSerializer.Serialize(s),
        IEnumerable<string> list => "[" + string.Join(", ", list.Select(x => JsonSerializer.Serialize(x))) + "]",
        IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => JsonSerializer.Serialize(value),
    };

    /// <param name="text">Current file text, or null/empty when there is no file yet.</param>
    /// <param name="key">camelCase setting name, matched case-insensitively.</param>
    public static string SetValue(string? text, string key, object? value)
    {
        var lit = Literal(value);
        if (string.IsNullOrWhiteSpace(text)) return "{\n  \"" + key + "\": " + lit + "\n}\n";

        foreach (Match m in ValueAfterKey.Matches(text))
        {
            if (!string.Equals(m.Groups["key"].Value, key, StringComparison.OrdinalIgnoreCase)) continue;
            if (InsideComment(text, m.Index)) continue;
            var g = m.Groups["val"];
            return text[..g.Index] + lit + text[(g.Index + g.Length)..];
        }

        var close = text.LastIndexOf('}');
        if (close < 0) throw new ConfigException("standin.json: no closing } found; cannot add a setting");
        var head = text[..close];
        var masked = MaskComments(head);
        var lastCode = masked.TrimEnd().Length - 1;
        var needsComma = lastCode >= 0 && masked[lastCode] is not ('{' or ',');
        var withComma = needsComma ? head[..(lastCode + 1)] + "," + head[(lastCode + 1)..] : head;
        var endOfContent = withComma.TrimEnd().Length;
        return withComma[..endOfContent] + "\n  \"" + key + "\": " + lit + "\n" + text[close..];
    }

    private static bool InsideComment(string text, int index) => MaskComments(text[..(index + 1)])[index] == ' ' && text[index] != ' ';

    /// <summary>Same text with // and /* */ comments (outside strings) replaced by spaces, so indexes still line up.</summary>
    public static string MaskComments(string s)
    {
        var a = s.ToCharArray();
        var inStr = false;
        for (var i = 0; i < a.Length; i++)
        {
            var c = a[i];
            if (inStr) { if (c == '\\') i++; else if (c == '"') inStr = false; continue; }
            if (c == '"') { inStr = true; continue; }
            if (c == '/' && i + 1 < a.Length && a[i + 1] == '/') { while (i < a.Length && a[i] != '\n') a[i++] = ' '; continue; }
            if (c == '/' && i + 1 < a.Length && a[i + 1] == '*')
            {
                while (i < a.Length && !(a[i] == '*' && i + 1 < a.Length && a[i + 1] == '/')) { if (a[i] != '\n') a[i] = ' '; i++; }
                if (i < a.Length) { a[i] = ' '; if (i + 1 < a.Length) a[++i] = ' '; }
            }
        }
        return new string(a);
    }
}
