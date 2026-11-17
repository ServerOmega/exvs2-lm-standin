using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Exvs2LmStandin.Discovery;

/// <summary>
/// Extra receive-only bind addresses needed to hear cab broadcasts.
/// Cabs announce to 255.255.255.255:49000 (and :48000). On Windows a socket bound to a
/// specific IP also receives broadcasts that arrive on that IP's adapter. On Linux/macOS it
/// does not: only sockets bound to 0.0.0.0 or to the broadcast address itself get them.
/// Binding a second socket to the broadcast address (instead of 0.0.0.0) keeps the stand-in
/// on its own IP, so it does not grab unicast traffic meant for another address on the host.
/// </summary>
public static class BroadcastBinding
{
    /// <param name="listen">The stand-in's own IPv4.</param>
    /// <param name="isWindows">Platform switch (tests pass both values).</param>
    /// <param name="mask">IPv4 netmask of <paramref name="listen"/>, if known (adds the subnet broadcast).</param>
    public static IReadOnlyList<IPAddress> ExtraReceiveAddresses(IPAddress listen, bool isWindows, IPAddress? mask)
    {
        if (isWindows) return Array.Empty<IPAddress>();
        if (listen.AddressFamily != AddressFamily.InterNetwork) return Array.Empty<IPAddress>();
        if (IPAddress.IsLoopback(listen) || listen.Equals(IPAddress.Any) || listen.Equals(IPAddress.Broadcast)) return Array.Empty<IPAddress>();
        var list = new List<IPAddress> { IPAddress.Broadcast };
        if (mask is not null && SubnetBroadcast(listen, mask) is { } sb && !sb.Equals(IPAddress.Broadcast) && !sb.Equals(listen)) list.Add(sb);
        return list;
    }

    /// <summary>Directed broadcast for an address and mask, e.g. 192.168.1.50/24 -> 192.168.1.255. Null for /31 and /32.</summary>
    public static IPAddress? SubnetBroadcast(IPAddress address, IPAddress mask)
    {
        var a = address.GetAddressBytes(); var m = mask.GetAddressBytes();
        if (a.Length != 4 || m.Length != 4) return null;
        var hostBits = 0;
        foreach (var b in m) hostBits += 8 - System.Numerics.BitOperations.PopCount((uint)b);
        if (hostBits < 2) return null;
        var r = new byte[4];
        for (var i = 0; i < 4; i++) r[i] = (byte)(a[i] | ~m[i]);
        return new IPAddress(r);
    }

    /// <summary>Netmask of a local IPv4 from the OS, or null if the address is not on this machine.</summary>
    public static IPAddress? LocalMask(IPAddress listen)
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                foreach (var u in nic.GetIPProperties().UnicastAddresses)
                    if (u.Address.Equals(listen)) return u.IPv4Mask;
        }
        catch { }
        return null;
    }
}
