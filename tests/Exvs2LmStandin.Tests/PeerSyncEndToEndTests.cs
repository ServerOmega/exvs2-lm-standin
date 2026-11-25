using System.Buffers.Binary;
using System.Net;
using Exvs2LmStandin.Relay;
using Xunit;
using SimCab = Exvs2LmStandin.Tests.RelayEndToEndTests.SimCab;

namespace Exvs2LmStandin.Tests;

/// <summary>GAPS-20261124 G1/G4 through a relay and the hub (fake terminal ids).</summary>
public partial class MultiLmEndToEndTests
{
    const uint FakeA = 0x99026444, FakeB = 0x99026445;

    static byte[] HelloAs(uint id)
    {
        var h = (byte[])Hello.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(28), id);
        return h;
    }

    static byte[] Ctl13(uint id)
    {
        var p = new byte[48];
        BinaryPrimitives.WriteUInt32LittleEndian(p, 48);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4), 13);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(28), id);
        return p;
    }

    static bool IsNotice(CabMessage m, uint mark, uint id) =>
        m.Kind == 0 && m.Payload.Length == 40 && BinaryPrimitives.ReadUInt32LittleEndian(m.Payload.AsSpan(16)) == mark
        && BinaryPrimitives.ReadUInt32LittleEndian(m.Payload.AsSpan(24)) == id;

    static async Task<SimCab> CabAs(RelayNode relay, string relayIp, string cabIp, int seat, uint id)
    {
        var c = new SimCab(new IPEndPoint(IPAddress.Parse(relayIp), relay.SessionPort), new IPEndPoint(IPAddress.Parse(cabIp), 48000 + seat));
        await c.ConnectAsync();
        await c.SendAsync(0, HelloAs(id));
        Assert.Single(await c.WaitFor(1));
        return c;
    }

    [Fact]
    public async Task PeerSync_HubSendsTheNewcomerToTheOtherCab_AndRelayTellsItWhenACabGoesQuiet()
    {
        var net = NextIp();
        await using var rig = Start(Catalog(peerSync: true));
        var r = await rig.Relay(net + "1", lm: "casual", idleSeconds: 1, idleHoldMs: 5_000, peerSync: true);
        var a = await CabAs(r, net + "1", net + "11", 4, FakeA);
        await using var b = await CabAs(r, net + "1", net + "12", 5, FakeB);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 2), rig.All());

        await a.SendAsync(0, Ctl13(FakeA));
        await b.SendAsync(0, Ctl13(FakeB));
        // a hears b's join. Neither cab sent its ULG 9 yet, so both are still joining: [a, b, LM] (official order:
        // joining terminals, LM, then the others)
        Assert.True(await Until(async () => (await a.WaitFor(99, 50)).Any(x => IsNotice(x.M, 0x0020E310, FakeB)), 3000), rig.All());
        var list = (await a.WaitFor(99, 50)).Where(x => x.M.Kind == 0 && x.M.Payload.Length == 40 && BinaryPrimitives.ReadUInt32LittleEndian(x.M.Payload.AsSpan(16)) == 0x0020E310)
            .Select(x => BinaryPrimitives.ReadUInt32LittleEndian(x.M.Payload.AsSpan(24))).ToList();
        Assert.Equal(new[] { FakeA, LmIdOf(net + "1"), FakeA, FakeB, LmIdOf(net + "1") }, list);

        await a.DisposeAsync();
        Assert.True(await Until(() => rig.Logged("left (no packets for 1 s)"), 4000), rig.All());
        Assert.True(await Until(async () => (await b.WaitFor(99, 50)).Any(x => IsNotice(x.M, 0x0020E340, FakeA)), 3000), rig.All());
        Assert.Equal(1, (await b.WaitFor(99, 50)).Count(x => IsNotice(x.M, 0x0020E340, FakeA)));
    }

    [Fact]
    public async Task PeerSync_SharedLm_OtherRelayHearsAQuietCabLeft_WithoutWaitingForTheSeatHold()
    {
        var net = NextIp();
        await using var rig = Start(Catalog(LmSharing.SharedExperimental, peerSync: true));
        var ra = await rig.Relay(net + "2", lm: "casual", id: "home-a", idleSeconds: 1, idleHoldMs: 30_000, peerSync: true);
        var rb = await rig.Relay(net + "3", lm: "casual", id: "home-b", peerSync: true);
        var a = await CabAs(ra, net + "2", net + "21", 4, FakeA);
        await using var b = await CabAs(rb, net + "3", net + "31", 5, FakeB);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 2), rig.All());
        await a.SendAsync(0, Ctl13(FakeA));
        await b.SendAsync(0, Ctl13(FakeB));
        Assert.True(await Until(async () => (await b.WaitFor(99, 50)).Any(x => IsNotice(x.M, 0x0020E310, FakeA)), 3000), rig.All());

        await a.DisposeAsync();
        Assert.True(await Until(() => rig.Logged("left (no packets for 1 s)"), 4000), rig.All());
        // well before the 30 s hold ends: presence left at once, the seat is still held (no CabDown yet)
        Assert.True(await Until(async () => (await b.WaitFor(99, 50)).Any(x => IsNotice(x.M, 0x0020E340, FakeA)), 3000), rig.All());
        Assert.Equal(2, rig.Hub.CabsOn("casual"));
        Assert.Equal(1, (await b.WaitFor(99, 50)).Count(x => IsNotice(x.M, 0x0020E340, FakeA)));
    }
}
