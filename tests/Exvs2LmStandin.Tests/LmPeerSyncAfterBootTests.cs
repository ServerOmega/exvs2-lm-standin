using System.Buffers.Binary;
using System.Net;
using Exvs2LmStandin.Lm;
using Xunit;

namespace Exvs2LmStandin.Tests;

/// <summary>[2026-11-25 22:10 PT] Peer sync announced after boot: every cab boots like the first one (which always
/// booted live) and is told about the others, and they about it, only after its ULG 22. Fake ids and addresses.</summary>
public class LmPeerSyncAfterBootTests
{
    const uint A = 0x99026441, B = 0x99026442;
    static readonly IPAddress LmIp = IPAddress.Parse("192.168.1.245");
    static readonly byte[] Tail = { 1, 2, 3, 4, 5, 6, 7, 8 };
    static uint U(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o));
    static void W(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), v);
    static ushort Id(byte[] b) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(4));

    static LmBootResponder Cab(LmTerminalHub hub) =>
        new(LmIp, now: () => DateTimeOffset.FromUnixTimeSeconds(1_800_000_000)) { Terminals = hub, PeerSync = true, AnnounceAfterBoot = true };

    static byte[] Ctl(ushort type, uint id)
    {
        var p = new byte[48];
        W(p, 0, 48); BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4), type);
        W(p, 28, id); Tail.CopyTo(p, 40);
        return p;
    }

    static byte[] Ulg(ushort id, int len, uint cab, Action<byte[]>? fill = null)
    {
        var p = new byte[len];
        W(p, 0, (uint)len); BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4), id);
        W(p, 24, cab); fill?.Invoke(p); Tail.CopyTo(p, len - 8);
        return p;
    }

    static byte[] Terminal9(uint cab, uint index) => Ulg(9, 64, cab, p => { W(p, 28, index); W(p, 32, 0x0A01A8C0u + (index << 24)); W(p, 48, 48000 + index); });

    static byte[] OwnList(uint cab)
    {
        var p = new byte[128];
        W(p, 0, 2); W(p, 8, cab); W(p, 20, cab); W(p, 24, 0xFFFFFFFF); W(p, 28, 0xFFFFFFFF);
        for (var o = 32; o < 128; o += 8) { W(p, o, (uint)(o / 8)); W(p, o + 4, 0x101u); }
        return p;
    }

    static uint[] PeerIds(IEnumerable<LmOutbound> outs) =>
        outs.Where(o => o.Kind == 0 && U(o.Payload, 16) == 0x0020E310).Select(o => U(o.Payload, 24)).ToArray();

    sealed record Booting(IReadOnlyList<LmOutbound> Ctl13, IReadOnlyList<LmOutbound> Ulg9, IReadOnlyList<LmOutbound> Clock);

    static Booting BootUntilVersion(LmBootResponder r, uint id, uint index)
    {
        r.OnControl(Ctl(2, id));
        var c13 = r.OnControl(Ctl(13, id));
        var u9 = r.OnUlg(Terminal9(id, index));
        var clock = r.OnClock(OwnList(id));
        return new(c13, u9, clock);
    }

    static IReadOnlyList<LmOutbound> Version22(LmBootResponder r, uint id) => r.OnUlg(Ulg(22, 88, id));

    [Fact]
    public void A_cab_booting_after_another_boots_exactly_like_a_lone_cab()
    {
        var hub = new LmTerminalHub();
        var a = Cab(hub); BootUntilVersion(a, A, 0); Version22(a, A);
        var b = Cab(hub);
        var s = BootUntilVersion(b, B, 1);
        Assert.Equal(new[] { B, a.LmId }, PeerIds(s.Ctl13));
        Assert.DoesNotContain(s.Ctl13, o => o.ToOthers);
        Assert.DoesNotContain(s.Ulg9, o => o.ToOthers);
        var table = s.Ulg9.Single(o => o.Kind == 2 && Id(o.Payload) == 9 && !o.ToOthers).Payload;
        Assert.Equal(B, U(table, LmBootResponder.Table9Slot0));
        var aBytes = BitConverter.GetBytes(A);
        Assert.True(table.AsSpan().IndexOf(aBytes) < 0); // the earlier cab is not in the newcomer's table
        Assert.Empty(s.Clock); // its own list is kept, not relayed, until it booted
        Assert.False(b.Booted);
        Assert.True(a.Booted);
    }

    [Fact]
    public void On_its_version_report_the_newcomer_and_the_booted_cabs_are_told_about_each_other()
    {
        var hub = new LmTerminalHub();
        var a = Cab(hub); BootUntilVersion(a, A, 0); Version22(a, A);
        var b = Cab(hub); BootUntilVersion(b, B, 1);
        var outs = Version22(b, B);
        Assert.Equal(22, Id(outs[0].Payload)); // the 22 reply first, the delayed 15 push last
        Assert.Equal(15, Id(outs[^1].Payload));
        var self = outs.Where(o => !o.ToOthers).ToList();
        var others = outs.Where(o => o.ToOthers).ToList();
        Assert.All(others, o => Assert.True(o.BootedOnly));
        Assert.Equal(new[] { B, b.LmId, A }, PeerIds(self));
        Assert.Equal(new[] { B, b.LmId, A }, PeerIds(others));
        Assert.All(outs.Where(o => o.Kind == 0), o => Assert.Equal(LmBootResponder.RequestContext, o.Payload[^8..]));
        Assert.Contains(self, o => o.Kind == 2 && Id(o.Payload) == 3 && U(o.Payload, 12) == A);
        Assert.Contains(others, o => o.Kind == 2 && Id(o.Payload) == 3 && U(o.Payload, 12) == B);
        var toB = Assert.Single(self, o => o.Kind == 4).Payload;
        Assert.Equal(A, U(toB, 20)); Assert.Equal(b.LmId, U(toB, 12));
        var toA = Assert.Single(others, o => o.Kind == 4).Payload;
        Assert.Equal(B, U(toA, 20)); Assert.Equal(b.LmId, U(toA, 12));
        Assert.True(b.Booted);
        // Once booted, a later own list is relayed straight away (to booted cabs only), and a second 22 announces nothing.
        Assert.True(Assert.Single(b.OnClock(OwnList(B))).BootedOnly);
        Assert.Equal(2, Version22(b, B).Count);
    }

    [Fact]
    public void A_lone_cab_and_a_rebooted_cab()
    {
        var hub = new LmTerminalHub();
        var a = Cab(hub); BootUntilVersion(a, A, 0);
        Assert.Equal(2, Version22(a, A).Count); // nobody else booted: just the 22 reply and the 15 push
        Assert.True(a.Booted);
        a.OnControl(Ctl(2, A)); // hello again: joining again, announced again after its next 22
        Assert.False(a.Booted);
    }

    [Fact]
    public void Off_by_default_so_the_official_mesh_is_unchanged()
    {
        var hub = new LmTerminalHub();
        var r = new LmBootResponder(LmIp) { Terminals = hub, PeerSync = true };
        Assert.False(r.AnnounceAfterBoot);
        r.OnControl(Ctl(13, A));
        Assert.Contains(r.OnUlg(Terminal9(A, 0)), o => o.ToOthers && Id(o.Payload) == 3);
    }

    // [2026-11-28] A cab still booting (Proton/Gamescope boots slowly) must hear nothing about the other cabs: the card entry,
    // prepare and state spreads of a booted cab are relayed to booted cabs only, like the peer list and ULG 3.
    static byte[] Card11(uint cab) => Ulg(11, 80, cab, p => System.Text.Encoding.ASCII.GetBytes("0123456789ABCDEF0123456789ABCDEF").CopyTo(p, 28));
    static byte[] Prepare12(uint cab) => Ulg(12, 160, cab, p => { });

    [Fact]
    public void A_booted_cabs_spreads_and_leave_notices_go_to_booted_cabs_only()
    {
        var hub = new LmTerminalHub();
        var a = Cab(hub); BootUntilVersion(a, A, 0); Version22(a, A);
        var spreads = new List<LmOutbound>();
        spreads.AddRange(a.OnUlg(Card11(A)));
        spreads.AddRange(a.OnUlg(Prepare12(A)));
        spreads.AddRange(a.OnUlg(Ulg(8, 56, A, p => p[28] = 2)));
        var relays = spreads.Where(o => o.ToOthers).ToList();
        Assert.Equal(3, relays.Count);
        Assert.All(relays, o => Assert.True(o.BootedOnly));
        Assert.Equal(new ushort[] { 5, 6, 4 }, relays.Select(o => Id(o.Payload)).ToArray());
    }

    [Fact]
    public void With_the_deferral_off_the_spreads_still_reach_every_cab()
    {
        var hub = new LmTerminalHub();
        var r = new LmBootResponder(LmIp) { Terminals = hub, PeerSync = true };
        r.OnControl(Ctl(13, A)); r.OnUlg(Terminal9(A, 0));
        Assert.All(r.OnUlg(Card11(A)).Where(o => o.ToOthers), o => Assert.False(o.BootedOnly));
        Assert.All(r.OnUlg(Prepare12(A)).Where(o => o.ToOthers), o => Assert.False(o.BootedOnly));
    }
}
