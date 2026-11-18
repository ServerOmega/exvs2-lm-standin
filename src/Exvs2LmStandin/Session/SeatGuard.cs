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
/// Tracks which cab holds which seat. A cab's seat is its terminal index, which the cab picks
/// itself (test menu) and which also fixes its session port (48001 + index). Two cabs on one
/// LAN with the same seat number knock each other's LM session over; this keeps the cab that
/// was there first unless it has gone quiet for <see cref="HoldMs"/>.
/// Thread-safe. Same IP = same cab (a reboot keeps its seat).
/// </summary>
public sealed class SeatGuard(SeatConflictPolicy policy = SeatConflictPolicy.Keep, int holdMs = 5000)
{
    private sealed class Entry { public required IPEndPoint Cab; public DateTime Since; public long LastMs; public IPAddress? Evicted; }
    private readonly Dictionary<int, Entry> _seats = new();
    private readonly object _gate = new();

    public SeatConflictPolicy Policy { get; set; } = policy;
    /// <summary>A holder silent for this long has left; the next cab may take the seat.</summary>
    public int HoldMs { get; } = holdMs;

    /// <summary>Seat 1-16 from the cab's session port (48001-48016), or null for other ports.</summary>
    public static int? SeatOf(IPEndPoint cab) => cab.Port is >= 48001 and <= 48016 ? cab.Port - 48000 : null;
    public static int? SeatOf(ushort port) => port is >= 48001 and <= 48016 ? port - 48000 : null;

    /// <summary>Would a packet from this cab be allowed? Changes nothing (for discovery replies).</summary>
    public SeatDecision Peek(IPEndPoint cab, long nowMs) => Decide(cab, nowMs, claim: false);

    /// <summary>A session packet from this cab: claims the seat when allowed and refreshes its holder.</summary>
    public SeatDecision Claim(IPEndPoint cab, long nowMs) => Decide(cab, nowMs, claim: true);

    private SeatDecision Decide(IPEndPoint cab, long nowMs, bool claim)
    {
        var seat = SeatOf(cab);
        if (seat is not int s) return new(SeatVerdict.Allow, null, null, null);
        lock (_gate)
        {
            if (!_seats.TryGetValue(s, out var e) || e.Cab.Address.Equals(cab.Address) || nowMs - e.LastMs > HoldMs)
            {
                if (claim)
                {
                    if (e is null || !e.Cab.Address.Equals(cab.Address)) _seats[s] = new Entry { Cab = cab, Since = DateTime.UtcNow, LastMs = nowMs };
                    else e.LastMs = nowMs;
                }
                return new(SeatVerdict.Allow, s, null, null);
            }

            // The cab that was just replaced keeps sending for a while: it must not take the seat back.
            if (Policy == SeatConflictPolicy.Keep || cab.Address.Equals(e.Evicted)) return new(SeatVerdict.Refuse, s, e.Cab, e.Since);
            var old = e.Cab; var since = e.Since;
            if (claim) _seats[s] = new Entry { Cab = cab, Since = DateTime.UtcNow, LastMs = nowMs, Evicted = old.Address };
            return new(SeatVerdict.Replace, s, old, since);
        }
    }

    /// <summary>The cab's link is gone: free its seat (only if it still holds it).</summary>
    public void Release(IPEndPoint cab)
    {
        if (SeatOf(cab) is not int s) return;
        lock (_gate) if (_seats.TryGetValue(s, out var e) && e.Cab.Equals(cab)) _seats.Remove(s);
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
