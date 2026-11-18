using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Exvs2LmStandin.Seat;

/// <summary>Outcome of reading or changing the cab's terminal number.</summary>
public enum PcbSeatStatus { Ok, Unchanged, NotFound, BadFormat, BadSeat, WriteFailed }

public sealed record PcbSeatResult(PcbSeatStatus Status, int? Seat, int? Previous, string Message, string? Backup = null)
{
    public bool Ok => Status is PcbSeatStatus.Ok or PcbSeatStatus.Unchanged;
}

/// <summary>
/// The cab's TERMINAL No. (seat 1-16, session port 48000+N) in the game's <c>29/testmode_pcb.json</c>.
/// <para>That file is a Namco "svd1" container: magic "svd1", u32 version (1), u64 body length,
/// SHA-1(first 16 header bytes + body), then a JSON body, then trailing bytes that are not hashed.
/// The body is <c>{"format_version":1,"storage":{".TestModeParam.game.networkId":{"value":N,"type":1},...}}</c>.</para>
/// <para>Only the digits of that one value are replaced. Every other byte of the body and the trailing bytes stay
/// as they were; the hash is recomputed. Before writing: a timestamped backup next to the file. After writing:
/// the file is read back and must parse, hash, and differ from the original in that one value only, or the
/// original is put back.</para>
/// </summary>
public static class PcbSeatFile
{
    public const string FileName = "testmode_pcb.json";
    public const string SeatKey = ".TestModeParam.game.networkId";
    public const int MinSeat = 1, MaxSeat = 16;
    public const string BackupPrefix = ".bak-seat-";
    public const int KeepBackups = 10;
    private const int HeaderLength = 16, HashLength = 20, PrefixLength = HeaderLength + HashLength;
    private static readonly byte[] Magic = "svd1"u8.ToArray();

    /// <summary>A path to the file itself, or to the game folder (then <c>29\testmode_pcb.json</c>), or to its <c>29</c> folder.</summary>
    public static string Resolve(string path)
    {
        path = path.Trim().Trim('"');
        if (Directory.Exists(path))
        {
            var in29 = Path.Combine(path, "29", FileName);
            if (File.Exists(in29)) return in29;
            var here = Path.Combine(path, FileName);
            if (File.Exists(here)) return here;
            return in29;
        }
        return path;
    }

