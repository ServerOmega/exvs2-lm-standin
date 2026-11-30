using System.Buffers.Binary;
using System.Net;
using Exvs2LmStandin.Lm;
using Xunit;

namespace Exvs2LmStandin.Tests;

/// <summary>
/// [2026-11-29, EXV-43] The stand-in LM against the official LM's behaviour (read-only study of the official LM plus the
/// 11/24, 11/25 and 11/27 pass-through captures): the status-message table, the per-seat store state, the registration,
/// card and prepare rules, and team decide. Ids, names and chip strings are fake; only message shapes come from captures.
/// </summary>
public class LmParityTests
{
    const uint A = 0x99026441, B = 0x99026442, C = 0x99026443, D = 0x99026444; // fake terminal ids
    const uint None = uint.MaxValue;
    static readonly IPAddress LmIp = IPAddress.Parse("192.168.1.245");

    static uint U(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o));
    static void W(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), v);
    static ushort Id(byte[] b) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(4));

    static LmLocalGroup Group(params (uint Id, uint Index)[] cabs)
    {
        var g = new LmLocalGroup();
        foreach (var (id, index) in cabs) Assert.Equal(0, g.Register(new object(), LmParity.Terminal9(id, index), 16, _ => 0));
        return g;
    }

    static byte[] Card(uint cab, string chip) => LmParity.Ulg(11, 80, cab, p => System.Text.Encoding.ASCII.GetBytes(chip).CopyTo(p, 28));
    static byte[] Prepare(uint cab, string name) => LmParity.Ulg(12, 160, cab, p =>
    {
        System.Text.Encoding.ASCII.GetBytes(name).CopyTo(p, 36);
        W(p, 32, 1); W(p, 100, 1); W(p, 104, 2); W(p, 108, 1); W(p, 112, 7);
    });
    static byte[] Status(uint cab, uint type, uint a0 = 0, uint a1 = 0, uint a2 = 0) =>
        LmParity.Ulg(8, 56, cab, p => { W(p, 28, type); W(p, 32, a0); W(p, 36, a1); W(p, 40, a2); });
    static byte[] Decide(uint cab, uint group, uint partner, byte auto = 0) =>
        LmParity.Ulg(13, 48, cab, p => { W(p, 28, group); W(p, 32, partner); p[36] = auto; });

    // ---------- item 1: every status type, translated like the official LM ----------

    [Theory]
    [InlineData(0u, 0u, 0u, 0u, 0u)]       // card out -> 0
    [InlineData(1u, 3u, 0u, 0u, 1u)]       // entry state -> 1 (a0)
    [InlineData(2u, 1u, 5u, 0u, 2u)]       // -> 2 (a0, a1), both values kept
    [InlineData(3u, 0u, 0u, 0u, 4u)]       // in game -> 4 (4), never 3 ("this terminal left")
    [InlineData(4u, 0u, 0u, 0u, 4u)]       // waiting -> 4 (3)
    [InlineData(5u, 0u, 2u, 1u, 10u)]      // leave -> 10, values raw
    [InlineData(6u, 1u, 0u, 0u, 11u)]      // leave team -> 11 (a0)
    [InlineData(8u, 1u, 0u, 0u, 6u)]       // battle flag -> 6 (a0)
    [InlineData(11u, 0u, 0u, 0u, 3u)]      // exit -> 3
    [InlineData(16u, 4u, 5u, 6u, 13u)]     // -> 13 (a0, a1, a2)
    public void Status_types_spread_the_official_code(uint type, uint a0, uint a1, uint a2, uint code)
    {
        var g = Group((A, 0));
        var s = g.SimpleMessage(A, type, a0, a1, a2);
        Assert.NotNull(s);
        Assert.Equal(A, s!.Terminal);
        Assert.Equal(code, s.Code);
    }

    [Theory]
    [InlineData(10u)] [InlineData(12u)] [InlineData(13u)] [InlineData(14u)] [InlineData(15u)] [InlineData(17u)] [InlineData(99u)]
    public void Status_types_the_official_LM_tells_nobody(uint type)
    {
        var g = Group((A, 0));
        Assert.Null(g.SimpleMessage(A, type, 0, 0, 0));
    }

    [Fact]
    public void Status_values_are_the_official_ones()
    {
        var g = Group((A, 0));
        Assert.Equal(new LmLocalGroup.Spread(A, 1, 3), g.SimpleMessage(A, 1, 3, 9, 9));
        Assert.Equal(new LmLocalGroup.Spread(A, 2, 1, 5), g.SimpleMessage(A, 2, 1, 5, 9));
        var r = g.RecordOf(A)!;                                                     // both status-2 values land in the record
        Assert.Equal(1u, U(r, LmLocalGroup.OffStatus2A)); Assert.Equal(5u, U(r, LmLocalGroup.OffStatus2B));
        Assert.Equal(new LmLocalGroup.Spread(A, 4, 4), g.SimpleMessage(A, 3, 7, 7, 7));
        Assert.Equal(new LmLocalGroup.Spread(A, 4, 3), g.SimpleMessage(A, 4, 7, 7, 7));
        Assert.Equal(new LmLocalGroup.Spread(A, 10, 0, 2, 0), g.SimpleMessage(A, 5, 0, 2, 0));
        Assert.Equal(new LmLocalGroup.Spread(A, 6, 0), g.SimpleMessage(A, 8, 0, 9, 9));
        Assert.Equal(new LmLocalGroup.Spread(A, 11, 1), g.SimpleMessage(A, 6, 1, 9, 9));
        Assert.Equal(new LmLocalGroup.Spread(A, 13, 4, 5, 6), g.SimpleMessage(A, 16, 4, 5, 6));
    }

    [Fact]
    public void Unregistered_terminal_gets_no_spread_except_card_out()
    {
        var g = Group((A, 0));
        foreach (var t in new uint[] { 1, 2, 3, 4, 5, 6, 8, 11 }) Assert.Null(g.SimpleMessage(B, t, 1, 1, 1));
        Assert.Equal(new LmLocalGroup.Spread(B, 0), g.SimpleMessage(B, 0, 0, 0, 0));
    }

    [Fact]
    public void Responder_in_game_status_is_not_a_cab_left_notice()
    {
        var lm = new LmBootResponder(LmIp);
        LmParity.Register(lm, A, 0);
        var outs = lm.OnUlg(Status(A, 3));
        var four = outs.First(o => Id(o.Payload) == 4).Payload;
        Assert.Equal(4u, U(four, 28)); Assert.Equal(4u, U(four, 32));
        Assert.Contains(outs, o => o.ToOthers && Id(o.Payload) == 4 && U(o.Payload, 28) == 4);
        Assert.DoesNotContain(outs, o => Id(o.Payload) == 4 && U(o.Payload, 28) == 3);
    }

    [Fact]
    public void Responder_type_10_and_unknown_types_get_only_the_ack()
    {
        var lm = new LmBootResponder(LmIp);
        LmParity.Register(lm, A, 0);
        foreach (var t in new uint[] { 10, 12, 14, 15, 40 })
            Assert.Equal(new ushort[] { 31 }, lm.OnUlg(Status(A, t)).Select(o => Id(o.Payload)));
    }

    // ---------- item 2: per-seat state ----------

    [Fact]
    public void Record_tracks_entry_state_order_partner_and_battle_flag()
    {
        var g = Group((A, 0), (B, 1));
        var r = g.RecordOf(A)!;
        Assert.Equal(A, U(r, 0)); Assert.Equal(0u, U(r, 4)); Assert.Equal(None, U(r, LmLocalGroup.OffWantedPartner)); Assert.Equal(1, r[LmLocalGroup.OffNotInBattle]);
        Assert.True(g.EntryPrepare(Prepare(A, "FakeA")));
        Assert.True(g.EntryPrepare(Prepare(B, "FakeB")));
        r = g.RecordOf(A)!;
        Assert.Equal(1u, U(r, LmLocalGroup.OffEntryState)); Assert.Equal(0u, U(r, LmLocalGroup.OffEntryOrder));
        Assert.Equal(1u, U(g.RecordOf(B)!, LmLocalGroup.OffEntryOrder));
        Assert.Equal(2u, g.EntryOrderCounter);
        Assert.Equal("FakeA", System.Text.Encoding.ASCII.GetString(r, LmLocalGroup.OffName, 5));
        Assert.Equal(2u, U(r, LmLocalGroup.OffPrepare56)); Assert.Equal(1, r[LmLocalGroup.OffPrepareFlag61]); Assert.Equal(7u, U(r, LmLocalGroup.OffPrepareValues));
        g.SimpleMessage(A, 3, 0, 0, 0);
        Assert.Equal(4u, U(g.RecordOf(A)!, LmLocalGroup.OffEntryState));          // in game
        g.SimpleMessage(A, 8, 0, 0, 0);
        Assert.Equal(0, g.RecordOf(A)![LmLocalGroup.OffNotInBattle]);
        g.SimpleMessage(A, 5, 0, 2, 0);                                             // leave match, clear the entry
        r = g.RecordOf(A)!;
        Assert.Equal(0u, U(r, LmLocalGroup.OffEntryState)); Assert.Equal(1, r[LmLocalGroup.OffNotInBattle]); Assert.Equal(0, r[LmLocalGroup.OffName]);
        g.SimpleMessage(A, 11, 0, 0, 0);                                            // exit: off the list
        Assert.False(g.IsRegistered(A));
        Assert.Equal(new[] { B }, g.Records().Select(x => U(x, 0)));
    }

    [Fact]
    public void Status_5_without_reset_changes_nothing_and_a2_keeps_the_entry()
    {
        var g = Group((A, 0));
        g.EntryPrepare(Prepare(A, "FakeA"));
        g.SimpleMessage(A, 5, 0, 0, 0);
        Assert.Equal(1u, U(g.RecordOf(A)!, LmLocalGroup.OffEntryState));
        g.SimpleMessage(A, 5, 0, 1, 1);                                             // reset, keep name and card
        var r = g.RecordOf(A)!;
        Assert.Equal(0u, U(r, LmLocalGroup.OffEntryState));
        Assert.Equal("FakeA", System.Text.Encoding.ASCII.GetString(r, LmLocalGroup.OffName, 5));
    }

    // ---------- item 4: rejection rules ----------

    [Fact]
    public void Registration_rules_duplicate_seat_and_id_too_many_locked()
    {
        var g = new LmLocalGroup();
        var a = new object();
        Assert.Equal(0, g.Register(a, LmParity.Terminal9(A, 0), 4, _ => 0));
        Assert.Equal(1, g.Register(new object(), LmParity.Terminal9(A, 1), 4, _ => 0));   // same id, another cab
        Assert.Equal(1, g.Register(new object(), LmParity.Terminal9(B, 0), 4, _ => 0));   // same seat
        Assert.Equal(2, g.Register(new object(), LmParity.Terminal9(B, 4), 4, _ => 0));   // seat at the connection count
        Assert.Equal(0, g.Register(a, LmParity.Terminal9(A, 0), 4, _ => 0));              // the same cab retrying its boot
        g.Locked = true;
        Assert.Equal(3, g.Register(new object(), LmParity.Terminal9(B, 1), 4, _ => 0));
        Assert.Equal(1, g.Count);
    }

    [Fact]
    public void Responder_refused_registration_gets_only_the_result()
    {
        var hub = new LmTerminalHub();
        var a = new LmBootResponder(LmIp) { Terminals = hub };
        var b = new LmBootResponder(LmIp) { Terminals = hub };
        Assert.Contains(LmParity.Register(a, A, 0), o => Id(o.Payload) == 3);
        var outs = LmParity.Register(b, B, 0);                                       // seat 1 is taken
        var only = Assert.Single(outs);
        Assert.Equal(9, Id(only.Payload));
        Assert.Equal(1u, U(only.Payload, 12));
        Assert.Equal(new[] { A }, a.Local.Records().Select(r => U(r, 0)));
        outs = LmParity.Register(b, B, 40);                                          // past the store's connections
        Assert.Equal(2u, U(Assert.Single(outs).Payload, 12));
    }

    [Fact]
    public void Card_rules_unknown_terminal_and_chip_already_in()
    {
        var g = Group((A, 0), (B, 1));
        Assert.Equal(1, g.EntryCard(C, Card(C, "CHIP-ONE")));
        Assert.Equal(2, g.EntryCard(A, Card(A, "CHIP-ONE")));
        Assert.Equal(1, g.EntryCard(B, Card(B, "CHIP-ONE")));                       // same card on two cabs
        Assert.Equal(1, g.EntryCard(A, Card(A, "CHIP-ONE")));                       // same card again on its own cab
        g.SimpleMessage(A, 0, 0, 0, 0);                                             // card out
        Assert.Equal(2, g.EntryCard(B, Card(B, "CHIP-ONE")));
    }

    [Fact]
    public void Responder_refused_card_is_not_announced()
    {
        var hub = new LmTerminalHub();
        var a = new LmBootResponder(LmIp) { Terminals = hub };
        var b = new LmBootResponder(LmIp) { Terminals = hub };
        LmParity.Register(a, A, 0); LmParity.Register(b, B, 1);
        var ok = a.OnUlg(Card(A, "CHIP-ONE"));
        Assert.Equal(2u, U(ok.Single(o => Id(o.Payload) == 11).Payload, 12));
        Assert.Contains(ok, o => Id(o.Payload) == 5 && o.ToOthers);
        var dup = b.OnUlg(Card(B, "CHIP-ONE"));
        Assert.Equal(1u, U(dup.Single(o => Id(o.Payload) == 11).Payload, 12));
        Assert.DoesNotContain(dup, o => Id(o.Payload) == 5);
    }

    [Fact]
    public void Repeat_prepare_is_ignored_and_not_announced_again()
    {
        var lm = new LmBootResponder(LmIp);
        LmParity.Register(lm, A, 0);
        var first = lm.OnUlg(Prepare(A, "FakeA"));
        Assert.Contains(first, o => Id(o.Payload) == 6);
        var again = lm.OnUlg(Prepare(A, "FakeA"));
        Assert.Equal(new ushort[] { 31 }, again.Select(o => Id(o.Payload)));
        Assert.Equal(1u, lm.Local.EntryOrderCounter);
        Assert.Equal(new ushort[] { 31 }, new LmBootResponder(LmIp).OnUlg(Prepare(B, "FakeB")).Select(o => Id(o.Payload))); // unknown terminal
    }

    // ---------- item 3 (part): team decide, replay of the 11/27 capture ----------

    [Fact]
    public void Decide_team_replays_the_1127_capture()
    {
        // 11/27: seat 1 asks for seat 4 as partner, seat 4 asks for seat 1, then seats 2 and 3 pick "anyone".
        var g = Group((A, 0), (D, 3), (B, 1), (C, 2));
        var r1 = g.DecideTeam(A, 0, 3, 0);
        Assert.Equal((true, (byte)1, new LmLocalGroup.Spread(A, 8, 0, 0, 3)), r1);
        Assert.Equal(3u, U(g.RecordOf(A)!, LmLocalGroup.OffWantedPartner));
        var r2 = g.DecideTeam(D, 0, 0, 0);
        Assert.Equal((true, (byte)0, new LmLocalGroup.Spread(D, 8, 0, 0, None)), r2);
        Assert.Equal(None, U(g.RecordOf(A)!, LmLocalGroup.OffWantedPartner));          // nobody waits any more
        Assert.Equal((true, (byte)1, new LmLocalGroup.Spread(B, 8, 1, 0, None)), g.DecideTeam(B, 0, None, 0));
        Assert.Equal((true, (byte)1, new LmLocalGroup.Spread(C, 8, 2, 0, None)), g.DecideTeam(C, 0, None, 0));

        var teams = g.Teams();
        Assert.Equal(new uint[] { 0, 1, 2 }, teams.Select(t => t.Number));
        Assert.Equal(new[] { A, D }, teams[0].Members);
        Assert.Equal(0, teams[0].Open);
        Assert.Equal((true, (byte)0, (LmLocalGroup.Spread?)null), g.DecideTeam(A, 0, 3, 0)); // already in a team

        Assert.Null(g.SimpleMessage(A, 7, 0, 0, 0));                                    // two members: not closed
        Assert.Equal(new LmLocalGroup.Spread(B, 5, 1, 0), g.SimpleMessage(B, 7, 1, 0, 0));
        Assert.Equal(4u, U(g.RecordOf(B)!, LmLocalGroup.OffEntryState));
        Assert.Null(g.SimpleMessage(C, 10, 2, 0, 0));                                   // queued, told nobody
        Assert.Equal(1, g.Teams().Single(t => t.Number == 2).Searching);
        Assert.Equal(2, g.QueuedForMatching);
        Assert.Equal(new LmLocalGroup.Spread(C, 7, 2, 0), g.SimpleMessage(C, 9, 2, 0, 0)); // reopen: key = group * 100 + team

        g.SimpleMessage(D, 6, 0, 0, 0);                                                 // D leaves its team
        Assert.Equal(new[] { A }, g.Teams().Single(t => t.Number == 0).Members);
        Assert.Equal(None, g.TeamNumberOf(D));
    }

    [Fact]
    public void Decide_team_auto_partner_uses_the_seat_pair()
    {
        var g = Group((A, 2), (B, 3));
        var r = g.DecideTeam(A, 0, None, 1, new[] { 16, 4, 4 });
        Assert.Equal(new LmLocalGroup.Spread(A, 8, 1, 0, 3), r.Spread);                 // seats 3/4 are pair 1, partner seat 4
        Assert.Equal(1, r.Flag);
        var r2 = g.DecideTeam(B, 0, None, 1, new[] { 16, 4, 4 });
        Assert.Equal(0, r2.Flag);
        Assert.Equal(new[] { A, B }, g.Teams().Single().Members);
    }

    [Fact]
    public void Responder_decide_team_returns_flag_and_spreads_code_8()
    {
        var hub = new LmTerminalHub();
        var a = new LmBootResponder(LmIp) { Terminals = hub };
        var b = new LmBootResponder(LmIp) { Terminals = hub };
        LmParity.Register(a, A, 0); LmParity.Register(b, B, 1);
        var outs = a.OnUlg(Decide(A, 0, 1));
        Assert.Equal(new ushort[] { 4, 13, 4 }, outs.Select(o => Id(o.Payload)));
        var ret = outs[1].Payload;
        Assert.Equal(32, ret.Length); Assert.Equal(2u, U(ret, 12)); Assert.Equal(1, ret[16]);
        Assert.Equal((8u, 0u, 0u, 1u), (U(outs[0].Payload, 28), U(outs[0].Payload, 32), U(outs[0].Payload, 36), U(outs[0].Payload, 40)));
        Assert.True(outs[2].ToOthers);
        var join = b.OnUlg(Decide(B, 0, 0));
        Assert.Equal(0, join.Single(o => Id(o.Payload) == 13).Payload[16]);
        Assert.Equal(None, U(join.First(o => Id(o.Payload) == 4).Payload, 40));
        // the live 9r lists the team
        var c = new LmBootResponder(LmIp) { Terminals = hub };
        var t = LmParity.Register(c, C, 2).Single(o => Id(o.Payload) == 9).Payload;
        Assert.Equal(3u, U(t, 3280));
        Assert.Equal(1u, U(t, 3668));
        Assert.Equal((0u, 0u, A, B, 2u), (U(t, 3284), U(t, 3288), U(t, 3292), U(t, 3296), U(t, 3300)));
        Assert.Equal(0, t[3284 + 21]);                                                 // closed
    }

    [Fact]
    public void Entry_matching_gets_only_the_empty_return()
    {
        var lm = new LmBootResponder(LmIp);
        LmParity.Register(lm, A, 0);
        var outs = lm.OnUlg(LmParity.Ulg(14, 48, A));
        Assert.Equal(new ushort[] { 31 }, outs.Select(o => Id(o.Payload)));
    }

    // ---------- 11/25 capture expectations (4 cabs, time rental, peer sync on) ----------

    [Fact]
    public void Replay_1125_four_cab_session()
    {
        var hub = new LmTerminalHub();
        var cabs = new[] { A, B, C, D };
        var lms = cabs.Select(_ => new LmBootResponder(LmIp) { Terminals = hub }).ToArray();
        // each registration: the 9r lists one more terminal (1..4), result 0
        for (var i = 0; i < 4; i++)
        {
            var t = LmParity.Register(lms[i], cabs[i], (uint)i).Single(o => Id(o.Payload) == 9).Payload;
            Assert.Equal(0u, U(t, 12));
            Assert.Equal((uint)(i + 1), U(t, 3280));
        }
        for (var i = 0; i < 4; i++)
        {
            var lm = lms[i]; var id = cabs[i];
            Assert.Equal(2u, U(lm.OnUlg(Card(id, $"CHIP-{i}")).Single(o => Id(o.Payload) == 11).Payload, 12)); // 11r = 2
            Assert.Single(lm.OnUlg(Prepare(id, $"Fake{i}")), o => Id(o.Payload) == 6 && o.ToOthers);         // announced once
            Assert.DoesNotContain(lm.OnUlg(Prepare(id, $"Fake{i}")), o => Id(o.Payload) == 6);
            Code(lm, Status(id, 2, 1, 0), 2, 1, 0);
            Code(lm, Status(id, 8, 0), 6, 0);
            Code(lm, Status(id, 2, 0, 0), 2, 0, 0);
            Code(lm, Status(id, 5, 0, 2, 0), 10, 0, 2, 0);
            Assert.Equal(new ushort[] { 31 }, lm.OnUlg(Status(id, 10, 0, 0)).Select(o => Id(o.Payload)));
            Code(lm, Status(id, 8, 1), 6, 1);
        }
        Assert.Equal(4, lms[0].Local.Count);
        Assert.Equal(4u, lms[0].Local.EntryOrderCounter);
    }

    static void Code(LmBootResponder lm, byte[] status, uint code, params uint[] values)
    {
        var outs = lm.OnUlg(status);
        var four = outs.First(o => Id(o.Payload) == 4 && !o.ToOthers).Payload;
        Assert.Equal(code, U(four, 28));
        for (var k = 0; k < values.Length; k++) Assert.Equal(values[k], U(four, 32 + 4 * k));
        Assert.Contains(outs, o => o.ToOthers && Id(o.Payload) == 4 && U(o.Payload, 28) == code);
    }
}
