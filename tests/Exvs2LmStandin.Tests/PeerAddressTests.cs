using System.Buffers.Binary;
using System.Net;
using Exvs2LmStandin.Lm;
using Exvs2LmStandin.Relay;
using Xunit;
using SimCab = Exvs2LmStandin.Tests.RelayEndToEndTests.SimCab;

namespace Exvs2LmStandin.Tests;

/// <summary>[2026-12-07, EXPERIMENTAL] Cabs on a shared LM told where another home's cabs are (peerAddress).</summary>
public class PeerAddressRewriteTests
{
    static readonly IPAddress Lan = IPAddress.Parse("192.168.1.20"), Pub = IPAddress.Parse("203.0.113.9");

    static byte[] Info3(IPAddress ip, uint port)
    {
        var r = new byte[240];
        BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(4), 3);
        ip.GetAddressBytes().CopyTo(r, PeerAddressRewrite.Info3Ip);
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(PeerAddressRewrite.Info3Port), port);
        r[200] = 0x5a; // something else in the message
        return r;
    }

    static IPEndPoint? ToPub(IPAddress ip, ushort port) => ip.Equals(Lan) ? new IPEndPoint(Pub, port) : null;

    [Fact]
    public void Info3_OtherHomesCab_GetsItsHomesAddress_RestUnchanged()
    {
        var p = Info3(Lan, 48005);
        var r = PeerAddressRewrite.Apply(2, p, ToPub);
        Assert.NotSame(p, r);
        Assert.Equal(Pub, new IPAddress(r.AsSpan(PeerAddressRewrite.Info3Ip, 4)));
        Assert.Equal(48005u, BinaryPrimitives.ReadUInt32LittleEndian(r.AsSpan(PeerAddressRewrite.Info3Port)));
        Assert.Equal(0x5a, r[200]);
        Assert.Equal(Lan, new IPAddress(p.AsSpan(PeerAddressRewrite.Info3Ip, 4))); // the original is never changed
    }

    [Fact]
    public void Info3_MappedPort_IsWritten()
    {
        var r = PeerAddressRewrite.Apply(2, Info3(Lan, 48005), (_, _) => new IPEndPoint(Pub, 50005));
        Assert.Equal(50005u, BinaryPrimitives.ReadUInt32LittleEndian(r.AsSpan(PeerAddressRewrite.Info3Port)));
    }

    [Fact]
    public void NoMapping_OrOtherMessages_SameArrayBack()
    {
        var own = Info3(IPAddress.Parse("192.168.1.21"), 48006);
        Assert.Same(own, PeerAddressRewrite.Apply(2, own, ToPub));
        var notUlg = Info3(Lan, 48005);
        Assert.Same(notUlg, PeerAddressRewrite.Apply(0, notUlg, ToPub));
        var reply = Info3(Lan, 48005); reply[6] = 1; // id 3 flag 1 is not the terminal info
        Assert.Same(reply, PeerAddressRewrite.Apply(2, reply, ToPub));
        var other = Info3(Lan, 48005); other[4] = 4;
        Assert.Same(other, PeerAddressRewrite.Apply(2, other, ToPub));
        var empty = Info3(IPAddress.Any, 0);
        Assert.Same(empty, PeerAddressRewrite.Apply(2, empty, (_, _) => new IPEndPoint(Pub, 1)));
        Assert.Same(Array.Empty<byte>(), PeerAddressRewrite.Apply(2, Array.Empty<byte>(), ToPub));
    }

    [Fact]
    public void Table9_OnlyListedRemoteRecordsChange()
    {
        var t = new byte[LmBootResponder.TerminalTableSize];
        BinaryPrimitives.WriteUInt16LittleEndian(t.AsSpan(4), 9);
        BinaryPrimitives.WriteUInt16LittleEndian(t.AsSpan(6), 1);
        void Slot(int k, uint id, IPAddress ip, uint port)
        {
            var s = LmBootResponder.Table9Slot0 + k * LmBootResponder.Table9SlotSize;
            BinaryPrimitives.WriteUInt32LittleEndian(t.AsSpan(s), id);
            ip.GetAddressBytes().CopyTo(t, s + PeerAddressRewrite.RecordIp);
            BinaryPrimitives.WriteUInt32LittleEndian(t.AsSpan(s + PeerAddressRewrite.RecordPort), port);
        }
        var own = IPAddress.Parse("192.168.1.21");
        Slot(0, 0x15026441, own, 48001);
        Slot(1, 0x14026445, Lan, 48005);
        Slot(2, 0x14026446, Lan, 48006); // past the count: not listed
        BinaryPrimitives.WriteUInt32LittleEndian(t.AsSpan(LmBootResponder.Table9Count), 2);
        var r = PeerAddressRewrite.Apply(2, t, ToPub);
        IPAddress At(byte[] b, int k) => new(b.AsSpan(LmBootResponder.Table9Slot0 + k * LmBootResponder.Table9SlotSize + PeerAddressRewrite.RecordIp, 4));
        Assert.Equal(own, At(r, 0));
        Assert.Equal(Pub, At(r, 1));
        Assert.Equal(Lan, At(r, 2));
        Assert.Equal(t.Length, r.Length);
    }

    [Theory]
    [InlineData("203.0.113.9", true)]
    [InlineData("::ffff:198.51.100.4", true)]
    [InlineData("8.8.8.8", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.20.0.1", false)]
    [InlineData("192.168.0.5", false)]
    [InlineData("100.70.1.1", false)]
    [InlineData("169.254.1.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("2001:db8::1", false)]
    public void PublicIPv4_OnlyAddressesAnotherHomeCanReach(string ip, bool reachable) =>
        Assert.Equal(reachable, PeerAddressRewrite.PublicIPv4(IPAddress.Parse(ip)) is not null);
}

public partial class MultiLmEndToEndTests
{
    [Theory]
    [InlineData("""{"lms":[{"id":"a","peerAddress":"public-experimental"}]}""", "shared-experimental")]
    [InlineData("""{"lms":[{"id":"a","sharing":"shared-experimental","peerAddress":"public"}]}""", "peerAddress")]
    public void Load_PeerAddress_RejectsBadUse(string json, string why)
    {
        var p = Path.Combine(Directory.CreateTempSubdirectory("lmcat").FullName, "lms.json");
        File.WriteAllText(p, json);
        Assert.Contains(why, Assert.Throws<ArgumentException>(() => LmCatalog.Load(p)).Message);
    }

    [Fact]
    public void Load_PeerAddress_DefaultLan_PublicOnSharedLm()
    {
        var p = Path.Combine(Directory.CreateTempSubdirectory("lmcat").FullName, "lms.json");
        File.WriteAllText(p, """{"lms":[{"id":"a"},{"id":"b","sharing":"shared-experimental","peerAddress":"public-experimental"}]}""");
        var c = LmCatalog.Load(p);
        Assert.Equal(PeerAddressMode.Lan, c.Find("a")!.PeerAddress);
        Assert.Equal(PeerAddressMode.PublicExperimental, c.Find("b")!.PeerAddress);
    }

    static byte[] Ulg9At(uint index, IPAddress cab, int port)
    {
        var p = Ulg9(index, cab);
        cab.GetAddressBytes().CopyTo(p, 32);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(48), (uint)port);
        return p;
    }

    static async Task<(IPAddress Ip, uint Port)> InfoAbout(SimCab c, uint index)
    {
        for (var i = 0; i < 200; i++)
        {
            foreach (var (_, m) in await c.WaitFor(0, 0))
                if (RelayEndToEndTests.Id(m) == (3, 0) && m.Payload.Length >= 56 && BinaryPrimitives.ReadUInt32LittleEndian(m.Payload.AsSpan(28)) == index)
                    return (new IPAddress(m.Payload.AsSpan(36, 4)), BinaryPrimitives.ReadUInt32LittleEndian(m.Payload.AsSpan(52)));
            await Task.Delay(10);
        }
        throw new Xunit.Sdk.XunitException($"no ULG 3 about terminal {index}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoHomes_SharedLm_PeerAddress_EachCabToldTheOtherHomesAddress(bool publicMode)
    {
        var net = NextIp();
        var catalog = new LmCatalog(new[]
        {
            new LmDefinition { Id = "casual", Name = "Casuals", Sharing = LmSharing.SharedExperimental, PeerAddress = publicMode ? PeerAddressMode.PublicExperimental : PeerAddressMode.Lan },
        });
        // Each "home" connects to the hub from its own address; stand-ins for their internet addresses.
        IPAddress? PublicOf(IPAddress? from) => from?.ToString() == net + "2" ? IPAddress.Parse("203.0.113.2") : from?.ToString() == net + "3" ? IPAddress.Parse("198.51.100.3") : null;
        await using var rig = Start(catalog, publicOf: PublicOf);
        var ra = await rig.Relay(net + "2", lm: "casual", id: "home-a", from: net + "2");
        var rb = await rig.Relay(net + "3", lm: "casual", id: "home-b", from: net + "3");
        await using var a = await Cab(ra, net + "2", net + "21", 3);
        await using var b = await Cab(rb, net + "3", net + "31", 5);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 2), rig.All());
        await RelayEndToEndTests.RegisterAsync(a, Ulg9At(2, IPAddress.Parse(net + "21"), 48003));
        await RelayEndToEndTests.RegisterAsync(b, Ulg9At(4, IPAddress.Parse(net + "31"), 48005));

        var aSeesB = await InfoAbout(a, 4); // fanned out to home A when B registered
        var bSeesA = await InfoAbout(b, 2); // B is told about the cab already there
        if (publicMode)
        {
            Assert.Equal((IPAddress.Parse("198.51.100.3"), 48005u), aSeesB);
            Assert.Equal((IPAddress.Parse("203.0.113.2"), 48003u), bSeesA);
        }
        else
        {
            Assert.Equal((IPAddress.Parse(net + "31"), 48005u), aSeesB);
            Assert.Equal((IPAddress.Parse(net + "21"), 48003u), bSeesA);
        }
    }

    [Fact]
    public async Task TwoHomes_PeerAddress_SameHomeCabs_KeepLanAddress()
    {
        var net = NextIp();
        var catalog = new LmCatalog(new[] { new LmDefinition { Id = "casual", Name = "Casuals", Sharing = LmSharing.SharedExperimental, PeerAddress = PeerAddressMode.PublicExperimental } });
        await using var rig = Start(catalog, publicOf: _ => IPAddress.Parse("203.0.113.2"));
        var ra = await rig.Relay(net + "2", lm: "casual", id: "home-a", from: net + "2");
        await using var a = await Cab(ra, net + "2", net + "21", 3);
        await using var a2 = await Cab(ra, net + "2", net + "22", 4);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 2), rig.All());
        await RelayEndToEndTests.RegisterAsync(a, Ulg9At(2, IPAddress.Parse(net + "21"), 48003));
        await RelayEndToEndTests.RegisterAsync(a2, Ulg9At(3, IPAddress.Parse(net + "22"), 48004));
        Assert.Equal((IPAddress.Parse(net + "22"), 48004u), await InfoAbout(a, 3));
        Assert.Equal((IPAddress.Parse(net + "21"), 48003u), await InfoAbout(a2, 2));
    }
}
