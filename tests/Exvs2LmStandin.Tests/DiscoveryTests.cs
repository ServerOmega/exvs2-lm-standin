using System.Net;
using Exvs2LmStandin.Discovery;

namespace Exvs2LmStandin.Tests;

public class DiscoveryTests
{
    [Fact]
    public void RoundTrip_LoopbackAnnounce()
    {
        var packet = new DiscoveryPacket { Address = IPAddress.Parse("127.0.0.1"), Port = 49000 };
        var bytes = packet.ToBytes();
        Assert.Equal(DiscoveryPacket.PacketLength, bytes.Length);
        Assert.True(DiscoveryPacket.TryParse(bytes, out var parsed));
        Assert.Equal(IPAddress.Parse("127.0.0.1"), parsed.Address);
        Assert.Equal((ushort)49000, parsed.Port);
    }

    [Fact]
    public void TryParse_RejectsWrongLength()
    {
        Assert.False(DiscoveryPacket.TryParse(new byte[10], out _));
    }

    [Fact]
    public void TryParse_RejectsWrongTag()
    {
        var data = new DiscoveryPacket { Address = IPAddress.Loopback }.ToBytes();
        data[0] ^= 0xFF;
        Assert.False(DiscoveryPacket.TryParse(data, out _));
    }

    [Fact]
    public void Service_RepliesToValidAnnounce()
    {
        var service = new DiscoveryService(IPAddress.Parse("10.0.0.1"));
        var incoming = new DiscoveryPacket { Address = IPAddress.Parse("10.0.0.2"), Port = 49000 }.ToBytes();
        var reply = service.TryBuildReply(incoming);
        Assert.NotNull(reply);
        Assert.True(DiscoveryPacket.TryParse(reply, out var parsed));
        Assert.Equal(IPAddress.Parse("10.0.0.1"), parsed.Address);
    }

    [Fact]
    public void Service_IgnoresGarbage()
    {
        var service = new DiscoveryService(IPAddress.Loopback);
        Assert.Null(service.TryBuildReply(new byte[] { 1, 2, 3, 4 }));
    }
}

public class DiscoveryLayoutTests
{
    // Cab announce captured 2026-11-17 (cab 192.168.1.69, PCB index 3), first 82 bytes; rest zero.
    private const string CabHex = "33A00100C0A8014568BF00000000000014010000010000000D001E0033A001000000000000000000000000000000000001000000000000000100030000000000C0A8014500000000000000000000000084BB";
    // Real LM direct reply captured 2026-11-14 (LM 192.168.1.245, group 3).
    private const string RealLmReplyHex = "33a00100c0a801f568bf00000100000014010000010000000d001e0033a001000000000000000000000000000000000003000000000000000200000000000000c0a801f500000000000000000000000080bb";

    private static byte[] Pad(string hex)
    {
        var b = new byte[DiscoveryPacket.PacketLength];
        Convert.FromHexString(hex).CopyTo(b, 0);
        return b;
    }

    [Fact]
    public void Parses_CabAnnounceFields()
    {
        Assert.True(DiscoveryPacket.TryParse(Pad(CabHex), out var p));
        Assert.Equal(IPAddress.Parse("192.168.1.69"), p.Address);
        Assert.Equal((ushort)49000, p.Port);
        Assert.Equal(0u, p.Flag);
        Assert.Equal(1u, p.Group);
        Assert.True(p.IsClient);
        Assert.Equal((ushort)3, p.TerminalIndex);
        Assert.Equal((ushort)48004, p.SessionPort);
    }

    [Fact]
    public void Reply_MatchesRealLmByteForByte_WhenGroupMatches()
    {
        var service = new DiscoveryService(IPAddress.Parse("192.168.1.245"));
        var cab = Pad(CabHex);
        cab[DiscoveryPacket.GroupOffset] = 3; // real capture: cab and LM both had group 3
        var reply = service.TryBuildReply(cab);
        Assert.NotNull(reply);
        Assert.Equal(Pad(RealLmReplyHex), reply);
    }

    [Fact]
    public void Reply_EchoesCabGroup()
    {
        var service = new DiscoveryService(IPAddress.Parse("192.168.1.245"), fallbackGroup: 3);
        var reply = service.TryBuildReply(Pad(CabHex), out var cab);
        Assert.NotNull(cab);
        Assert.True(DiscoveryPacket.TryParse(reply, out var p));
        Assert.Equal(1u, p.Group);
        Assert.Equal(1u, p.Flag);
        Assert.True(p.IsLm);
        Assert.Equal((ushort)48000, p.SessionPort);
        Assert.Equal(1u, service.CurrentGroup);
    }

    [Fact]
    public void Announce_UsesFallbackGroupUntilCabSeen()
    {
        var service = new DiscoveryService(IPAddress.Parse("192.168.1.245"), fallbackGroup: 3);
        var bytes = service.LocalAnnounce.ToBytes();
        Assert.True(DiscoveryPacket.TryParse(bytes, out var p));
        Assert.Equal(0u, p.Flag);
        Assert.Equal(3u, p.Group);
        Assert.True(p.IsLm);
    }

    [Fact]
    public void Reply_IgnoresOtherLmsAndSelf()
    {
        var service = new DiscoveryService(IPAddress.Parse("192.168.1.245"));
        Assert.Null(service.TryBuildReply(Pad(RealLmReplyHex)));
        var self = service.LocalAnnounce.ToBytes();
        Assert.Null(service.TryBuildReply(self));
    }
}
