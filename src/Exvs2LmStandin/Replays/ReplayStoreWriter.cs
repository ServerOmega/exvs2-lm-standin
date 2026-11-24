using System.Buffers.Binary;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Exvs2LmStandin.Replays;

/// <summary>What happened to one received replay.</summary>
public sealed record ReplaySaveResult(bool Saved, string? File, bool ListUpdated, string Message);

/// <summary>
/// Writes a replay a cab sent into a game folder's <c>29/replay_store</c>, the way the real LM does:
/// <c>YYYYMMDD_hhmmss_xxxxxxxx.bin</c> (UTC save time from the replay itself) and a new first entry in
/// <c>replay_list.json</c> (file name, save time, game version and battle info copied from the replay).
/// Safety: the .bin is the body the cab sent, unchanged, after every check the game makes; files are written to a temp
/// name and moved into place; an existing file is never overwritten (the 8-hex counter goes up instead); the old list
/// is copied to <see cref="BackupDir"/> first; a list that doesn't pass its own checks is left alone (the .bin is
/// still saved). Nothing is ever deleted. One writer at a time.
/// </summary>
public sealed class ReplayStoreWriter
{
    public const string RelativeDir = "29/replay_store", ListFile = "replay_list.json";
    /// <summary>Entries kept in the list (newest first). Older entries leave the list only; their files stay.</summary>
    public const int DefaultMaxListEntries = 300;
    public const long MaxListFileBytes = 32L << 20;
    private const string ListPrefix = ".list.m_FileList.";
    private const int FileNameBytes = 260;
    private static readonly object Gate = new();

    public string GameFolder { get; }
    public string? BackupDir { get; init; }
    public int MaxListEntries { get; init; } = DefaultMaxListEntries;
    public int BackupsKept { get; init; } = 20;
    public Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;

    public ReplayStoreWriter(string gameFolder) => GameFolder = gameFolder;

    public string StoreDir => Path.Combine(GameFolder, RelativeDir);

    /// <summary>Validates and saves one replay body. Throws <see cref="Svd1Exception"/> for a body the game would refuse.
    /// [2026-11-24] A cab doesn't send the bare replay: its body is a send record (<c>m_DataType</c>, <c>m_Category</c>,
    /// <c>m_IsNeedUpload</c>, <c>m_IsForceUpload</c>) with the replay nested under <c>m_FileData</c>
    /// (<c>.data.m_FileData.m_BattleInfo...</c>). The replay is taken out of it and saved re-rooted at <c>.data.</c>
    /// like the official LM's files; a body that already is a bare replay is saved unchanged.</summary>
    public ReplaySaveResult Save(byte[] body)
    {
        var json = Svd1.Json(body);
        var r = ReplayPayload.Parse(json);
        if (r is null)
        {
            var dumped = DumpRejected(body);
            throw new Svd1Exception("this isn't a replay (no battle info; keys: " + ReplayPayload.KeySummary(json) + ")" + (dumped is null ? "" : "; kept a copy as " + dumped));
        }
        var data = r.Data;
        if (r.Wrapped) body = Svd1.Body(ReplayPayload.SerializeReplay(r.FormatVersion, r.Data));
        var how = r.Wrapped ? $" (from the cab's send record{r.RecordText})" : "";

        var saved = SaveTime(data) ?? Now().ToUniversalTime();
        lock (Gate)
        {
            Directory.CreateDirectory(StoreDir);
            var file = Svd1.Wrap(body);
            string? name = null;
            for (uint n = 0; n < 4096; n++)
            {
                var candidate = $"{saved:yyyyMMdd_HHmmss}_{n:x8}.bin";
                var path = Path.Combine(StoreDir, candidate);
                if (File.Exists(path))
                {
                    if (SameBytes(path, file)) return new ReplaySaveResult(false, candidate, false, $"replay {candidate} is already saved");
                    continue;
                }
                WriteAtomic(path, file, overwrite: false);
                name = candidate;
                break;
            }
            if (name is null) throw new IOException("no free replay file name for that second");

            try
            {
                var listed = AddToList(name, saved, data, out var why);
                return new ReplaySaveResult(true, name, listed, listed ? $"replay saved as {name} and added to the replay list{how}" : $"replay saved as {name}{how}; replay list not changed ({why})");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new ReplaySaveResult(true, name, false, $"replay saved as {name}{how}; replay list not changed ({ex.Message})");
            }
        }
    }

