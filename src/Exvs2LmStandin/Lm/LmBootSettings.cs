using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json.Serialization;

namespace Exvs2LmStandin.Lm;

/// <summary>
/// Operator (test-mode) settings the LM sends to every cab inside the boot info reply (ULG 10r) and the
/// terminal table (ULG 9r). Every value is optional: null keeps the byte the real LM sent in the capture
/// (<see cref="LmTemplates"/>), so an empty or missing <c>lmSettings</c> section sends exactly the old bytes.
/// Only fields whose offset was pinned by comparing the capture with that LM's <c>29/testmode_lm.json</c>
/// have names here; everything else can only be set through <see cref="Raw"/> and is logged as unverified.
/// See docs/PROTOCOL.md §5 for the field map and evidence.
/// </summary>
public sealed class LmBootSettings
{
    /// <summary><c>gameServerPcb.settingFile[0].totalConnectionNum</c>: cabs in this store, 1-16.</summary>
    public int? TotalConnectionNum { get; set; }

    /// <summary><c>settingFile[0].group[0..2]</c>. Index 0 is the entry the template's settings use; null/missing = unchanged.</summary>
    public List<LmGroupSettings?>? Groups { get; set; }

    /// <summary>Advanced, UNVERIFIED: raw u32/i32 writes into the 10r settings area (offset 28-807, 4-aligned).
    /// Offsets 28-384 are mirrored into 9r (+204) because 9r carries the same bytes there.</summary>
    public List<LmRawPatch>? Raw { get; set; }

    /// <summary>[2026-11-24, GAPS G1/G2/G4] Store terminal mesh like the official LM: the peer list to every cab on each
    /// join (ctl 13), cab-left notices (ctl 0 +16 0x20e340) and (since 2026-11-25) the clock mesh between cabs, which the
    /// cabs need once they are told about each other. Null/true = on (default since 2026-12-04, like the official LM);
    /// false = off, which is the one-cab 9r template like da595d9. It was default off from 2026-11-25 because the mesh
    /// caused black screens before the clock mesh was included. The live terminal table (9r: one slot per connected cab)
    /// is sent only with this on. A single cab is harmless (the list has only that cab). Sends no bytes of its own into 10r/9r settings.</summary>
    public bool? PeerSync { get; set; }

    /// <summary>[2026-11-24, GAPS G5/M1] In-store (LAN) matching support, EXPERIMENTAL. Null/false = off. Its only part so
    /// far, the clock mesh between cabs, moved into <see cref="PeerSync"/> on 2026-11-25 (without it the peer-sync mesh
    /// left cabs 2-4 unregistered and black), so this changes no reply yet. Kept for in-store room formation later.
    /// Needs <see cref="PeerSync"/>.</summary>
    public bool? LanMatching { get; set; }

    /// <summary>[2026-12-02] Answer a cab's live-monitor check (ULG 27) with the id 28 broadcast like the official LM.
    /// Null/true = on (default since 2026-12-02); false = off, which is how the stand-in behaved before.</summary>
    public bool? LiveMonitor { get; set; }

    /// <summary>[2026-12-05] Keep a player's name and card data when the cab leaves its seat but plays on. In free play with
    /// the hook's "free play never ends" patch, a loss (and a dropped match) makes the game send ULG 8 type 5 with values
    /// (seat, 1 or 2, 0); the official LM then spreads id 4 code 10 with a2 = 0 and every cab, the sender included, wipes
    /// that seat's name block (cab handler 0x14072a9a0). The patched game never returns to card entry, so the player
    /// kept playing with a blank name. On = the stand-in changes that a2 to 1 (the value the official LM spreads for a
    /// rental that goes on), so the seat is reset but the name stays. Null/false = off (the official LM's behavior; the
    /// Client turns it on when a cab folder's hook has FreePlayNoEnd on).</summary>
    public bool? KeepNamesOnLeave { get; set; }

    [JsonIgnore] public bool PeerSyncOn => PeerSync != false;
    [JsonIgnore] public bool LanMatchingOn => LanMatching == true && PeerSyncOn;

