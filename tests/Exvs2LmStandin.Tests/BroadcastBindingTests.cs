using System.Net;
using Exvs2LmStandin.Discovery;
using Xunit;

namespace Exvs2LmStandin.Tests;

public class BroadcastBindingTests
{
    static IPAddress A(string s) => IPAddress.Parse(s);

    [Fact]
    public void Windows_NeedsNoExtraSockets() =>
        Assert.Empty(BroadcastBinding.ExtraReceiveAddresses(A("192.168.1.50"), isWindows: true, A("255.255.255.0")));

    [Fact]
    public void Linux_AddsLimitedAndSubnetBroadcast()
    {
        var r = BroadcastBinding.ExtraReceiveAddresses(A("192.168.1.50"), isWindows: false, A("255.255.255.0"));
        Assert.Equal(new[] { A("255.255.255.255"), A("192.168.1.255") }, r);
    }

    [Fact]
    public void Linux_UnknownMask_OnlyLimitedBroadcast() =>
        Assert.Equal(new[] { IPAddress.Broadcast }, BroadcastBinding.ExtraReceiveAddresses(A("10.0.0.5"), false, null));

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("255.255.255.255")]
    public void Linux_LoopbackAnyOrBroadcastListen_NoExtras(string listen) =>
        Assert.Empty(BroadcastBinding.ExtraReceiveAddresses(A(listen), false, A("255.0.0.0")));

    [Theory]
    [InlineData("192.168.1.50", "255.255.255.0", "192.168.1.255")]
    [InlineData("10.10.0.3", "255.255.0.0", "10.10.255.255")]
    [InlineData("172.16.5.9", "255.255.255.248", "172.16.5.15")]
    [InlineData("10.0.0.1", "255.255.255.254", null)]
    [InlineData("10.0.0.1", "255.255.255.255", null)]
    public void SubnetBroadcast_Computes(string addr, string mask, string? expected) =>
        Assert.Equal(expected is null ? null : A(expected), BroadcastBinding.SubnetBroadcast(A(addr), A(mask)));

    [Fact]
    public void LocalMask_UnknownAddress_IsNull() =>
        Assert.Null(BroadcastBinding.LocalMask(A("203.0.113.77")));

    [Fact]
    public void LocalMask_Loopback_Is8() =>
        Assert.Equal(A("255.0.0.0"), BroadcastBinding.LocalMask(IPAddress.Loopback));
}
