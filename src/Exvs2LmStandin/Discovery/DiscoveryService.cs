using System.Net;

namespace Exvs2LmStandin.Discovery;

/// <summary>
/// Builds LM-shaped announces and direct replies that match the real LM capture:
/// role 2, index 0, session port 48000, length/version/constants filled, and the
/// group value echoed from the cab (fallback configurable, 3 in our real-LM capture).
/// </summary>
public sealed class DiscoveryService
{
    public IPAddress AdvertiseAddress { get; }
    public ushort DiscoveryPort { get; }
    public ushort SessionPort { get; }
    public uint FallbackGroup { get; set; }

    /// <summary>Cabs this stand-in answers. Empty = every cab (default).</summary>
    public CabAllowList AllowedCabs { get; set; } = new();

    /// <summary>Group value last seen from a cab (null until one announces).</summary>
    public uint? LastCabGroup { get; private set; }

    public uint CurrentGroup => LastCabGroup ?? FallbackGroup;

    public DiscoveryService(IPAddress advertiseAddress, ushort port = DiscoveryPacket.DefaultPort,
        ushort sessionPort = DiscoveryPacket.LmSessionPort, uint fallbackGroup = 3)
    {
        AdvertiseAddress = advertiseAddress;
        DiscoveryPort = port;
        SessionPort = sessionPort;
        FallbackGroup = fallbackGroup;
    }

    /// <summary>Broadcast announce (flag 0).</summary>
    public DiscoveryPacket LocalAnnounce => Build(0, CurrentGroup);

    private DiscoveryPacket Build(uint flag, uint group) => new()
    {
        Address = AdvertiseAddress,
        Port = DiscoveryPort,
        Flag = flag,
        Group = group,
        Role = DiscoveryPacket.RoleLm,
        TerminalIndex = 0,
        SessionPort = SessionPort
    };

    /// <summary>
    /// Direct reply (flag 1) to a cab announce. Returns null for garbage, our own packets,
    /// or announces from another LM (role 2).
    /// </summary>
    public byte[]? TryBuildReply(ReadOnlySpan<byte> incoming) => TryBuildReply(incoming, out _);

    public byte[]? TryBuildReply(ReadOnlySpan<byte> incoming, out DiscoveryPacket? cab)
    {
        cab = null;
        // Our own announces are role 2 (IsLm). A cab announce from our own address is a real cab on this PC
        // sharing the LM address (single IP), so it gets a reply like any other cab.
        if (!DiscoveryPacket.TryParse(incoming, out var parsed) || parsed.IsLm)
        {
            return null;
        }

        if (!AllowedCabs.Allows(parsed.Address))
        {
            return null;
        }

        cab = parsed;
        var group = parsed.Group != 0 ? parsed.Group : FallbackGroup;
        LastCabGroup = group;
        return Build(1, group).ToBytes();
    }
}