    /// <summary>[2026-11-24] Where a body that isn't recognised as a replay is kept for a look later (null = not kept).
    /// At most <see cref="RejectsKept"/> files; after that nothing more is written (nothing is deleted).</summary>
    public string? RejectDir { get; init; }
    public int RejectsKept { get; init; } = 20;

    private string? DumpRejected(byte[] body)
    {
        if (string.IsNullOrWhiteSpace(RejectDir)) return null;
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(RejectDir);
                if (Directory.EnumerateFiles(RejectDir, "replay-*.svdbody").Count() >= RejectsKept) return null;
                var name = $"replay-{Now().ToUniversalTime():yyyyMMdd_HHmmss_fff}.svdbody";
                var path = Path.Combine(RejectDir, name);
                if (File.Exists(path)) return null;
                WriteAtomic(path, body, overwrite: false);
                return name;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>m_SaveTimeUTC as [low, high] u32 halves (or a plain number), when it's a sane date.</summary>
    private static DateTimeOffset? SaveTime(Dictionary<string, JsonElement> d)
    {
        if (!d.TryGetValue("m_SaveTimeUTC", out var e) || !e.TryGetProperty("value", out var v)) return null;
        ulong t = 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetUInt64(out var u)) t = u;
        else if (v.ValueKind == JsonValueKind.Array && v.GetArrayLength() == 2 && v[0].TryGetUInt32(out var lo) && v[1].TryGetUInt32(out var hi)) t = ((ulong)hi << 32) | lo;
        return t is > 946684800UL and < 4102444800UL ? DateTimeOffset.FromUnixTimeSeconds((long)t) : null; // 2000..2100
    }

