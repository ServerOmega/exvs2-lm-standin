using System.Net;

namespace Exvs2LmStandin.Discovery;

/// <summary>
/// Optional list of cab IPv4 addresses the stand-in serves. Empty = serve every cab
/// (the original behavior). Used to keep the stand-in from answering a cab that should
/// pair with a different (real) LM on the same PC or LAN.
/// </summary>
public sealed class CabAllowList
{
    private readonly HashSet<IPAddress> _allowed = new();

    public bool IsEmpty => _allowed.Count == 0;
    public IReadOnlyCollection<IPAddress> Addresses => _allowed;

    public CabAllowList() { }

    public CabAllowList(IEnumerable<IPAddress> addresses)
    {
        foreach (var a in addresses) _allowed.Add(Normalize(a));
    }

    /// <summary>Parses "a.b.c.d,e.f.g.h" (commas, semicolons or spaces). Throws on a bad entry.</summary>
    public static CabAllowList Parse(string? spec)
    {
        var list = new CabAllowList();
        if (string.IsNullOrWhiteSpace(spec)) return list;
        foreach (var part in spec.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Split('.').Length != 4 || !IPAddress.TryParse(part, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                throw new FormatException($"--allow-cab: '{part}' is not an IPv4 address");
            list._allowed.Add(ip);
        }
        return list;
    }

    public void Add(IPAddress address) => _allowed.Add(Normalize(address));

    public bool Allows(IPAddress address) => IsEmpty || _allowed.Contains(Normalize(address));

    private static IPAddress Normalize(IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;

    public override string ToString() => IsEmpty ? "any" : string.Join(',', _allowed);
}
