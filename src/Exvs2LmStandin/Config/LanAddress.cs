using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Exvs2LmStandin.Config;

/// <summary>Picks the PC's primary LAN IPv4 for <c>"listen": "auto"</c>.</summary>
public static class LanAddress
{
    public sealed record Candidate(string Interface, IPAddress Address, bool HasGateway, bool IsUp, bool IsLoopbackOrTunnel, int Order);

    /// <summary>
    /// Rules, in order: interface up, not loopback/tunnel, IPv4, not link-local (169.254),
    /// then prefer an interface with a default gateway, then a private (RFC 1918) address,
    /// then the OS order (the first address listed on an adapter is its primary one).
    /// Extra aliases on the same adapter (e.g. a second IP added for a real LM) are listed
    /// after the primary, so they are not picked.
    /// </summary>
    public static IPAddress? Pick(IEnumerable<Candidate> candidates) =>
        candidates
            .Where(c => c.IsUp && !c.IsLoopbackOrTunnel && c.Address.AddressFamily == AddressFamily.InterNetwork)
            .Where(c => !IsLinkLocal(c.Address) && !IPAddress.IsLoopback(c.Address))
            .OrderByDescending(c => c.HasGateway)
            .ThenByDescending(c => IsPrivate(c.Address))
            .ThenBy(c => c.Order)
            .Select(c => c.Address)
            .FirstOrDefault();

    public static IPAddress? PickPrimary() => Pick(Enumerate());

    /// <summary>
    /// Adapters a beginner could mean: up, IPv4, not loopback/tunnel/link-local, private (LAN) address.
    /// Ordered like <see cref="Pick"/> (gateway first), so item 0 is what "auto" would choose.
    /// </summary>
    public static IEnumerable<Candidate> Qualifying(IEnumerable<Candidate> candidates) =>
        candidates
            .Where(c => c.IsUp && !c.IsLoopbackOrTunnel && c.Address.AddressFamily == AddressFamily.InterNetwork)
            .Where(c => !IsLinkLocal(c.Address) && !IPAddress.IsLoopback(c.Address) && IsPrivate(c.Address))
            .Where(c => !c.Interface.StartsWith("docker", StringComparison.OrdinalIgnoreCase) && !c.Interface.StartsWith("br-", StringComparison.Ordinal) && !c.Interface.StartsWith("veth", StringComparison.Ordinal))
            .OrderByDescending(c => c.HasGateway)
            .ThenBy(c => c.Order)
            .GroupBy(c => c.Address).Select(g => g.First());

    public static IEnumerable<Candidate> Enumerate()
    {
        var order = 0;
        NetworkInterface[] nics;
        try { nics = NetworkInterface.GetAllNetworkInterfaces(); } catch { yield break; }
        foreach (var nic in nics)
        {
            IPInterfaceProperties props;
            try { props = nic.GetIPProperties(); } catch { continue; }
            var gw = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            var skip = nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel;
            foreach (var u in props.UnicastAddresses)
                yield return new Candidate(nic.Name, u.Address, gw, nic.OperationalStatus == OperationalStatus.Up, skip, order++);
        }
    }

    public static bool IsLinkLocal(IPAddress a) { var b = a.GetAddressBytes(); return b.Length == 4 && b[0] == 169 && b[1] == 254; }

    public static bool IsPrivate(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return b.Length == 4 && (b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168));
    }
}