    /// <summary>The game folder the file belongs to (the folder above <c>29</c>), for the "is the cab running" check.</summary>
    public static string? GameRoot(string file)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(file));
        if (dir is null) return null;
        return string.Equals(Path.GetFileName(dir), "29", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(dir) : dir;
    }

    public static PcbSeatResult Read(string file)
    {
        if (!File.Exists(file)) return new(PcbSeatStatus.NotFound, null, null, "testmode_pcb.json not found");
        byte[] data;
        try { data = File.ReadAllBytes(file); }
        catch (Exception ex) { return new(PcbSeatStatus.NotFound, null, null, "can't read testmode_pcb.json: " + ex.GetType().Name); }
        if (!TryLocate(data, out var loc, out var why)) return new(PcbSeatStatus.BadFormat, null, null, why!);
        return new(PcbSeatStatus.Ok, (int)loc.Value, null, $"terminal number is {loc.Value}");
    }

    /// <summary>Sets the terminal number. Does not check whether the cab is running: the caller does that first.</summary>
    public static PcbSeatResult Write(string file, int seat, DateTime? now = null)
    {
        if (seat is < MinSeat or > MaxSeat) return new(PcbSeatStatus.BadSeat, null, null, $"seat must be {MinSeat}-{MaxSeat}");
        if (!File.Exists(file)) return new(PcbSeatStatus.NotFound, null, null, "testmode_pcb.json not found");
        byte[] original;
        try { original = File.ReadAllBytes(file); }
        catch (Exception ex) { return new(PcbSeatStatus.NotFound, null, null, "can't read testmode_pcb.json: " + ex.GetType().Name); }
        if (!TryPatch(original, seat, out var patched, out var previous, out var why)) return new(PcbSeatStatus.BadFormat, null, previous, why!);
        if (previous == seat) return new(PcbSeatStatus.Unchanged, seat, previous, $"the cab is already set to seat {seat}");

        var stamp = (now ?? DateTime.Now).ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var backup = file + BackupPrefix + stamp;
        for (var i = 2; File.Exists(backup); i++) backup = file + BackupPrefix + stamp + "-" + i;
        var tmp = file + ".seat-tmp";
        try
        {
            File.WriteAllBytes(backup, original);
            File.WriteAllBytes(tmp, patched!);
            File.Move(tmp, file, overwrite: true);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return new(PcbSeatStatus.WriteFailed, null, previous, $"can't write testmode_pcb.json ({ex.GetType().Name}); it was not changed", File.Exists(backup) ? backup : null);
        }

        var check = Verify(file, original, seat);
        if (check is not null)
        {
            try { File.WriteAllBytes(file, original); }
            catch (Exception ex) { return new(PcbSeatStatus.WriteFailed, null, previous, $"read-back failed ({check}) and putting the original back failed too ({ex.GetType().Name}); restore it from {Path.GetFileName(backup)}", backup); }
            return new(PcbSeatStatus.WriteFailed, null, previous, $"read-back failed ({check}); the original was put back", backup);
        }
        PruneBackups(file);
        return new(PcbSeatStatus.Ok, seat, previous, $"terminal number {previous} -> {seat}", backup);
    }

    /// <summary>The patched file bytes (pure; for tests and Write).</summary>
    public static bool TryPatch(byte[] data, int seat, out byte[]? patched, out int? previous, out string? why)
    {
        patched = null; previous = null;
        if (!TryLocate(data, out var loc, out why)) return false;
        previous = (int)loc.Value;
        if (loc.Value == seat) { patched = data; return true; }
        var digits = Encoding.ASCII.GetBytes(seat.ToString(CultureInfo.InvariantCulture));
        var body = loc.Body;
        var nb = new byte[body.Length - loc.Length + digits.Length];
        body.AsSpan(0, loc.Start).CopyTo(nb);
        digits.CopyTo(nb, loc.Start);
        body.AsSpan(loc.Start + loc.Length).CopyTo(nb.AsSpan(loc.Start + digits.Length));
        if (!OnlySeatChanged(body, nb, seat, out why)) return false;
        patched = Pack(loc.Version, nb, loc.Trailing);
        return true;
    }

    private sealed record Located(int Version, byte[] Body, byte[] Trailing, int Start, int Length, long Value);

    private static bool TryLocate(byte[] data, out Located loc, out string? why)
    {
        loc = null!; why = null;
        if (data.Length < PrefixLength || !data.AsSpan(0, 4).SequenceEqual(Magic)) { why = "not an svd1 file (unexpected layout); left unchanged"; return false; }
        var version = BitConverter.ToInt32(data, 4);
        if (version != 1) { why = $"svd1 version {version} is not supported; left unchanged"; return false; }
        var len = BitConverter.ToUInt64(data, 8);
        if (len > (ulong)(data.Length - PrefixLength)) { why = "svd1 length is larger than the file; left unchanged"; return false; }
        var body = data.AsSpan(PrefixLength, (int)len).ToArray();
        var trailing = data.AsSpan(PrefixLength + (int)len).ToArray();
        if (!Digest(data.AsSpan(0, HeaderLength), body).AsSpan().SequenceEqual(data.AsSpan(HeaderLength, HashLength)))
        { why = "svd1 checksum does not match; left unchanged"; return false; }
        if (!FindSeatValue(body, out var start, out var length, out var value, out why)) return false;
        loc = new Located(version, body, trailing, start, length, value);
        return true;
    }

    /// <summary>Byte range of the number in storage[SeatKey].value. Exactly one such key, a plain integer 0-99.</summary>
    private static bool FindSeatValue(byte[] body, out int start, out int length, out long value, out string? why)
    {
        start = length = 0; value = 0; why = null;
        var found = 0;
        try
        {
            var r = new Utf8JsonReader(body, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow });
            if (!r.Read() || r.TokenType != JsonTokenType.StartObject) { why = "body is not a JSON object"; return false; }
            var sawStorage = false;
            while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
            {
                var top = r.GetString();
                r.Read();
                if (top != "storage") { r.Skip(); continue; }
                if (r.TokenType != JsonTokenType.StartObject) { why = "storage is not an object"; return false; }
                sawStorage = true;
                while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
                {
                    var key = r.GetString();
                    r.Read();
                    if (key != SeatKey) { r.Skip(); continue; }
                    found++;
                    if (r.TokenType != JsonTokenType.StartObject) { why = "networkId entry is not an object"; return false; }
                    var sawValue = false;
                    while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
                    {
                        var p = r.GetString();
                        r.Read();
                        if (p == "value")
                        {
                            if (r.TokenType != JsonTokenType.Number) { why = "networkId value is not a number"; return false; }
                            start = checked((int)r.TokenStartIndex);
                            length = r.ValueSpan.Length;
                            var raw = body.AsSpan(start, length);
                            foreach (var b in raw) if (b is < (byte)'0' or > (byte)'9') { why = "networkId value is not a plain integer"; return false; }
                            if (length > 2 || !r.TryGetInt64(out value)) { why = "networkId value is out of range"; return false; }
                            sawValue = true;
                        }
                        else r.Skip();
                    }
                    if (!sawValue) { why = "networkId entry has no value"; return false; }
                }
            }
            if (!sawStorage) { why = "no storage object"; return false; }
        }
        catch (JsonException) { why = "body is not valid JSON"; return false; }
        if (found != 1) { why = found == 0 ? "no terminal number (networkId) in the file" : "networkId appears more than once"; return false; }
        return true;
    }

    /// <summary>Both bodies parse; the storage has the same keys and values except SeatKey, which is now <paramref name="seat"/>.</summary>
    private static bool OnlySeatChanged(byte[] before, byte[] after, int seat, out string? why)
    {
        why = null;
        try
        {
            using var a = JsonDocument.Parse(before);
            using var b = JsonDocument.Parse(after);
            var ap = a.RootElement.EnumerateObject().ToList();
            var bp = b.RootElement.EnumerateObject().ToList();
            if (ap.Count != bp.Count) { why = "top-level fields changed"; return false; }
            for (var i = 0; i < ap.Count; i++)
            {
                if (ap[i].Name != bp[i].Name) { why = "top-level fields changed"; return false; }
                if (ap[i].Name == "storage") continue;
                if (ap[i].Value.GetRawText() != bp[i].Value.GetRawText()) { why = "a field other than the terminal number changed"; return false; }
            }
            var sa = a.RootElement.GetProperty("storage").EnumerateObject().ToList();
            var sb = b.RootElement.GetProperty("storage").EnumerateObject().ToList();
            if (sa.Count != sb.Count) { why = "storage entry count changed"; return false; }
            for (var i = 0; i < sa.Count; i++)
            {
                if (sa[i].Name != sb[i].Name) { why = "storage keys changed"; return false; }
                if (sa[i].Name == SeatKey)
                {
                    if (!sb[i].Value.TryGetProperty("value", out var v) || !v.TryGetInt32(out var n) || n != seat) { why = "terminal number did not become " + seat; return false; }
                    foreach (var p in sa[i].Value.EnumerateObject())
                        if (p.Name != "value" && (!sb[i].Value.TryGetProperty(p.Name, out var q) || q.GetRawText() != p.Value.GetRawText())) { why = "networkId entry changed"; return false; }
                    continue;
                }
                if (sa[i].Value.GetRawText() != sb[i].Value.GetRawText()) { why = "a field other than the terminal number changed"; return false; }
            }
            return true;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { why = "patched body did not parse"; return false; }
    }

    private static string? Verify(string file, byte[] original, int seat)
    {
        byte[] now;
        try { now = File.ReadAllBytes(file); } catch (Exception ex) { return "can't read back: " + ex.GetType().Name; }
        if (!TryLocate(now, out var after, out var why)) return why;
        if (after.Value != seat) return "value is " + after.Value;
        if (!TryLocate(original, out var before, out why)) return why;
        if (!before.Trailing.AsSpan().SequenceEqual(after.Trailing)) return "trailing bytes changed";
        if (!OnlySeatChanged(before.Body, after.Body, seat, out why)) return why;
        return null;
    }

    private static void PruneBackups(string file)
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(file))!;
            var old = Directory.GetFiles(dir, Path.GetFileName(file) + BackupPrefix + "*").OrderByDescending(File.GetLastWriteTimeUtc).Skip(KeepBackups);
            foreach (var f in old) File.Delete(f);
        }
        catch { }
    }

    public static byte[] Pack(int version, byte[] body, byte[] trailing)
    {
        var header = new byte[HeaderLength];
        Magic.CopyTo(header, 0);
        BitConverter.TryWriteBytes(header.AsSpan(4), version);
        BitConverter.TryWriteBytes(header.AsSpan(8), (ulong)body.Length);
        var r = new byte[PrefixLength + body.Length + trailing.Length];
        header.CopyTo(r, 0);
        Digest(header, body).CopyTo(r, HeaderLength);
        body.CopyTo(r, PrefixLength);
        trailing.CopyTo(r, PrefixLength + body.Length);
        return r;
    }

    private static byte[] Digest(ReadOnlySpan<byte> header, ReadOnlySpan<byte> body)
    {
        var buf = new byte[header.Length + body.Length];
        header.CopyTo(buf);
        body.CopyTo(buf.AsSpan(header.Length));
        return SHA1.HashData(buf);
    }
}
