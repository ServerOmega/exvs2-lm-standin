using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Exvs2LmStandin.Replays;

/// <summary>
/// [2026-11-24] Finds the replay inside the JSON a cab sends with ULG 26. Seen on a real cab (stand-in log
/// 2026-11-24 12:21-12:30 PT: bodies passed the size/CRC/zlib checks but had no <c>.data.m_BattleInfo.*</c>) and in
/// the game's serializer: the record sent is <c>{m_DataType, m_Category, m_IsNeedUpload, m_IsForceUpload,
/// m_FileData}</c> where <c>m_FileData</c> is the replay itself (same fields as a replay_store file:
/// <c>m_SaveTimeUTC</c>, <c>m_GameVersion</c>, <c>m_BattleInfo</c>, ...). The official LM saves just the replay, rooted
/// at <c>.data.</c>.
/// </summary>
public sealed record ReplayPayload(int FormatVersion, Dictionary<string, JsonElement> Data, bool Wrapped, string RecordText)
{
    public const string Root = ".data.";
    private const string Battle = "m_BattleInfo.";
    private static readonly string[] RecordFields = { "m_DataType", "m_Category", "m_IsNeedUpload", "m_IsForceUpload" };

    /// <summary>The replay's fields keyed without the <c>.data.</c> root, or null when there is no battle info.</summary>
    public static ReplayPayload? Parse(byte[] json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
        if (!doc.RootElement.TryGetProperty("storage", out var st) || st.ValueKind != JsonValueKind.Object) throw new Svd1Exception("replay has no storage");
        var fv = doc.RootElement.TryGetProperty("format_version", out var f) && f.TryGetInt32(out var fi) ? fi : 1;
        var keys = st.EnumerateObject().Select(p => p.Name).ToList();

        // Prefix in front of "m_BattleInfo.": ".data." for a bare replay, ".data.m_FileData." for the cab's record.
        string? prefix = null;
        if (keys.Any(k => k.StartsWith(Root + Battle, StringComparison.Ordinal))) prefix = Root;
        else
        {
            foreach (var k in keys)
            {
                var i = k.IndexOf("m_FileData." + Battle, StringComparison.Ordinal);
                if (i >= 0 && k.StartsWith(".", StringComparison.Ordinal)) { prefix = k[..(i + "m_FileData.".Length)]; break; }
            }
        }
        if (prefix is null) return null;

        var data = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var p in st.EnumerateObject())
            if (p.Name.StartsWith(prefix, StringComparison.Ordinal) && p.Name.Length > prefix.Length) data[p.Name[prefix.Length..]] = p.Value.Clone();
        if (!data.Keys.Any(k => k.StartsWith(Battle, StringComparison.Ordinal))) return null;

        var wrapped = prefix != Root;
        var record = new StringBuilder();
        if (wrapped)
        {
            var recordRoot = prefix[..^"m_FileData.".Length];
            foreach (var name in RecordFields)
                if (st.TryGetProperty(recordRoot + name, out var e) && e.ValueKind == JsonValueKind.Object && e.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Number)
                    record.Append(record.Length == 0 ? ": " : ", ").Append(name.AsSpan(2)).Append(' ').Append(v.GetRawText());
        }
        return new ReplayPayload(fv, data, wrapped, record.ToString());
    }

    /// <summary>A replay file's JSON for these fields, rooted at <c>.data.</c> (the game's layout: 2-space indent, LF).</summary>
    public static byte[] SerializeReplay(int formatVersion, IReadOnlyDictionary<string, JsonElement> data)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteNumber("format_version", formatVersion);
            w.WriteStartObject("storage");
            foreach (var (k, v) in data) { w.WritePropertyName(Root + k); v.WriteTo(w); }
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(ms.ToArray()).Replace("\r\n", "\n"));
    }

    /// <summary>Distinct key shapes (names only, array indices folded, no values), for the log when a body isn't
    /// recognised.</summary>
    public static string KeySummary(byte[] json, int max = 8)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            if (!doc.RootElement.TryGetProperty("storage", out var st) || st.ValueKind != JsonValueKind.Object) return "(no storage)";
            var shapes = st.EnumerateObject()
                .Select(p => System.Text.RegularExpressions.Regex.Replace(p.Name, @"\[\d+\]", "[]"))
                .Select(k => string.Join('.', k.Split('.').Take(4)))
                .Distinct().Take(max + 1).ToList();
            var s = string.Join(", ", shapes.Take(max));
            return shapes.Count > max ? s + ", ..." : s.Length == 0 ? "(none)" : s;
        }
        catch (JsonException) { return "(not JSON)"; }
    }
}