    /// <summary>Peer sync mesh for an optional settings object (null or unset = default on since 2026-12-04).</summary>
    public static bool PeerSyncFor(LmBootSettings? s) => s?.PeerSync != false;
    public static bool LanMatchingFor(LmBootSettings? s) => s?.LanMatchingOn ?? false;
    public static bool LiveMonitorFor(LmBootSettings? s) => s?.LiveMonitor != false;
    public static bool KeepNamesOnLeaveFor(LmBootSettings? s) => s?.KeepNamesOnLeave == true;

    // ---------- wire layout (docs/PROTOCOL.md §5) ----------
    /// <summary>settingFile[0] starts here in 10r; records are 156 B (settingFile[n] at 28 + 156n).</summary>
    public const int Record0In10 = 28;
    public const int RecordSize = 156;
    public const int RecordCount = 5;
    /// <summary>10r bytes [28, 385) are repeated in 9r at +232 (settingFile[0] at 232).</summary>
    public const int Mirror9Delta = 232 - Record0In10;
    public const int Mirror9End = 385;
    public const int SettingsEnd10 = Record0In10 + RecordSize * RecordCount; // 808
    public const int OffTotalConnectionNum = 0;
    public const int OffGroups = 12;
    public const int GroupSize = 40;
    public const int GroupConnectionNum = 0, GroupBattleMode = 4, GroupCpuMode = 8, GroupTrainingMode = 12, GroupTimeRental = 16, GroupFreePlay = 36;

    public const int MaxConnections = 16;

    /// <summary>Fresh copies of the captured replies (tests, tools).</summary>
    public static byte[] TemplateBootInfo10() => Convert.FromHexString(LmTemplates.BootInfoReply10);
    public static byte[] TemplateTerminalTable9() => Convert.FromHexString(LmTemplates.TerminalTableReply9);

    /// <summary>Named fields: key, record-relative offset (group fields use group 0's), range.</summary>
    public static readonly IReadOnlyList<(string Key, int Min, int Max, string Meaning)> GroupFields = new[]
    {
        ("connectionNum", 1, MaxConnections, "cabs in this group"),
        ("battleMode", 0, 6, "0 = online (WAN), 1-6 = in-store/LAN variants"),
        ("cpuMode", 0, 1, "CPU battles (seen 0 and 1)"),
        ("trainingMode", 0, 2, "training mode (seen 0 and 2)"),
        ("freePlay", 0, 1, "0 = coins, 1 = free play"),
        ("timeRental", 0, 1, "0 = off, 1 = time rental offered at CREDIT MODE SELECT (cost: coinCostSetting.timeRentalCost); unset = on (template)"),
    };

    [JsonIgnore]
    public bool IsEmpty =>
        TotalConnectionNum is null
        && (Groups is null || Groups.All(g => g is null || g.IsEmpty))
        && (Raw is null || Raw.Count == 0)
        && PeerSync is null && LanMatching is null && LiveMonitor is null && KeepNamesOnLeave is null;

    public LmBootSettings Clone() => new()
    {
        TotalConnectionNum = TotalConnectionNum,
        PeerSync = PeerSync,
        LanMatching = LanMatching,
        LiveMonitor = LiveMonitor,
        KeepNamesOnLeave = KeepNamesOnLeave,
        Groups = Groups?.Select(g => g?.Clone()).ToList(),
        Raw = Raw?.Select(r => r with { }).ToList(),
    };

    /// <summary>Group <paramref name="i"/>, created (with the list) when missing.</summary>
    public LmGroupSettings Group(int i)
    {
        Groups ??= new();
        while (Groups.Count <= i) Groups.Add(null);
        return Groups[i] ??= new LmGroupSettings();
    }