    private static bool SameBytes(string path, byte[] bytes)
    {
        try
        {
            var fi = new FileInfo(path);
            if (fi.Length != bytes.Length) return false;
            return File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes);
        }
        catch (IOException) { return false; }
    }

    private static void WriteAtomic(string path, byte[] bytes, bool overwrite)
    {
        var tmp = path + ".standin-tmp";
        File.WriteAllBytes(tmp, bytes);
        try { File.Move(tmp, path, overwrite); }
        catch { try { File.Delete(tmp); } catch { } throw; }
    }

    private bool AddToList(string name, DateTimeOffset saved, Dictionary<string, JsonElement> data, out string? why)
    {
        why = null;
        var listPath = Path.Combine(StoreDir, ListFile);
        var old = new List<Dictionary<string, JsonElement>>();
        int formatVersion = 1;
        byte[]? oldBytes = null;
        if (File.Exists(listPath))
        {
            try
            {
                using (var fs = new FileStream(listPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length > MaxListFileBytes) { why = "the replay list is too large"; return false; }
                    oldBytes = new byte[fs.Length];
                    fs.ReadExactly(oldBytes);
                }
                using var doc = JsonDocument.Parse(Svd1.Json(Svd1.Unwrap(oldBytes)), new JsonDocumentOptions { MaxDepth = 16 });
                if (doc.RootElement.TryGetProperty("format_version", out var fv) && fv.TryGetInt32(out var fvi)) formatVersion = fvi;
                if (!doc.RootElement.TryGetProperty("storage", out var st) || st.ValueKind != JsonValueKind.Object) { why = "the replay list has no storage"; return false; }
                var count = 0;
                if (st.TryGetProperty(ListPrefix + "size", out var sz) && sz.TryGetProperty("value", out var szv) && szv.TryGetInt32(out var c)) count = c;
                if (count < 0 || count > 100_000) { why = "the replay list size is wrong"; return false; }
                for (var i = 0; i < count; i++) old.Add(new Dictionary<string, JsonElement>(StringComparer.Ordinal));
                foreach (var p in st.EnumerateObject())
                {
                    if (!p.Name.StartsWith(ListPrefix + "[", StringComparison.Ordinal)) continue;
                    var close = p.Name.IndexOf(']', ListPrefix.Length);
                    if (close < 0 || !int.TryParse(p.Name.AsSpan(ListPrefix.Length + 1, close - ListPrefix.Length - 1), out var idx) || idx < 0 || idx >= count) continue;
                    if (close + 2 > p.Name.Length || p.Name[close + 1] != '.') continue;
                    old[idx][p.Name[(close + 2)..]] = p.Value.Clone();
                }
            }
            catch (Exception ex) when (ex is Svd1Exception or JsonException or InvalidOperationException or FormatException)
            {
                why = "the existing replay list didn't pass its checks, so it was left alone: " + ex.Message;
                return false;
            }
        }

        var entry = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["m_FileName"] = Typed(7, Convert.ToBase64String(FixedText($"./{RelativeDir}/{name}", FileNameBytes))),
            ["m_SaveTimePosixUTC"] = U64Pair((ulong)saved.ToUnixTimeSeconds()),
        };
        foreach (var (k, v) in data)
            if (k.StartsWith("m_GameVersion.", StringComparison.Ordinal) || k.StartsWith("m_BattleInfo.", StringComparison.Ordinal)) entry[k] = v;
        if (data.TryGetValue("m_SaveTimeUTC", out var st0)) entry["m_SaveTimePosixUTC"] = st0;

        var entries = new List<Dictionary<string, JsonElement>> { entry };
        entries.AddRange(old.Take(Math.Max(0, MaxListEntries - 1)));

        var json = Serialize(formatVersion, entries);
        var file = Svd1.Wrap(Svd1.Body(json));
        if (oldBytes is not null) Backup(oldBytes);
        WriteAtomic(listPath, file, overwrite: true);
        return true;
    }

    private void Backup(byte[] oldList)
    {
        if (string.IsNullOrWhiteSpace(BackupDir)) return;
        try
        {
            Directory.CreateDirectory(BackupDir);
            var stamp = Now().ToLocalTime().ToString("yyyyMMdd-HHmmss-fff");
            File.WriteAllBytes(Path.Combine(BackupDir, $"replay_list-{stamp}.json"), oldList);
            foreach (var f in new DirectoryInfo(BackupDir).GetFiles("replay_list-*.json").OrderByDescending(f => f.Name, StringComparer.Ordinal).Skip(Math.Max(1, BackupsKept)))
                f.Delete(); // only our own old list backups, never anything in the game folder
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static byte[] FixedText(string s, int size)
    {
        var b = new byte[size];
        var raw = Encoding.UTF8.GetBytes(s);
        raw.AsSpan(0, Math.Min(raw.Length, size - 1)).CopyTo(b);
        return b;
    }

    private static JsonElement Typed(int type, string value)
    {
        using var d = JsonDocument.Parse(JsonSerializer.Serialize(new { type, value }));
        return d.RootElement.Clone();
    }

    private static JsonElement U64Pair(ulong v)
    {
        using var d = JsonDocument.Parse($"{{\"type\":4,\"value\":[{(uint)v},{(uint)(v >> 32)}]}}");
        return d.RootElement.Clone();
    }

    /// <summary>The game's layout: {"format_version": 1, "storage": {"&lt;key&gt;": {"type": t, "value": v}}}, 2-space
    /// indent, LF, no escaping of '+' or '/' in base64.</summary>
    public static byte[] Serialize(int formatVersion, IReadOnlyList<Dictionary<string, JsonElement>> entries)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteNumber("format_version", formatVersion);
            w.WriteStartObject("storage");
            for (var i = 0; i < entries.Count; i++)
                foreach (var (k, v) in entries[i])
                {
                    w.WritePropertyName($"{ListPrefix}[{i}].{k}");
                    v.WriteTo(w);
                }
            w.WritePropertyName(ListPrefix + "size");
            w.WriteStartObject(); w.WriteNumber("type", 1); w.WriteNumber("value", entries.Count); w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
        }
        var bytes = ms.ToArray();
        // Utf8JsonWriter writes "\r\n" on Windows when Indented; the game's own files use "\n".
        return Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n"));
    }

    /// <summary>Reads the list's file names, newest first (tests and the Client).</summary>
    public static IReadOnlyList<string> ListedFiles(string gameFolder)
    {
        var path = Path.Combine(gameFolder, RelativeDir, ListFile);
        if (!File.Exists(path)) return Array.Empty<string>();
        using var doc = JsonDocument.Parse(Svd1.Json(Svd1.Unwrap(File.ReadAllBytes(path))));
        var st = doc.RootElement.GetProperty("storage");
        var n = st.GetProperty(ListPrefix + "size").GetProperty("value").GetInt32();
        var r = new List<string>();
        for (var i = 0; i < n; i++)
        {
            if (!st.TryGetProperty($"{ListPrefix}[{i}].m_FileName", out var f)) { r.Add(""); continue; }
            var raw = Convert.FromBase64String(f.GetProperty("value").GetString() ?? "");
            var end = Array.IndexOf(raw, (byte)0);
            r.Add(Path.GetFileName(Encoding.UTF8.GetString(raw, 0, end < 0 ? raw.Length : end)));
        }
        return r;
    }
}
