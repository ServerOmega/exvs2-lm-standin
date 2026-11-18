using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using Exvs2LmStandin.Discovery;

namespace Exvs2LmStandin.Cli;

/// <summary>
/// Short, human-readable console lines for stand-in events. No hex, no packet dumps:
/// those only go to the log file when raw logging is on.
/// </summary>
public static class EventText
{
    /// <summary>Friendly names for LM message ids (ULG) seen between cab and LM.</summary>
    public static string MessageName(int id) => id switch
    {
        3 => "terminal info",
        4 => "status update",
        5 => "card data",
        8 => "status report",
        9 => "terminal table",
        10 => "boot info",
        11 => "card inserted",
        12 => "entry prepare",
        15 => "notice",
        16 => "LM info",
        17 => "boot check",
        22 => "software version",
        24 => "post-result report",
        31 => "ack",
        _ => $"unknown msg id {id}",
    };

    public static bool IsKnown(int id) => !MessageName(id).StartsWith("unknown", StringComparison.Ordinal);

    /// <summary>Cab status byte from its status report (ULG 8).</summary>
    public static string StatusName(byte state) => state switch
    {
        2 => "idle",
        5 => "in match",
        6 => "card session",
        8 => "card session ending",
        10 => "online / searching",
        11 => "test menu",
        _ => $"state {state}",
    };

    /// <summary>Seat 1-16 = terminal index + 1, from the cab's session port (48000 + seat).</summary>
    public static int? Seat(IPEndPoint cabSession) => Exvs2LmStandin.Session.SeatGuard.SeatOf(cabSession);

    public static string SeatTaken(int seat, string holder, IPAddress holderIp, IPAddress newcomer) =>
        $"Seat {seat} is already used by {holder} ({holderIp}); ignoring the second cab at {newcomer}. Give one of them another seat number in its test menu.";

    public static string SeatReplaced(int seat, string holder, IPAddress holderIp, IPAddress newcomer) =>
        $"Seat {seat} taken over by {newcomer}; dropped {holder} ({holderIp}) (seatConflict = replace).";

    public static string Discovery(string cab, IPAddress ip, uint group, int sessionPort) =>
        $"Discovery from {cab} ({ip}) group {group} port {sessionPort}";
    public static string Connected(string cab, int? seat, IPAddress ip) =>
        $"{cab} connected ({(seat is { } s ? $"seat {s}, " : "")}{ip})";
    public static string Disconnected(string cab, string reason) => $"{cab} disconnected ({reason})";
    public static string Reconnecting(string cab) => $"{cab} reconnecting";
    public static string CardInserted(string cab) => $"{cab}: card inserted";
    public static string Status(string cab, byte state) => $"{cab} status: {StatusName(state)}";
    public static string ExitSave(string cab) => $"Exit & Save on {cab}";
    public static string Unanswered(string cab, int id, int length) =>
        IsKnown(id) ? $"{cab}: {MessageName(id)} (id {id}, {length} B) not answered yet"
                    : $"{cab}: unknown msg id {id} ({length} B), not answered";
    public static string UnknownKind(string cab, int kind, int length) => $"{cab}: unknown message kind {kind} ({length} B)";
    public static string Ignored(IPAddress ip) => $"Ignoring {ip} (not in allowCabs)";
    public static string BadPacket(string cab, string why) => $"{cab}: unreadable packet ({why})";
}

/// <summary>Numbers cabs in the order they are first seen ("Cab 1", "Cab 2", ...), keyed by IP + session port.</summary>
public sealed class CabNames
{
    private readonly ConcurrentDictionary<string, int> _numbers = new();
    private int _next;

    public string Name(IPEndPoint cab) => $"Cab {Number(cab)}";
    public int Number(IPEndPoint cab) => _numbers.GetOrAdd(Key(cab), _ => Interlocked.Increment(ref _next));
    public bool Known(IPEndPoint cab) => _numbers.ContainsKey(Key(cab));
    private static string Key(IPEndPoint ep) => $"{(ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address)}:{ep.Port}";
}

/// <summary>Lets an event key through at most once per window; counts what it held back.</summary>
public sealed class EventThrottle(TimeSpan window, Func<DateTime>? clock = null)
{
    private readonly ConcurrentDictionary<string, (DateTime Last, int Suppressed)> _seen = new();
    private readonly Func<DateTime> _now = clock ?? (() => DateTime.UtcNow);

    /// <summary>True = show it. <paramref name="suppressed"/> = how many were dropped since the last shown one.</summary>
    public bool Allow(string key, out int suppressed)
    {
        var now = _now();
        var allowed = false;
        var dropped = 0;
        _seen.AddOrUpdate(key,
            _ => { allowed = true; return (now, 0); },
            (_, v) =>
            {
                if (now - v.Last >= window) { allowed = true; dropped = v.Suppressed; return (now, 0); }
                allowed = false; return (v.Last, v.Suppressed + 1);
            });
        suppressed = allowed ? dropped : 0;
        return allowed;
    }

    public static string WithSuppressed(string line, int suppressed) =>
        suppressed > 0 ? $"{line} (+{suppressed.ToString(CultureInfo.InvariantCulture)} similar hidden)" : line;
}