    /// <summary>Every problem, prefixed with <paramref name="prefix"/> (empty = valid).</summary>
    public List<string> Validate(string prefix = "lmSettings")
    {
        var e = new List<string>();
        if (TotalConnectionNum is int t && (t < 1 || t > MaxConnections))
            e.Add($"{prefix}.totalConnectionNum: {t} must be 1-{MaxConnections}");
        if (Groups is { Count: > 3 }) e.Add($"{prefix}.groups: {Groups.Count} entries; the LM has 3 (0-2)");
        for (var i = 0; i < (Groups?.Count ?? 0) && i < 3; i++)
        {
            var g = Groups![i];
            if (g is null) continue;
            foreach (var (key, min, max, _) in GroupFields)
                if (g.Get(key) is int v && (v < min || v > max))
                    e.Add($"{prefix}.groups[{i}].{key}: {v} must be {min}-{max}");
        }
        foreach (var r in Raw ?? new())
        {
            if (r.Offset < Record0In10 || r.Offset + 4 > SettingsEnd10 || r.Offset % 4 != 0)
                e.Add($"{prefix}.raw: offset {r.Offset} must be 4-aligned and within {Record0In10}-{SettingsEnd10 - 4} (the settings records)");
        }
        if (Raw is { } raw && raw.GroupBy(r => r.Offset).Any(x => x.Count() > 1)) e.Add($"{prefix}.raw: the same offset is listed twice");
        if (LanMatching == true && PeerSync == false) e.Add($"{prefix}.lanMatching: needs peerSync on (the clock mesh uses the terminal list)");
        return e;
    }

    /// <summary>(10r offset, value) writes this config makes, named ones first, raw last (raw wins).</summary>
    public IEnumerable<(int Offset, int Value, string Name)> Writes()
    {
        if (TotalConnectionNum is int t) yield return (Record0In10 + OffTotalConnectionNum, t, "totalConnectionNum");
        for (var i = 0; i < (Groups?.Count ?? 0) && i < 3; i++)
        {
            if (Groups![i] is not { } g) continue;
            var baseOff = Record0In10 + OffGroups + GroupSize * i;
            if (g.ConnectionNum is int a) yield return (baseOff + GroupConnectionNum, a, $"groups[{i}].connectionNum");
            if (g.BattleMode is int b) yield return (baseOff + GroupBattleMode, b, $"groups[{i}].battleMode");
            if (g.CpuMode is int c) yield return (baseOff + GroupCpuMode, c, $"groups[{i}].cpuMode");
            if (g.TrainingMode is int d) yield return (baseOff + GroupTrainingMode, d, $"groups[{i}].trainingMode");
            if (g.FreePlay is int f) yield return (baseOff + GroupFreePlay, f, $"groups[{i}].freePlay");
            // Free play and the template's time-rental-on default cannot both stand: a test-menu reset would
            // resume the rental without a card login. An explicit timeRental value always wins (EXV-22).
            if (g.TimeRental is int tr) yield return (baseOff + GroupTimeRental, tr, $"groups[{i}].timeRental");
            else if (g.FreePlay == 1) yield return (baseOff + GroupTimeRental, 0, $"groups[{i}].timeRental");
        }
        foreach (var r in Raw ?? new()) yield return (r.Offset, r.Value, $"raw@{r.Offset} (unverified)");
    }

    /// <summary>Patches a 1136 B boot info reply (ULG 10r) in place.</summary>
    public void ApplyTo10(byte[] r)
    {
        foreach (var (off, v, _) in Writes())
            if (off + 4 <= r.Length) BinaryPrimitives.WriteInt32LittleEndian(r.AsSpan(off, 4), v);
    }

    /// <summary>Patches a 3688 B terminal table reply (ULG 9r) in place: only the part that repeats 10r.</summary>
    public void ApplyTo9(byte[] r)
    {
        foreach (var (off, v, _) in Writes())
            if (off + 4 <= Mirror9End && off + Mirror9Delta + 4 <= r.Length)
                BinaryPrimitives.WriteInt32LittleEndian(r.AsSpan(off + Mirror9Delta, 4), v);
    }

