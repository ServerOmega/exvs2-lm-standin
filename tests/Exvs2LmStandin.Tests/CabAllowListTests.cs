using System.Net;
using Exvs2LmStandin.Discovery;

namespace Exvs2LmStandin.Tests;

public class CabAllowListTests
{
    private static byte[] CabAnnounce(string ip) =>
        new DiscoveryPacket { Address = IPAddress.Parse(ip), Port = 49000, Group = 3, Role = 1, TerminalIndex = 1 }.ToBytes();

    [Fact]
    public void Empty_AllowsEveryCab()
    {
        var list = CabAllowList.Parse(null);
        Assert.True(list.IsEmpty);
        Assert.True(list.Allows(IPAddress.Parse("192.168.1.72")));
        Assert.Equal("any", list.ToString());
    }

    [Fact]
    public void Parse_AcceptsCommaSemicolonSpace()
    {
        var list = CabAllowList.Parse("192.168.1.69, 192.168.1.73;192.168.1.71");
        Assert.True(list.Allows(IPAddress.Parse("192.168.1.69")));
        Assert.True(list.Allows(IPAddress.Parse("192.168.1.73")));
        Assert.True(list.Allows(IPAddress.Parse("192.168.1.71")));
        Assert.False(list.Allows(IPAddress.Parse("192.168.1.72")));
        Assert.False(list.Allows(IPAddress.Parse("10.10.0.2")));
    }

    [Fact]
    public void Allows_MappedIpv6()
    {
        var list = CabAllowList.Parse("192.168.1.69");
        Assert.True(list.Allows(IPAddress.Parse("192.168.1.69").MapToIPv6()));
    }

    [Theory]
    [InlineData("192.168.1")]
    [InlineData("::1")]
    [InlineData("cab4")]
    public void Parse_RejectsBadEntries(string spec)
    {
        Assert.Throws<FormatException>(() => CabAllowList.Parse(spec));
    }

    [Fact]
    public void Service_IgnoresCabNotInList()
    {
        var service = new DiscoveryService(IPAddress.Parse("192.168.1.245"))
        {
            AllowedCabs = CabAllowList.Parse("192.168.1.69,192.168.1.73,192.168.1.71")
        };
        Assert.Null(service.TryBuildReply(CabAnnounce("192.168.1.72"), out var cab));
        Assert.Null(cab);
        Assert.Null(service.LastCabGroup);
        Assert.Null(service.TryBuildReply(CabAnnounce("10.10.0.2")));
    }

    [Fact]
    public void Service_RepliesToListedCab()
    {
        var service = new DiscoveryService(IPAddress.Parse("192.168.1.245"))
        {
            AllowedCabs = CabAllowList.Parse("192.168.1.69")
        };
        var reply = service.TryBuildReply(CabAnnounce("192.168.1.69"), out var cab);
        Assert.NotNull(reply);
        Assert.NotNull(cab);
        Assert.True(DiscoveryPacket.TryParse(reply, out var parsed));
        Assert.Equal(1u, parsed.Flag);
        Assert.Equal(IPAddress.Parse("192.168.1.245"), parsed.Address);
    }

    [Fact]
    public void Service_DefaultStillAnswersAnyCab()
    {
        var service = new DiscoveryService(IPAddress.Parse("192.168.1.245"));
        Assert.NotNull(service.TryBuildReply(CabAnnounce("192.168.1.72")));
    }
}
