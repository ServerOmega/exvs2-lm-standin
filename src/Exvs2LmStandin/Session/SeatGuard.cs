using System.Net;

namespace Exvs2LmStandin.Session;

/// <summary>What to do when a second cab claims a seat that a live cab already holds.</summary>
public enum SeatConflictPolicy
{
    /// <summary>Default: the cab already on the seat stays; the newcomer is ignored (no discovery reply, no link).</summary>
    Keep,
    /// <summary>The newcomer takes the seat and the old cab's link is dropped (what a real LM effectively does).</summary>
    Replace,
}

public enum SeatVerdict { Allow, Refuse, Replace }

/// <summary>The answer for one packet: Refuse/Replace name the cab that holds (held) the seat.</summary>
public readonly record struct SeatDecision(SeatVerdict Verdict, int? Seat, IPEndPoint? Holder, DateTime? HolderSince);

/// <summary>One taken seat, for the CABS panel and the hub's LM list. Seat is 1-16 (terminal index + 1).</summary>
public sealed record SeatHolder(int Seat, IPEndPoint Cab, DateTime SinceUtc);

/// <summary>
/// Tracks which cab holds which seat. A cab's seat is its terminal number (TERMINAL No. in the test menu,
/// <c>networkId</c> + 1). The cab says it itself: the terminal index in its discovery announce and in ULG 9,
/// and the low byte of its cab id (see <see cref="CabSeat"/>). Its session port (48001 + index) only tells the
/// seat it had when the game started: the game binds the port once, so after a test-menu Exit &amp; Save to
/// another number the port is stale. Callers pass the seat they learned; the port is a fallback.
/// <para>Which cab is which: the same IP and session port is the same cab (a reboot or an Exit &amp; Save keeps its
/// seat). The same IP on another port is the same cab restarted only when the old link has gone quiet
/// (<see cref="RestartQuietMs"/>; a live cab sends 60 times a second); while both are live they are two cabs (two
/// game instances behind one address) and the second is refused like any other. A cab that moves to another
/// seat gives up its old one.</para>
/// Two cabs on one LAN with the same seat number knock each other's LM session over; this keeps the cab
/// that was there first unless it has gone quiet for <see cref="HoldMs"/>. Thread-safe.
/// </summary>
public sealed class SeatGuard(SeatConflictPolicy policy = SeatConflictPolicy.Keep, int holdMs = 5000)
{
    private sealed class Entry { public required IPEndPoint Cab; public DateTime Since; public long LastMs; public IPAddress? Evicted; public long HeldUntilMs; }
    private readonly Dictionary<int, Entry> _seats = new();
    private readonly object _gate = new();

    public SeatConflictPolicy Policy { get; set; } = policy;
    /// <summary>A holder silent for this long has left; the next cab may take the seat.</summary>
    public int HoldMs { get; } = holdMs;
    /// <summary>The same IP on a new session port is the same cab restarted once its old link is this quiet.</summary>
    public int RestartQuietMs { get; init; } = 1000;

    /// <summary>Seat 1-16 from the cab's session port (48001-48016), or null for other ports. Only the seat the
    /// game started with: prefer the seat the cab announces (<see cref="CabSeat"/>).</summary>
    public static int? SeatOf(IPEndPoint cab) => cab.Port is >= 48001 and <= 48016 ? cab.Port - 48000 : null;
    public static int? SeatOf(ushort port) => port is >= 48001 and <= 48016 ? port - 48000 : null;