    /// <summary>Effective values after patching (for the start-up log). No serials or ids are involved.</summary>
    public IEnumerable<string> Describe()
    {
        var b = Convert.FromHexString(LmTemplates.BootInfoReply10);
        ApplyTo10(b);
        int R(int off) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(off, 4));
        string Mark(string name) => Writes().Any(w => w.Name == name) ? " (set)" : "";
        yield return $"totalConnectionNum {R(Record0In10)}{Mark("totalConnectionNum")}";
        for (var i = 0; i < 3; i++)
        {
            var o = Record0In10 + OffGroups + GroupSize * i;
            var parts = new List<string>();
            foreach (var (key, rel) in new[] { ("connectionNum", GroupConnectionNum), ("battleMode", GroupBattleMode), ("cpuMode", GroupCpuMode), ("trainingMode", GroupTrainingMode), ("timeRental", GroupTimeRental), ("freePlay", GroupFreePlay) })
                parts.Add($"{key} {R(o + rel).ToString(CultureInfo.InvariantCulture)}{Mark($"groups[{i}].{key}")}");
            yield return $"group[{i}] " + string.Join(", ", parts);
        }
        foreach (var r in Raw ?? new()) yield return $"raw offset {r.Offset} = {r.Value} (UNVERIFIED)";
        yield return $"peerSync {(PeerSyncOn ? "on" : "off")}{(PeerSync is null ? "" : " (set)")}";
        yield return $"lanMatching {(LanMatchingOn ? "on (EXPERIMENTAL)" : "off")}{(LanMatching is null ? "" : " (set)")}{(LanMatching == true && !PeerSyncOn ? " (needs peerSync)" : "")}";
        yield return $"liveMonitor {(LiveMonitor == false ? "off" : "on")}{(LiveMonitor is null ? "" : " (set)")}";
        yield return $"keepNamesOnLeave {(KeepNamesOnLeave == true ? "on" : "off")}{(KeepNamesOnLeave is null ? "" : " (set)")}";
    }

    /// <summary>One line for the console/log: "template (unchanged)" or the changed fields.</summary>
    public string Summary()
    {
        var parts = Writes().Select(w => $"{w.Name}={w.Value}").ToList();
        if (PeerSync is bool ps) parts.Add($"peerSync={(ps ? "on" : "off")}");
        if (LanMatching is bool lan) parts.Add($"lanMatching={(lan ? "on" : "off")}");
        if (LiveMonitor is bool lm) parts.Add($"liveMonitor={(lm ? "on" : "off")}");
        if (KeepNamesOnLeave is bool kn) parts.Add($"keepNamesOnLeave={(kn ? "on" : "off")}");
        return parts.Count == 0 ? "template (unchanged)" : string.Join(", ", parts);
    }
}

/// <summary>One of <c>settingFile[0].group[0..2]</c>. Null = keep the template value.</summary>
public sealed class LmGroupSettings
{
    public int? ConnectionNum { get; set; }
    public int? BattleMode { get; set; }
    public int? CpuMode { get; set; }
    public int? TrainingMode { get; set; }
    public int? FreePlay { get; set; }
    /// <summary><c>group[g].timeRental</c> (+16): 1 = the cab offers time rental at CREDIT MODE SELECT. Real-LM file diff
    /// 2026-11-24 (official LM test menu, one change: 0 -> 1); wire slot from the parser's key order (docs/PROTOCOL.md §5).</summary>
    /// Null = the template value, which is 1 (on) since 2026-11-24; 0 turns it off.
    public int? TimeRental { get; set; }

    [JsonIgnore] public bool IsEmpty => ConnectionNum is null && BattleMode is null && CpuMode is null && TrainingMode is null && FreePlay is null && TimeRental is null;

    public LmGroupSettings Clone() => (LmGroupSettings)MemberwiseClone();

    public int? Get(string key) => key switch
    {
        "connectionNum" => ConnectionNum, "battleMode" => BattleMode, "cpuMode" => CpuMode,
        "trainingMode" => TrainingMode, "freePlay" => FreePlay, "timeRental" => TimeRental, _ => throw new ArgumentException(key),
    };

    public void Set(string key, int? v)
    {
        switch (key)
        {
            case "connectionNum": ConnectionNum = v; break;
            case "battleMode": BattleMode = v; break;
            case "cpuMode": CpuMode = v; break;
            case "trainingMode": TrainingMode = v; break;
            case "freePlay": FreePlay = v; break;
            case "timeRental": TimeRental = v; break;
            default: throw new ArgumentException(key);
        }
    }
}

/// <summary>Advanced, unverified: write <see cref="Value"/> (i32 LE) at 10r offset <see cref="Offset"/>.</summary>
public sealed record LmRawPatch
{
    public int Offset { get; init; }
    public int Value { get; init; }
}
