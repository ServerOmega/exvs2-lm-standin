using System.Buffers.Binary;
using System.Net;
using Exvs2LmStandin.Config;
using Exvs2LmStandin.Lm;
using Exvs2LmStandin.Relay;
using Xunit;

namespace Exvs2LmStandin.Tests;

/// <summary>
/// GAPS-20261124 G1/G2/G4/G5: the store terminal sync (peer list, live 9r table, cab-left notice) and the clock mesh,
/// against the shapes the official LM sent through the pass-through on 2026-11-24. Every id, name and chip string
/// here is fake.
/// </summary>
public class LmPeerSyncTests
{
    const uint A = 0x99026441, B = 0x99026442, C = 0x99026443; // fake terminal ids (seats 1-3)
    static readonly IPAddress LmIp = IPAddress.Parse("192.168.1.245");
    static readonly byte[] Tail = { 0x40, 0x01, 0x11, 0x22, 0xF6, 0x7F, 0, 0 };
    static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    static uint U(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o));
    static void W(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), v);
    static ushort Id(byte[] b) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(4));

    static LmBootResponder Cab(LmTerminalHub? hub, bool lan = false) =>
        new(LmIp, now: () => Now) { Terminals = hub, LanMatching = lan };

    static byte[] Ctl(ushort type, uint id, int idAt = 28)
    {
        var p = new byte[48];
        W(p, 0, 48); BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4), type);
        W(p, idAt, id);
        Tail.CopyTo(p, 40);
        return p;
    }

    static byte[] Ulg(ushort id, int len, uint cab, Action<byte[]>? fill = null)
    {
        var p = new byte[len];
        W(p, 0, (uint)len); BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4), id);
        W(p, 24, cab);
        fill?.Invoke(p);
        Tail.CopyTo(p, len - 8);
        return p;
    }

    static byte[] Terminal9(uint cab, uint index) => Ulg(9, 64, cab, p => { W(p, 28, index); W(p, 32, 0x0A01A8C0u + (index << 24)); W(p, 48, 48000 + index); });

    static void Boot(LmBootResponder r, uint id, uint index)
    {
        r.OnControl(Ctl(2, id));
        r.OnControl(Ctl(13, id));
        r.OnUlg(Terminal9(id, index));
    }

    static uint[] PeerIds(IEnumerable<LmOutbound> outs) =>
        outs.Where(o => o.Kind == 0 && U(o.Payload, 16) == 0x0020E310).Select(o => U(o.Payload, 24)).ToArray();

    // ---------- G1 peer list ----------

    [Fact]
    public void Off_ctl13_is_the_old_requester_only_list()
    {
        var r = Cab(null);
        r.OnControl(Ctl(2, A));
        var outs = r.OnControl(Ctl(13, A));
        Assert.Equal(3, outs.Count);
        Assert.All(outs, o => Assert.False(o.ToOthers));
        Assert.Equal(new[] { A, r.LmId }, PeerIds(outs));
    }

    [Fact]
    public void Ctl13_sends_every_cab_newcomer_lm_then_the_others_in_join_order()
    {
        var hub = new LmTerminalHub();
        var a = Cab(hub); var b = Cab(hub); var c = Cab(hub);
        Boot(a, A, 0); Boot(b, B, 1);
        c.OnControl(Ctl(2, C));
        var outs = c.OnControl(Ctl(13, C));

        var own = outs.Where(o => !o.ToOthers).ToList();
        Assert.Equal(new[] { C, c.LmId, A, B }, PeerIds(own));
        Assert.Equal(13, Id(own[^1].Payload));                       // list first, then the 13 reply
        Assert.Equal(new[] { C, c.LmId, A, B }, PeerIds(outs.Where(o => o.ToOthers))); // the same list to every other cab
        Assert.All(outs.Where(o => o.Kind == 0 && U(o.Payload, 16) == 0x0020E310), o => Assert.Equal(40, o.Payload.Length));
        Assert.Equal(new[] { A, B, C }, hub.Ids());
    }

    // ---------- G4 cab-left notice ----------

    [Fact]
    public void Exit_and_save_tells_the_others_before_the_reply_and_leaves_the_table()
    {
        var hub = new LmTerminalHub();
        var a = Cab(hub); var b = Cab(hub);
        Boot(a, A, 0); Boot(b, B, 1);
        var outs = a.OnControl(Ctl(3, A, idAt: 24));
        Assert.Equal(3, outs.Count);
        Assert.False(outs[0].ToOthers);
        Assert.True(outs[1].ToOthers);
        Assert.Equal(outs[0].Payload, outs[1].Payload);
        Assert.Equal(0x0020E340u, U(outs[1].Payload, 16));
        Assert.Equal(A, U(outs[1].Payload, 24));
        Assert.Equal(0x1E0u, U(outs[1].Payload, 12));                 // as on 2026-11-24
        Assert.Equal((3, 1), (Id(outs[2].Payload), (int)BinaryPrimitives.ReadUInt16LittleEndian(outs[2].Payload.AsSpan(6))));
        Assert.Equal(new[] { B }, hub.Ids());
        Assert.Null(a.LinkLost());                                     // already told; no second notice

        Boot(a, A, 0);                                                 // rejoin: appended at the end
        Assert.Equal(new[] { B, A }, hub.Ids());
    }

    [Fact]
    public void Off_exit_and_save_is_unchanged()
    {
        var r = Cab(null);
        var outs = r.OnControl(Ctl(3, A, idAt: 24));
        Assert.Equal(2, outs.Count);
        Assert.All(outs, o => Assert.False(o.ToOthers));
        Assert.Equal(0x27Eu, U(outs[0].Payload, 12));
        Assert.Null(r.LinkLost());
    }

    [Fact]
    public void Link_lost_notice_once_and_only_by_the_current_owner()
    {
        var hub = new LmTerminalHub();
        var a = Cab(hub); var b = Cab(hub);
        Boot(a, A, 0); Boot(b, B, 1);
        var o = a.LinkLost();
        Assert.NotNull(o);
        Assert.True(o!.ToOthers);
        Assert.Equal(40, o.Payload.Length);
        Assert.Equal(0x0020E340u, U(o.Payload, 16));
        Assert.Equal(A, U(o.Payload, 24));
        Assert.Null(a.LinkLost());
        Assert.Equal(new[] { B }, hub.Ids());

        // The same cab on a new link (new responder) took the id over: the old link going quiet says nothing.
        var a2 = Cab(hub);
        Boot(a2, A, 0);
        Assert.Null(a.LinkLost()); // the old responder owned A before a2 took it over
        var stale = Cab(hub);
        Assert.Null(stale.LinkLost());
        Assert.Equal(new[] { B, A }, hub.Ids());
    }

    // ---------- G2 live terminal table ----------

    static byte[] Card11(uint cab) => Ulg(11, 80, cab, p => System.Text.Encoding.ASCII.GetBytes("0123456789ABCDEF0123456789ABCDEF").CopyTo(p, 28));
    static byte[] Prepare12(uint cab) => Ulg(12, 160, cab, p =>
    {
        System.Text.Encoding.ASCII.GetBytes("FakePilot").CopyTo(p, 36);
        W(p, 108, 1); W(p, 112, 0x12345678); W(p, 116, 2); W(p, 120, 0x10); W(p, 124, 1); W(p, 128, 2);
    });

    [Fact]
    public void Table9_lists_every_terminal_in_join_order_with_the_card_entry()
    {
        // [2026-11-29, EXV-43] The slots are the LM's records: the values come from the cab's own messages (status 2,
        // ULG 11, ULG 12, status 8) the way the official LM stores them, not fixed capture values.
        var hub = new LmTerminalHub();
        var a = Cab(hub); var b = Cab(hub);
        Boot(a, A, 0);
        a.OnUlg(Ulg(8, 56, A, p => { p[28] = 2; W(p, 32, 1); }));    // status 2 (1, 0): +36 = 1
        a.OnUlg(Card11(A));
        a.OnUlg(Ulg(12, 160, A, p =>
        {
            System.Text.Encoding.ASCII.GetBytes("FakePilot").CopyTo(p, 36);
            W(p, 32, 1); W(p, 100, 1); W(p, 104, 2);
            W(p, 108, 1); W(p, 112, 0x12345678); W(p, 116, 2); W(p, 120, 0x10); W(p, 124, 1); W(p, 128, 2);
        }));
        a.OnUlg(Ulg(8, 56, A, p => p[28] = 8));                      // in a match (a0 = 0)
        b.OnControl(Ctl(2, B)); b.OnControl(Ctl(13, B));
        var t = b.OnUlg(Terminal9(B, 1)).Single(o => Id(o.Payload) == 9).Payload;

        Assert.Equal(3688, t.Length);
        Assert.Equal(0u, U(t, 12));                                     // result 0
        Assert.Equal(2u, U(t, 3280));                                   // two slots
        Assert.Equal(0u, U(t, 3668));                                   // no teams
        // slot 0 = A with its card
        Assert.Equal(A, U(t, 16)); Assert.Equal(0u, U(t, 20)); Assert.Equal(0x0A01A8C0u, U(t, 28)); Assert.Equal(48000u, U(t, 44));
        foreach (var (off, v) in new[] { (8, 0u), (32, 1u), (36, 1u), (40, 0u), (44, 1u), (48, 0u), (52, 0xFFFFFFFFu), (56, 2u), (164, 1u) }) Assert.Equal(v, U(t, 16 + off));
        Assert.Equal(new byte[] { 0, 1, 0 }, t[(16 + 60)..(16 + 63)]); // +61 prepare flag, +62 0 in a match
        Assert.Equal("FakePilot\0", System.Text.Encoding.ASCII.GetString(t, 16 + 63, 10));
        Assert.Equal("0123456789ABCDEF0123456789ABCDEF\0", System.Text.Encoding.ASCII.GetString(t, 16 + 127, 33));
        Assert.Equal(0x12345678u, U(t, 16 + 168)); Assert.Equal(0x10u, U(t, 16 + 176)); Assert.Equal(2u, U(t, 16 + 184));
        // slot 1 = B, no card
        var s1 = 16 + 204;
        Assert.Equal(B, U(t, s1)); Assert.Equal(1u, U(t, s1 + 4)); Assert.Equal(48001u, U(t, s1 + 28));
        Assert.Equal(0xFFFFFFFFu, U(t, s1 + 52)); Assert.Equal(0x00010000u, U(t, s1 + 60));
        Assert.Equal(0u, U(t, s1 + 32));
        Assert.NotEqual((uint)Now.ToUnixTimeSeconds(), U(t, 220));     // unix time only while one terminal is listed
        Assert.Equal(Tail, t[^8..]);
        // empty slots keep the template bytes
        var tpl = LmBootSettings.TemplateTerminalTable9();
        Assert.Equal(tpl[(16 + 204 * 2)..(16 + 204 * 3)], t[(16 + 204 * 2)..(16 + 204 * 3)]);
    }

    [Fact]
    public void Table9_alone_matches_the_old_fields_and_sets_the_time()
    {
        var hub = new LmTerminalHub();
        var a = Cab(hub);
        a.OnControl(Ctl(2, A)); a.OnControl(Ctl(13, A));
        var t = a.OnUlg(Terminal9(A, 0)).Single(o => Id(o.Payload) == 9).Payload;
        Assert.Equal(A, U(t, 16));
        Assert.Equal((uint)Now.ToUnixTimeSeconds(), U(t, 220));
        Assert.Equal(0x00010000u, U(t, 16 + 60));
    }

    [Fact]
    public void Off_table9_is_the_old_template_patch()
    {
        var r = Cab(null);
        var req = Terminal9(A, 0);
        var t = r.OnUlg(req).Single(o => Id(o.Payload) == 9).Payload;
        var old = Cab(null).TerminalTable9(req, A, 0, U(req, 32), U(req, 48));
        Assert.Equal(old, t);
        Assert.Equal((uint)Now.ToUnixTimeSeconds(), U(t, 220));
    }

    [Fact]
    public void Reboot_drops_the_record_until_the_cab_registers_again()
    {
        // [2026-11-29, EXV-43] The official LM drops a terminal's record when its session ends; the cab registers again
        // with ULG 9. The join list (ctl 13 order) keeps its place.
        var hub = new LmTerminalHub();
        var a = Cab(hub); var b = Cab(hub);
        Boot(a, A, 0); a.OnUlg(Card11(A)); a.OnUlg(Prepare12(A));
        Boot(b, B, 1);
        a.OnControl(Ctl(2, A));
        var t = b.OnUlg(Terminal9(B, 1)).Single(o => Id(o.Payload) == 9).Payload;
        Assert.Equal(B, U(t, 16));
        Assert.Equal(1u, U(t, 3280));
        Assert.Equal(new[] { A, B }, hub.Ids());
        a.OnUlg(Terminal9(A, 0));
        t = b.OnUlg(Terminal9(B, 1)).Single(o => Id(o.Payload) == 9).Payload;
        Assert.Equal(new[] { A, B }, new[] { U(t, 16), U(t, 16 + 204) });
        Assert.Equal(0u, U(t, 16 + 32));                              // no prepare after the reboot
    }

    // ---------- G5 clock mesh (lanMatching) ----------

    static byte[] Probe(uint target)
    {
        var p = new byte[24];
        W(p, 0, 0x750FB000); W(p, 4, 0x13E); W(p, 12, target); W(p, 16, 0x750FB080); W(p, 20, 0x13E);
        return p;
    }

    static byte[] OwnList(uint cab)
    {
        var p = new byte[128];
        W(p, 0, 2); W(p, 8, cab); W(p, 20, cab); W(p, 24, 0xFFFFFFFF); W(p, 28, 0xFFFFFFFF);
        for (var o = 32; o < 128; o += 8) { W(p, o, (uint)(o / 8)); W(p, o + 4, 0x100u + (uint)o); }
        return p;
    }

    [Theory]
    [InlineData(120)]
    [InlineData(128)]
    public void Clock_mesh_relays_a_cabs_list_and_answers_probes_for_it(int length)
    {
        var hub = new LmTerminalHub();
        var a = Cab(hub, lan: true); var b = Cab(hub, lan: true);
        Boot(a, A, 0); Boot(b, B, 1);

        var list = OwnList(B)[..length];
        var fwd = Assert.Single(b.OnClock(list));
        Assert.True(fwd.ToOthers);
        Assert.Equal(length, fwd.Payload.Length);
        Assert.Equal(b.LmId, U(fwd.Payload, 12));
        Assert.Equal(list[16..], fwd.Payload[16..]);
        Assert.Equal(list[..12], fwd.Payload[..12]);

        var reply = Assert.Single(a.OnClock(Probe(B)));
        Assert.False(reply.ToOthers);
        Assert.Equal(length, reply.Payload.Length);
        Assert.Equal(2, reply.Payload[0] & 0xFF);
        Assert.Equal(0u, U(reply.Payload, 12));
        Assert.Equal(B, U(reply.Payload, 20));
        Assert.Equal(Probe(B)[16..24], reply.Payload[24..32]);
        Assert.Equal(U(reply.Payload, 4), U(reply.Payload, 36));
        Assert.Equal(list[40..], reply.Payload[40..]);

        Assert.Equal(40, Assert.Single(a.OnClock(Probe(A))).Payload.Length); // self: the 40 B answer as before
        // The LM itself: this LM's own list (id, port 48000, 192.168.1.245): 11 entries, 128 B, the same entries as the
        // official LM at .245 (11/17). The pass-through LM's 120 B answer named that LM (10.245.0.2), not ours.
        var lm = Assert.Single(a.OnClock(Probe(a.LmId))).Payload;
        Assert.Equal(128, lm.Length);
        Assert.Equal(11u, U(lm, 32));
        Assert.Equal(2, lm[0] & 0xFF);
        Assert.Equal(a.LmId, U(lm, 20));
        Assert.Equal(Probe(a.LmId)[16..24], lm[24..32]);
        Assert.Equal(U(lm, 4), U(lm, 36));
        Assert.Equal(Entries(At245), lm[40..]);
    }

    // ---------- [2026-11-25 16:43 PT] the LM's own clock list and the ctl 0 request context ----------

    // Entries (index, value) of the official LM's own list in the two captures (not ids of any cab).
    static readonly (uint, uint)[] At245 = { (0, 0x101), (4, 0x140), (5, 0x164), (6, 0x102), (7, 0x1F5), (8, 0x180), (9, 0x1BB),
        (0x10, 0x1C0), (0x11, 0x1A8), (0x12, 0x101), (0x13, 0x1F5) };
    static readonly (uint, uint)[] Pass = { (0, 0x101), (4, 0x18A), (5, 0x1B0), (6, 0x101), (7, 0x102), (8, 0x180), (9, 0x1BB),
        (0x10, 0x10A), (0x11, 0x1F5), (0x13, 0x102) };
    static byte[] Entries((uint, uint)[] e)
    {
        var b = new byte[8 * e.Length];
        for (var k = 0; k < e.Length; k++) { W(b, 8 * k, e[k].Item1); W(b, 8 * k + 4, e[k].Item2); }
        return b;
    }

    [Fact]
    public void Lm_clock_list_matches_both_official_lms()
    {
        // 11/17: official LM at 192.168.1.245 (id f5026440): 11 entries, 128 B (LmTemplates.ClockListReply128).
        var at245 = LmBootResponder.LmClockList(0xF5026440, IPAddress.Parse("192.168.1.245"), 48000);
        Assert.Equal(128, at245.Length);
        Assert.Equal(11u, U(at245, 32));
        Assert.Equal(Entries(At245), at245[40..]);
        // 11/24 pass-through: the official LM (id 0201b08a) at 10.245.0.2: the 0 octet is left out, 10 entries, 120 B.
        var pass = LmBootResponder.LmClockList(0x0201B08A, IPAddress.Parse("10.245.0.2"), 48000);
        Assert.Equal(120, pass.Length);
        Assert.Equal(10u, U(pass, 32));
        Assert.Equal(Entries(Pass), pass[40..]);
    }

    [Fact]
    public void Peer_sync_on_ctl0_requests_carry_a_nonzero_context_like_the_official_lm()
    {
        var hub = new LmTerminalHub();
        var a = Cab(hub); var b = Cab(hub);
        Boot(a, A, 0);
        b.OnControl(Ctl(2, B));
        var outs = b.OnControl(Ctl(13, B));
        var reqs = outs.Where(o => o.Kind == 0 && U(o.Payload, 16) == 0x0020E310).ToList();
        Assert.Equal(6, reqs.Count); // [B, LM, A] to B and to the others
        Assert.All(reqs, o => Assert.Equal(LmBootResponder.RequestContext, o.Payload[32..40]));
        Assert.NotEqual(new byte[8], LmBootResponder.RequestContext);
        // The 13 reply still echoes the cab's own tail.
        Assert.Equal(Tail, outs.Single(o => Id(o.Payload) == 13).Payload[^8..]);
        // The cab's ctl 0/1 answer (echoes the context, +12 = 1) needs no reply.
        var ack = new byte[32]; W(ack, 0, 32); BinaryPrimitives.WriteUInt16LittleEndian(ack.AsSpan(6), 1); W(ack, 12, 1);
        LmBootResponder.RequestContext.CopyTo(ack, 24);
        Assert.Empty(b.OnControl(ack));
        // Cab-left notices (exit, link lost) carry it too.
        var exit = b.OnControl(Ctl(3, B, idAt: 24));
        Assert.Contains(exit, o => U(o.Payload, 16) == 0x0020E340);
        Assert.All(exit.Where(o => U(o.Payload, 16) == 0x0020E340), o => Assert.Equal(LmBootResponder.RequestContext, o.Payload[32..40]));
        Assert.Equal(LmBootResponder.RequestContext, a.LinkLost()!.Payload[32..40]);
    }

    [Fact]
    public void Peer_sync_on_ctl0_requests_and_ulg_pushes_share_one_context()
    {
        // Official LM: the same 8 bytes end its ctl 0 requests and its ULG 3 pushes (the cab echoes them back).
        var hub = new LmTerminalHub();
        var a = Cab(hub);
        a.OnControl(Ctl(2, A));
        var req = a.OnControl(Ctl(13, A)).First(o => o.Kind == 0 && U(o.Payload, 16) == 0x0020E310).Payload;
        var push = a.OnUlg(Terminal9(A, 0)).First(o => o.Kind == 2 && Id(o.Payload) == 3).Payload;
        Assert.Equal(push[^8..], req[^8..]);
        Assert.NotEqual(new byte[8], req[^8..]);
    }

    [Fact]
    public void Peer_sync_off_ctl0_requests_keep_the_old_zero_tail()
    {
        var r = Cab(null);
        r.OnControl(Ctl(2, A));
        var outs = r.OnControl(Ctl(13, A));
        Assert.All(outs.Where(o => U(o.Payload, 16) == 0x0020E310), o => Assert.Equal(new byte[8], o.Payload[32..40]));
        var exit = r.OnControl(Ctl(3, A, idAt: 24));
        Assert.All(exit.Where(o => U(o.Payload, 16) == 0x0020E340), o => Assert.Equal(new byte[8], o.Payload[32..40]));
    }

    [Fact]
    public void Clock_mesh_off_keeps_the_old_answers()
    {
        // Peer sync off (a list attached anyway): the old answers, no relay.
        var hub = new LmTerminalHub();
        LmBootResponder R() => new(LmIp, now: () => Now) { Terminals = hub, PeerSync = false };
        var a = R(); var b = R();
        Boot(a, A, 0); Boot(b, B, 1);
        Assert.Empty(b.OnClock(OwnList(B)));
        Assert.Equal(40, Assert.Single(a.OnClock(Probe(B))).Payload.Length);
    }

    // ---------- [2026-11-25] the clock mesh comes with peer sync (black screens on cabs 2-4) ----------
    // Pass-through 2026-11-24 (official LM, 4 cabs): after its 9r the joining cab probes itself, the LM and every earlier
    // cab, and sends ULG 22 only once they are answered. The official LM answers the probe for another cab with that
    // cab's own list (128 B), or 40 B before it has one and then relays the list when it comes. With peerSync on and
    // lanMatching off the stand-in gave 40 B and dropped the lists: cabs 2-4 sent ULG 10 again after 5 s and went black.

    static LmApplication App(LmBootSettings s, LmTerminalHub? hub) => new(LmIp, now: () => Now, bootSettings: s, terminals: hub);

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public void Peer_sync_on_joining_cab_gets_the_official_boot_and_its_probes_answered(bool? lanMatching)
    {
        var on = new LmBootSettings { PeerSync = true, LanMatching = lanMatching };
        var hub = LmApplication.NewTerminalsFor(on);
        var a = App(on, hub); var b = App(on, hub);
        a.Handle(0, Ctl(2, A), out _, out _); Boot(a, A, 0);
        var relayA = Assert.Single(a.Handle(4, OwnList(A), out _, out _));
        Assert.True(relayA.ToOthers);

        // ctl 13: the peer list [newcomer, LM, earlier cabs], each also to the others, then the 13 reply.
        b.Handle(0, Ctl(2, B), out _, out _);
        var ctl = b.Handle(0, Ctl(13, B), out _, out _);
        Assert.Equal(new[] { B, b.LmId, A }, PeerIds(ctl.Where(o => !o.ToOthers)));
        Assert.Equal(new[] { B, b.LmId, A }, PeerIds(ctl.Where(o => o.ToOthers)));

        // ULG 9 (official, peerSync on): push 3 for the newcomer (to it and the others), then the 9r. No id 3 for the
        // earlier cabs: the newcomer learns them from the peer list, the 9r and the probe answers.
        var reg = b.Handle(2, Terminal9(B, 1), out _, out _);
        Assert.Equal(new[] { 3, 3, 9 }, reg.Select(o => (int)Id(o.Payload)).ToArray());
        Assert.Equal(B, U(reg[0].Payload, 24));
        Assert.False(reg[0].ToOthers);
        Assert.True(reg[1].ToOthers);
        Assert.Equal(B, U(reg[1].Payload, 12));
        Assert.Equal(new[] { A, B }, Table9Ids(reg.Single(o => Id(o.Payload) == 9).Payload));

        // The probes it sends next: itself 40 B, the LM 128 B (its own list at .245), cab A = A's own list with the probe's echo.
        Assert.Equal(40, Assert.Single(b.Handle(4, Probe(B), out _, out _)).Payload.Length);
        Assert.Equal(128, Assert.Single(b.Handle(4, Probe(b.LmId), out _, out _)).Payload.Length);
        var forA = Assert.Single(b.Handle(4, Probe(A), out _, out _));
        Assert.False(forA.ToOthers);
        Assert.Equal(128, forA.Payload.Length);
        Assert.Equal(2, forA.Payload[0] & 0xFF);
        Assert.Equal(0u, U(forA.Payload, 12));
        Assert.Equal(A, U(forA.Payload, 20));
        Assert.Equal(Probe(A)[16..24], forA.Payload[24..32]);
        Assert.Equal(OwnList(A)[40..], forA.Payload[40..]);

        // Its own list goes to the earlier cabs, +12 = the LM id.
        var relayB = Assert.Single(b.Handle(4, OwnList(B), out _, out _));
        Assert.True(relayB.ToOthers);
        Assert.Equal(b.LmId, U(relayB.Payload, 12));
        Assert.Equal(B, U(relayB.Payload, 20));
    }

    [Fact]
    public void Peer_sync_on_probe_before_the_other_cab_has_a_list_gets_40_then_the_list_is_relayed()
    {
        // Official 22:15:07: cab 1's probe for the newcomer got 40 B (.174), the newcomer's list followed (.241).
        var on = new LmBootSettings { PeerSync = true };
        var hub = LmApplication.NewTerminalsFor(on);
        var a = App(on, hub); var b = App(on, hub);
        Boot(a, A, 0); Boot(b, B, 1);
        Assert.Equal(40, Assert.Single(a.Handle(4, Probe(B), out _, out _)).Payload.Length);
        Assert.True(Assert.Single(b.Handle(4, OwnList(B), out _, out _)).ToOthers);
        Assert.Equal(128, Assert.Single(a.Handle(4, Probe(B), out _, out _)).Payload.Length);
    }

    [Fact]
    public void Peer_sync_on_re_registration_keeps_one_slot_per_cab()
    {
        // The 5 s retry (ULG 10/16/17/9 again on the same link) must not add the cab twice.
        var on = new LmBootSettings { PeerSync = true };
        var hub = LmApplication.NewTerminalsFor(on);
        var a = App(on, hub); var b = App(on, hub);
        Boot(a, A, 0); Boot(b, B, 1);
        var again = b.Handle(2, Terminal9(B, 1), out _, out _).Single(o => Id(o.Payload) == 9).Payload;
        Assert.Equal(new[] { A, B }, Table9Ids(again));
        Assert.Equal(new[] { A, B }, hub!.Ids());
    }

    [Fact]
    public void Lan_matching_flag_changes_no_clock_reply_now()
    {
        byte[][] Run(bool? lan)
        {
            var s = new LmBootSettings { PeerSync = true, LanMatching = lan };
            var hub = LmApplication.NewTerminalsFor(s);
            var a = App(s, hub); var b = App(s, hub);
            Boot(a, A, 0); a.Handle(4, OwnList(A), out _, out _); Boot(b, B, 1);
            return new[] { Probe(B), Probe(b.LmId), Probe(A), OwnList(B) }
                .Select(p => Assert.Single(b.Handle(4, p, out _, out _)).Payload).ToArray();
        }
        var off = Run(null); var on = Run(true);
        for (var i = 0; i < off.Length; i++)
        {
            Assert.Equal(off[i].Length, on[i].Length);
            Assert.Equal(off[i][12..], on[i][12..]); // the first words are the LM clock, which moves
        }
    }

    // ---------- [2026-11-25] in-store team list: each cab only saw the cabs that joined after it ----------
    // Pass-through 2026-11-24: a cab's own list sometimes carries 2 in each entry value's second byte (cab 1 at 22:14:59,
    // cab 3 at 22:19:50 and 22:25:11). The official LM relays that list to the others as is, but every probe answer it
    // gives for that cab has 1 there (22:15:07/14/23, 22:19:57, 22:25:11). The stand-in answered with the 2 copy, so
    // a joining cab never listed the earlier cabs, while the earlier cabs (relay path) did list it.

    static byte[] OwnListMarked(uint cab, int length, byte mark)
    {
        var p = new byte[length];
        W(p, 0, 2); W(p, 8, cab); W(p, 20, cab); W(p, 24, 0xFFFFFFFF); W(p, 28, 0xFFFFFFFF);
        W(p, 32, (uint)((length - 40) / 8)); W(p, 36, 0x123);
        var o = 40;
        foreach (var (i, v) in new (uint, byte)[] { (0, 0), (4, 0x11), (5, 0x22), (6, 0x33), (7, 0x44), (8, 0x55), (9, 0x66),
                     (0x10, 10), (0x11, 0), (0x12, 0), (0x13, 1) })
        {
            if (o + 8 > length) break;
            W(p, o, i); W(p, o + 4, v | ((uint)mark << 8)); o += 8;
        }
        return p;
    }

    [Theory]
    [InlineData(128)]
    [InlineData(120)]
    public void Peer_sync_on_probe_answer_for_an_earlier_cab_has_every_entry_marked_1(int length)
    {
        var on = new LmBootSettings { PeerSync = true };
        var hub = LmApplication.NewTerminalsFor(on);
        var a = App(on, hub); var b = App(on, hub); var c = App(on, hub);
        Boot(a, A, 0);
        var listA = OwnListMarked(A, length, 2);
        var relay = Assert.Single(a.Handle(4, listA, out _, out _));
        Assert.Equal(listA[16..], relay.Payload[16..]); // relayed as is (2 kept), +12 = LM id

        foreach (var (app, id, idx) in new[] { (b, B, 1u), (c, C, 2u) })
        {
            Boot(app, id, idx);
            var r = Assert.Single(app.Handle(4, Probe(A), out _, out _)).Payload;
            Assert.Equal(length, r.Length);
            Assert.Equal(A, U(r, 20));
            for (var o = 40; o + 8 <= length; o += 8)
            {
                Assert.Equal(U(listA, o), U(r, o));                         // index unchanged
                Assert.Equal(listA[o + 4], r[o + 4]);                       // value byte unchanged
                Assert.Equal(1, r[o + 5]);                                  // marked 1 like the official LM
                Assert.Equal(listA[(o + 6)..(o + 8)], r[(o + 6)..(o + 8)]);
            }
        }
        Assert.Equal(2, hub!.ClockListOf(A)![45]); // the kept copy is the cab's own; only the answer is marked
    }

    [Fact]
    public void Peer_sync_on_four_cabs_one_at_a_time_each_newcomer_gets_every_earlier_cab_marked_1()
    {
        // The live order (Client, LM, cabs 1-4 one by one), every cab sending its list with 2: each newcomer probes
        // the earlier cabs and must get all of them with 1, the earlier cabs get its list relayed as is.
        var on = new LmBootSettings { PeerSync = true };
        var hub = LmApplication.NewTerminalsFor(on);
        var ids = new[] { A, B, C, D };
        var apps = ids.Select(_ => App(on, hub)).ToArray();
        for (var k = 0; k < 4; k++)
        {
            Boot(apps[k], ids[k], (uint)k);
            for (var e = 0; e < k; e++)
            {
                var r = Assert.Single(apps[k].Handle(4, Probe(ids[e]), out _, out _)).Payload;
                Assert.Equal(128, r.Length);
                Assert.Equal(ids[e], U(r, 20));
                for (var o = 44; o < 128; o += 8) Assert.Equal(1, r[o + 1]);
            }
            var relay = Assert.Single(apps[k].Handle(4, OwnListMarked(ids[k], 128, 2), out _, out _));
            Assert.True(relay.ToOthers);
            Assert.Equal(2, relay.Payload[45]);
        }
    }

    // ---------- [2026-11-25] in-store team list: a joining cab was never told about the earlier ones ----------
    // Live 15:13 PT (3e8fac1 Client, bootSettings null so peerSync off): each ULG 9 still relayed id 3 for the new
    // cab to the others, so cab 1 listed 2-4, cab 2 listed 3-4, cab 3 listed 4 and cab 4 listed nobody. The official
    // LM also only relays id 3 for the newcomer, but it also gives the newcomer a full 9r and probe answers (peerSync).
    // With peerSync off the 9r stays the one-cab template; the stand-in now also sends the newcomer id 3 for every
    // cab already listed, in join order.

    static IReadOnlyList<LmOutbound> Register(LmBootResponder r, uint id, uint index)
    {
        r.OnControl(Ctl(2, id));
        r.OnControl(Ctl(13, id));
        return r.OnUlg(Terminal9(id, index));
    }

    static uint[] Id3Self(IEnumerable<LmOutbound> outs) =>
        outs.Where(o => o.Kind == 2 && Id(o.Payload) == 3 && !o.ToOthers).Select(o => U(o.Payload, 12)).ToArray();

    [Fact]
    public void Peer_sync_off_ulg9_still_tells_the_newcomer_about_every_earlier_cab()
    {
        var hub = new LmTerminalHub();
        LmBootResponder R() => new(LmIp, now: () => Now) { Terminals = hub, PeerSync = false };
        var ids = new[] { A, B, C, D };
        var apps = ids.Select(_ => R()).ToArray();
        for (var k = 0; k < 4; k++)
        {
            var outs = Register(apps[k], ids[k], (uint)k);
            Assert.Contains(outs, o => o.ToOthers && o.Kind == 2 && Id(o.Payload) == 3 && U(o.Payload, 12) == ids[k]);
            // itself is pushed first, then earlier cabs in join order.
            var self = Id3Self(outs);
            Assert.Equal(ids[k], self[0]);
            Assert.Equal(ids.Take(k).ToArray(), self.Skip(1).ToArray());
            for (var e = 0; e < k; e++)
            {
                var p = outs.Single(o => o.Kind == 2 && Id(o.Payload) == 3 && !o.ToOthers && U(o.Payload, 12) == ids[e]).Payload;
                Assert.Equal((uint)e, U(p, 28)); // index
            }
            var table = outs.Single(o => o.Kind == 2 && Id(o.Payload) == 9).Payload;
            Assert.Equal(Template9(ids[k], (uint)k), table);
        }
    }

    [Fact]
    public void Host_default_settings_keep_the_mesh_off_but_still_track_cabs_for_id3()
    {
        // Client local mode with bootSettings null: must not turn the mesh on just because a tracking hub is attached.
        var hub = LmApplication.NewTrackingHub();
        var boot = new LmBootSettings { PeerSync = false };
        var a = App(boot, hub); var b = App(boot, hub);
        a.Handle(0, Ctl(2, A), out _, out _);
        a.Handle(0, Ctl(13, A), out _, out _);
        a.Handle(2, Terminal9(A, 0), out _, out _);
        b.Handle(0, Ctl(2, B), out _, out _);
        var ctl = b.Handle(0, Ctl(13, B), out _, out _);
        Assert.Equal(new[] { B, b.LmId }, PeerIds(ctl)); // requester-only list; mesh off
        var reg = b.Handle(2, Terminal9(B, 1), out _, out _);
        Assert.Equal(new[] { B, A }, Id3Self(reg));
        var table = reg.Single(o => Id(o.Payload) == 9).Payload;
        Assert.Equal(Template9(B, 1), table);
    }

    [Fact]
    public void Invalid_clock_lists_are_not_forwarded_or_cached()
    {
        var hub = new LmTerminalHub(); var a = Cab(hub, true); Boot(a, A, 0);
        Assert.Empty(a.OnClock(OwnList(B))); // cannot claim another terminal's list
        var invalid = OwnList(A); W(invalid, 24, 0);
        Assert.Empty(a.OnClock(invalid));
        Assert.Null(hub.ClockListOf(A));
    }

    [Fact]
    public void Occupied_slots_override_settings_mirror_and_serial_patch()
    {
        var hub = new LmTerminalHub(); var a = Cab(hub); var b = Cab(hub);
        Boot(a, A, 0); Boot(b, B, 1);
        a.BootSettings = new LmBootSettings { TotalConnectionNum = 16 };
        var t = a.TerminalTable9(Terminal9(A, 0), A, 0, 0, 0);
        Assert.Equal(B, U(t, 220)); Assert.Equal(0x0B01A8C0u, U(t, 232)); // B's ip, not the settings mirror's totalConnectionNum
        var c = Cab(hub); Boot(c, C, 2);
        var d = Cab(hub); Boot(d, 0x99026444, 3);
        t = a.TerminalTable9(Terminal9(A, 0), A, 0, 0, 0);
        Assert.Equal(3u, U(t, 16 + 204 * 3 + 4)); // index 3, not a serial overwrite
        Assert.Equal(0u, U(t, 780)); // occupied slot 3 is not patched with serial bytes
    }

    // ---------- settings ----------

    [Fact]
    public void Settings_default_peer_sync_on_lan_matching_off()
    {
        Assert.True(LmBootSettings.PeerSyncFor(null));
        Assert.True(LmBootSettings.PeerSyncFor(new LmBootSettings()));
        Assert.True(new LmBootSettings().PeerSyncOn);
        Assert.False(LmBootSettings.PeerSyncFor(new LmBootSettings { PeerSync = false }));
        Assert.False(LmBootSettings.LanMatchingFor(null));
        Assert.NotNull(LmTerminalHub.For(null));
        Assert.NotNull(LmApplication.NewTerminalsFor(null));
        Assert.NotNull(LmApplication.NewTerminalsFor(new LmBootSettings()));
        Assert.Null(LmTerminalHub.For(new LmBootSettings { PeerSync = false }));
        Assert.Null(LmApplication.NewTerminalsFor(new LmBootSettings { PeerSync = false }));
        Assert.NotNull(LmApplication.NewTerminalsFor(new LmBootSettings { PeerSync = true }));
        Assert.False(LmBootSettings.LanMatchingFor(new LmBootSettings { LanMatching = true, PeerSync = false }));
        Assert.Contains(new LmBootSettings { LanMatching = true, PeerSync = false }.Validate(), e => e.Contains("lanMatching"));
        var s = new LmBootSettings { LanMatching = true };
        Assert.False(s.IsEmpty);
        Assert.Equal("lanMatching=on", s.Summary());
        Assert.True(s.Clone().LanMatching);
        // no bytes of their own in 10r/9r
        var b10 = LmBootSettings.TemplateBootInfo10(); s.ApplyTo10(b10);
        Assert.Equal(LmBootSettings.TemplateBootInfo10(), b10);
    }

    [Fact]
    public void Cli_sets_peer_sync_and_lan_matching()
    {
        var c = new StandinConfig();
        Assert.Empty(CommandLine.Apply(c, new[] { "--lm-peer-sync", "off", "--lan-matching", "on" }));
        Assert.False(c.LmSettings!.PeerSync); // --lm-peer-sync off stores explicit false
        Assert.False(LmBootSettings.PeerSyncFor(c.LmSettings));
        Assert.True(c.LmSettings.LanMatching);
        Assert.True(CommandLine.Overrides(new[] { "--lan-matching", "on" }, "lmSettings"));
        Assert.Contains(CommandLine.Apply(new StandinConfig(), new[] { "--lan-matching", "maybe" }), e => e.Contains("on or off"));
    }

    [Fact]
    public void Json_round_trip_keeps_the_flags()
    {
        var s = System.Text.Json.JsonSerializer.Deserialize<LmBootSettings>("{\"peerSync\":false,\"lanMatching\":true}",
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.False(s.PeerSync); Assert.True(s.LanMatching);
        Assert.Contains("lanMatching", StandinConfig.LmSettingsJson(s));
    }

    [Fact]
    public void Resync_prepare_is_opt_in_for_peer_sync_only()
    {
        Assert.Equal(-1, LmApplication.ResyncSlot(2, Prepare12(A)));
        Assert.Equal(4, LmApplication.ResyncSlot(2, Prepare12(A), includePrepare: true));
    }

    [Fact]
    public void LmApplication_without_terminals_is_the_old_application()
    {
        var app = new LmApplication(LmIp, bootSettings: new LmBootSettings { LanMatching = true });
        Assert.Equal(3, app.Handle(0, Ctl(13, A), out _, out _).Count);
        Assert.Null(app.LinkLost());
        var on = new LmApplication(LmIp, terminals: new LmTerminalHub());
        Assert.Contains(on.Handle(0, Ctl(13, A), out _, out _), o => o.ToOthers);
    }

    // ---------- peerSync off = the da595d9 one-cab replies (2026-11-25 13:15 PT black-screen fix) ----------

    const uint D = 0x99026444; // fake terminal id, seat 4

    static uint[] Table9Ids(byte[] t) =>
        new[] { U(t, 16), U(t, 16 + 204), U(t, 16 + 408), U(t, 16 + 612) }.Where(id => id != 0).ToArray();

    /// <summary>The one-cab 9r template exactly as the da595d9 stand-in sent it (a responder with no terminal list).</summary>
    static byte[] Template9(uint id, uint index)
    {
        var lone = new LmBootResponder(LmIp, now: () => Now);
        lone.OnControl(Ctl(13, id));
        return lone.OnUlg(Terminal9(id, index)).Single(o => Id(o.Payload) == 9).Payload;
    }

    static IReadOnlyList<LmOutbound> Boot(LmApplication app, uint id, uint index)
    {
        app.Handle(0, Ctl(13, id), out _, out _);
        return app.Handle(2, Terminal9(id, index), out _, out _);
    }

    [Fact]
    public void Off_second_cab_registration_reply_equals_the_one_cab_template()
    {
        // Host path (RelayNode / Client built-in LM): settings with peerSync false, the shared list from NewTerminalsFor.
        var off = new LmBootSettings { PeerSync = false };
        var shared = LmApplication.NewTerminalsFor(off);
        Assert.Null(shared);
        var a = new LmApplication(LmIp, now: () => Now, bootSettings: off, terminals: shared);
        var b = new LmApplication(LmIp, now: () => Now, bootSettings: off, terminals: shared);
        Boot(a, A, 0);
        var ctl = b.Handle(0, Ctl(13, B), out _, out _);
        Assert.Equal(3, ctl.Count);
        Assert.All(ctl, o => Assert.False(o.ToOthers)); // no ctl-13 mesh
        var t = b.Handle(2, Terminal9(B, 1), out _, out _).Single(o => Id(o.Payload) == 9).Payload;
        Assert.Equal(Template9(B, 1), t);
        Assert.Equal(B, U(t, 16)); // slot 0 is the requester only (the template's other words are its own)
    }

    [Fact]
    public void Off_even_with_a_list_attached_four_cabs_each_get_the_one_cab_template_and_no_cab_left_notice()
    {
        // Defence in depth: a hub passed in with peerSync false still tracks cabs (for id 3 snapshots),
        // but the 9r, ctl 13 and leave notices stay the one-cab replies.
        var hub = new LmTerminalHub();
        LmBootResponder R() => new(LmIp, now: () => Now) { Terminals = hub, PeerSync = false };
        var order = new (LmBootResponder R, uint Id, uint Index)[] { (R(), A, 0), (R(), D, 3), (R(), B, 1), (R(), C, 2) };
        foreach (var (r, id, index) in order)
        {
            Assert.All(r.OnControl(Ctl(13, id)), o => Assert.False(o.ToOthers));
            var t = r.OnUlg(Terminal9(id, index)).Single(o => Id(o.Payload) == 9).Payload;
            Assert.Equal(Template9(id, index), t);
        }
        Assert.Equal(new[] { A, D, B, C }, hub.Ids());
        Assert.All(order, x => Assert.Null(x.R.LinkLost()));
        var exit = order[0].R.OnControl(Ctl(3, A, idAt: 24));
        Assert.All(exit, o => Assert.False(o.ToOthers));
        Assert.Equal(0x27Eu, U(exit[0].Payload, 12)); // the legacy exit notice, as da595d9
    }

    [Fact]
    public void With_no_settings_and_no_terminal_list_each_cab_still_gets_the_one_cab_template()
    {
        // A bare LmApplication (no boot settings, no hub) does not start a mesh by itself.
        var a = new LmApplication(LmIp, now: () => Now);
        var b = new LmApplication(LmIp, now: () => Now);
        Boot(a, A, 0);
        var t = Boot(b, B, 1).Single(o => Id(o.Payload) == 9).Payload;
        Assert.Equal(Template9(B, 1), t);
    }

    [Fact]
    public void Default_and_null_settings_turn_peer_sync_on()
    {
        var shared = LmApplication.NewTerminalsFor(null);
        Assert.NotNull(shared);
        var a = new LmApplication(LmIp, now: () => Now, bootSettings: null, terminals: shared);
        var b = new LmApplication(LmIp, now: () => Now, bootSettings: new LmBootSettings(), terminals: shared);
        Boot(a, A, 0);
        Assert.Contains(b.Handle(0, Ctl(13, B), out _, out _), o => o.ToOthers);
        var t = b.Handle(2, Terminal9(B, 1), out _, out _).Single(o => Id(o.Payload) == 9).Payload;
        Assert.Equal(new[] { A, B }, Table9Ids(t));
        Assert.NotEqual(Template9(B, 1), t);
    }

    [Fact]
    public void Default_on_with_one_cab_lists_only_that_cab()
    {
        var shared = LmApplication.NewTerminalsFor(new LmBootSettings());
        Assert.NotNull(shared);
        var a = new LmApplication(LmIp, now: () => Now, bootSettings: new LmBootSettings(), terminals: shared);
        var t = Boot(a, A, 0).Single(o => Id(o.Payload) == 9).Payload;
        var ids = Table9Ids(t);
        Assert.Contains(A, ids);
        Assert.DoesNotContain(B, ids);
        // The official-style table can also include the LM's own id; only this one cab is listed.
        Assert.True(ids.Length is 1 or 2, string.Join(",", ids));
    }

    [Fact]
    public void On_second_cab_registration_reply_lists_every_connected_cab()
    {
        var on = new LmBootSettings { PeerSync = true };
        var shared = LmApplication.NewTerminalsFor(on);
        Assert.NotNull(shared);
        var a = new LmApplication(LmIp, now: () => Now, bootSettings: on, terminals: shared);
        var b = new LmApplication(LmIp, now: () => Now, bootSettings: on, terminals: shared);
        Boot(a, A, 0);
        Assert.Contains(b.Handle(0, Ctl(13, B), out _, out _), o => o.ToOthers); // ctl-13 mesh
        var t = b.Handle(2, Terminal9(B, 1), out _, out _).Single(o => Id(o.Payload) == 9).Payload;
        Assert.Equal(new[] { A, B }, Table9Ids(t));
        Assert.NotEqual(Template9(B, 1), t);
    }

}