    private static IPAddress Norm(IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;
    private static bool SameIp(IPEndPoint a, IPEndPoint b) => Norm(a.Address).Equals(Norm(b.Address));
    private bool SameCab(Entry e, IPEndPoint cab, long nowMs) => SameIp(e.Cab, cab) && (e.Cab.Port == cab.Port || nowMs - e.LastMs >= RestartQuietMs);

    /// <summary>Would a packet from this cab be allowed? Changes nothing (for discovery replies). Seat from the port.</summary>
    public SeatDecision Peek(IPEndPoint cab, long nowMs) => Decide(cab, SeatOf(cab), nowMs, claim: false);
    /// <summary>A session packet from this cab: claims the seat when allowed and refreshes its holder. Seat from the port.</summary>
    public SeatDecision Claim(IPEndPoint cab, long nowMs) => Decide(cab, SeatOf(cab), nowMs, claim: true);

    /// <summary>As <see cref="Peek(IPEndPoint,long)"/> for a seat the cab announced (null: no seat, always allowed).</summary>
    public SeatDecision Peek(IPEndPoint cab, int? seat, long nowMs) => Decide(cab, seat, nowMs, claim: false);
    /// <summary>As <see cref="Claim(IPEndPoint,long)"/> for a seat the cab announced. A cab that moves to another seat
    /// gives up the one it had.</summary>
    public SeatDecision Claim(IPEndPoint cab, int? seat, long nowMs) => Decide(cab, seat, nowMs, claim: true);


    private SeatDecision Decide(IPEndPoint cab, int? seat, long nowMs, bool claim)
    {
        if (seat is not int s || s is < 1 or > 16) return new(SeatVerdict.Allow, null, null, null);
        lock (_gate)
        {
            _seats.TryGetValue(s, out var e);
            if (e is null || SameCab(e, cab, nowMs) || (nowMs - e.LastMs > HoldMs && nowMs >= e.HeldUntilMs))
            {
                if (claim)
                {
                    if (e is null || !SameCab(e, cab, nowMs)) _seats[s] = new Entry { Cab = cab, Since = DateTime.UtcNow, LastMs = nowMs };
                    else { e.Cab = cab; e.LastMs = nowMs; } // same cab, maybe on a new session port after a restart
                    MovedFrom(cab, s);
                }
                return new(SeatVerdict.Allow, s, null, null);
            }

            // The cab that was just replaced keeps sending for a while: it must not take the seat back.
            if (Policy == SeatConflictPolicy.Keep || Norm(cab.Address).Equals(e.Evicted)) return new(SeatVerdict.Refuse, s, e.Cab, e.Since);
            var old = e.Cab; var since = e.Since;
            if (claim)
            {
                _seats[s] = new Entry { Cab = cab, Since = DateTime.UtcNow, LastMs = nowMs, Evicted = Norm(old.Address) };
                MovedFrom(cab, s);
            }
            return new(SeatVerdict.Replace, s, old, since);
        }
    }

    /// <summary>The cab now sits on <paramref name="seat"/>: any other seat it held is free (under _gate).</summary>
    private void MovedFrom(IPEndPoint cab, int seat)
    {
        foreach (var other in _seats.Where(kv => kv.Key != seat && kv.Value.Cab.Equals(cab)).Select(kv => kv.Key).ToList()) _seats.Remove(other);
    }

    /// <summary>The cab's link is gone: free its seat (only if this very link still holds it; a newer link
    /// of the same cab on another port keeps it).</summary>
    public void Release(IPEndPoint cab)
    {
        lock (_gate)
            foreach (var s in _seats.Where(kv => kv.Value.Cab.Equals(cab)).Select(kv => kv.Key).ToList()) _seats.Remove(s);
    }

    /// <summary>The cab went quiet: keep its seat until <paramref name="nowMs"/> + <paramref name="holdMs"/>
    /// so only this cab (same IP, or same IP on a new port once the old link is quiet) can take it back.
    /// Other cabs are refused until then. No-op if this cab does not hold a seat.</summary>
    public void Park(IPEndPoint cab, long nowMs, int holdMs)
    {
        lock (_gate)
            foreach (var e in _seats.Values.Where(v => v.Cab.Equals(cab)))
                e.HeldUntilMs = nowMs + Math.Max(0, holdMs);
    }

    public IReadOnlyList<SeatHolder> Snapshot()
    {
        lock (_gate) return _seats.OrderBy(kv => kv.Key).Select(kv => new SeatHolder(kv.Key, kv.Value.Cab, kv.Value.Since)).ToList();
    }

    public static SeatConflictPolicy Parse(string? text) => (text ?? "keep").Trim().ToLowerInvariant() switch
    {
        "keep" or "keep-existing" or "refuse" => SeatConflictPolicy.Keep,
        "replace" or "replace-existing" => SeatConflictPolicy.Replace,
        var other => throw new ArgumentException($"seat conflict policy must be keep or replace, not '{other}'"),
    };
}

/// <summary>
/// The seat (1-16) a cab says it has, from its own messages. Decoded from our captures (2026-11-17):
/// the cab id is <c>lastOctet(cab IP) &lt;&lt; 24 | 0x026400 | (0x40 + seat)</c> (192.168.1.69 on index 3 sent
/// 0x45026444, 192.168.1.73 on index 14 sent 0x4902644F; the LM id is the same with 0x40). It is at +28 in
/// control hello (type 2) and type 13, +24 in control type 3 (Exit &amp; Save) and in ULG 8 / 9 / 11. ULG 9 also
/// carries the terminal index at +28, and the discovery announce at offset 58.
/// </summary>
public static class CabSeat
{
    public static int? FromIndex(uint index) => index <= 15 ? (int)index + 1 : null;

    public static int? FromCabId(uint id)
    {
        if ((id & 0x00FFFF00) != 0x00026400) return null;
        var s = (int)(id & 0xFF) - 0x40;
        return s is >= 1 and <= 16 ? s : null;
    }

    /// <summary>The cab id in a cab-to-LM message (kind 0 control or kind 2 ULG, raw payload), or null.</summary>
    public static uint? CabIdOf(byte kind, ReadOnlySpan<byte> p)
    {
        if (p.Length < 8 || U16(p, 6) != 0) return null;
        var type = U16(p, 4);
        int off;
        if (kind == 0) off = type switch { 2 or 13 => 28, 3 => 24, _ => -1 };
        else if (kind == 2) off = type is 8 or 9 or 11 ? 24 : -1;
        else return null;
        if (off < 0 || p.Length < off + 4) return null;
        var id = U32(p, off);
        return FromCabId(id) is null ? null : id;
    }

    /// <summary>The seat from the terminal index in a cab's ULG 9 (terminal registration, sent at every boot and
    /// re-registration), or null. The most direct source: the same field the LM puts in its terminal table.</summary>
    public static int? FromTerminalIndex(byte kind, ReadOnlySpan<byte> p) =>
        kind == 2 && p.Length >= 32 && U16(p, 4) == 9 && U16(p, 6) == 0 ? FromIndex(U32(p, 28)) : null;

    /// <summary>The seat encoded in the cab id of a message from <paramref name="cab"/>, or null. Weaker: only two cabs
    /// confirm the encoding, and the id may be fixed when the game starts, so it is used only when no terminal index
    /// is known, and only when the id's top byte matches the cab's own last IP octet (as in every capture).</summary>
    public static int? FromCabIdIn(byte kind, ReadOnlySpan<byte> p, IPAddress cab)
    {
        if (CabIdOf(kind, p) is not uint id) return null;
        var a = (cab.IsIPv4MappedToIPv6 ? cab.MapToIPv4() : cab).GetAddressBytes();
        return a.Length == 4 && a[3] == (byte)(id >> 24) ? FromCabId(id) : null;
    }

    private static ushort U16(ReadOnlySpan<byte> p, int o) => System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(p.Slice(o, 2));
    private static uint U32(ReadOnlySpan<byte> p, int o) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(p.Slice(o, 4));
}
