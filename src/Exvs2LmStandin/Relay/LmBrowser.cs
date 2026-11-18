using System.Globalization;

namespace Exvs2LmStandin.Relay;

/// <summary>Text for `relay list-lms` and `relay seats` (server-browser style). Never shows codes or IPs.</summary>
public static class LmBrowser
{
    public static IEnumerable<string> Table(IReadOnlyList<LmListing> list)
    {
        if (list.Count == 0) { yield return "No public LMs on this hub (or this relay's token may not join any)."; yield break; }
        yield return $"{"LM",-14} {"NAME",-22} {"CABS",-6} {"FREE",-5} {"SEATS TAKEN",-22} DESCRIPTION";
        foreach (var l in list)
        {
            var name = (l.Name + (l.IsDefault ? " *" : "") + (l.Shared ? " [shared]" : ""));
            yield return $"{Cut(l.Id, 14),-14} {Cut(name, 22),-22} {$"{l.Cabs}/{l.MaxCabs}",-6} {l.SeatsFree,-5} {Cut(Taken(l), 22),-22} {l.Description}";
        }
        yield return "* = the hub's default LM. Join one with: relay --lm ID ...   Seat map: relay seats --lm ID ...";
    }

    static string Taken(LmListing l)
    {
        var seats = (l.Seats ?? Array.Empty<SeatInfo>()).Where(s => s.Seat is not null).Select(s => s.Seat!.Value).Distinct().OrderBy(x => x).ToList();
        return seats.Count == 0 ? "-" : string.Join(",", seats);
    }

    public static IEnumerable<string> SeatMap(IReadOnlyList<LmListing> list, string? lmId)
    {
        var l = list.FirstOrDefault();
        if (l is null) { yield return $"LM '{lmId ?? "(default)"}' not found, not allowed for this relay, or wrong join code."; yield break; }
        var seats = l.Seats ?? Array.Empty<SeatInfo>();
        yield return $"LM '{l.Id}' ({l.Name}){(l.Shared ? " [shared: one store across homes]" : " [isolated: each home is its own store]")}: {l.Cabs}/{l.MaxCabs} cabs, {l.SeatsFree} free";
        for (var i = 1; i <= 16; i++)
        {
            var on = seats.Where(s => s.Seat == i).ToList();
            yield return on.Count == 0
                ? $"  seat {i,2}  free"
                : $"  seat {i,2}  TAKEN  {string.Join("; ", on.Select(s => $"{s.Relay} since {s.SinceUtc.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)}"))}";
        }
        foreach (var s in seats.Where(s => s.Seat is null))
            yield return $"  seat  ?  TAKEN  {s.Relay} since {s.SinceUtc.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)} (cab not on a standard seat port)";
        if (!l.Shared) yield return "  (isolated LM: the same seat number in two different homes is fine)";
    }

    /// <summary>`--json` output for the launcher's seat map: one line, versioned. The listing never holds codes or IPs.</summary>
    public static string Json(IReadOnlyList<LmListing> list, string relayId) =>
        System.Text.Json.JsonSerializer.Serialize(new { v = 1, ok = true, relayId = TunnelConnection.Safe(relayId), lms = list });

    public static string JsonError(string error, string message) =>
        System.Text.Json.JsonSerializer.Serialize(new { v = 1, ok = false, error, message });

    static string Cut(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "~";
}
