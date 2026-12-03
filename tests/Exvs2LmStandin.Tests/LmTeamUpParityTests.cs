using System.Buffers.Binary;
using System.Net;
using Exvs2LmStandin.Lm;
using Exvs2LmStandin.Relay;
using Xunit;
using SimCab = Exvs2LmStandin.Tests.RelayEndToEndTests.SimCab;

namespace Exvs2LmStandin.Tests;

/// <summary>
/// [2026-12-02, EXV-43] What the 12-02 official-LM Team Up captures showed the stand-in still did differently:
/// same-tick ULG 13 in seat order, the id 4 words the official LM leaves to the stack (cosmetic), and the id 28 live
/// monitor broadcast. Ids and addresses here are fake; only the message shapes and orders come from the captures.
/// </summary>
public class LmTeamUpParityTests
{
    const uint Seat1 = 0x99026441, Seat2 = 0x99026442, Seat3 = 0x99026443, Seat4 = 0x99026444; // fake terminal ids, seat indexes 0-3
    const uint None = uint.MaxValue;
    static readonly IPAddress LmIp = IPAddress.Parse("192.168.1.245");

    static uint U(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o));
    static void W(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), v);
    static ushort Id(byte[] b) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(4));
    static byte[] Decide(uint cab, uint group, uint partner, byte auto = 0) =>
        LmParity.Ulg(13, 48, cab, p => { W(p, 28, group); W(p, 32, partner); p[36] = auto; });
    static byte[] Status(uint cab, uint type, uint a0 = 0, uint a1 = 0, uint a2 = 0) =>
        LmParity.Ulg(8, 56, cab, p => { W(p, 28, type); W(p, 32, a0); W(p, 36, a1); W(p, 40, a2); });

    /// <summary>Four responders on one store (peer sync on) whose held ULG 13 answers land in <see cref="Sunk"/>, and a
    /// hand-stepped clock: <see cref="Fire"/> ends the window.</summary>
    sealed class Rig
    {
        public readonly LmTerminalHub Hub = new();
        public readonly LmBootResponder[] Lm = new LmBootResponder[4];
        public readonly List<(int Cab, IReadOnlyList<LmOutbound> Outs)> Sunk = new();
        public Action? Pending;
        public int ScheduledMs = -1;
        public int Schedules;

        public Rig(bool sink = true)
        {
            var ids = new[] { Seat1, Seat2, Seat3, Seat4 };
            for (var i = 0; i < 4; i++)
            {
                var k = i;
                Lm[i] = new LmBootResponder(LmIp) { Terminals = hub0 };
                if (sink) Lm[i].DeferredSink = outs => { lock (Sunk) Sunk.Add((k, outs)); };
                LmParity.Register(Lm[i], ids[i], (uint)i);
            }
            Hub.Local.Schedule = (ms, act) => { ScheduledMs = ms; Schedules++; Pending = act; };
        }
        LmTerminalHub hub0 => Hub;
        public void Fire() { var p = Pending; Pending = null; p?.Invoke(); }
    }

    static byte[] OwnReturn(IReadOnlyList<LmOutbound> outs) => outs.Single(o => Id(o.Payload) == 13).Payload;

    // ---------- 1: same-tick ULG 13, seat order (12-02 v2 capture: cab 2 and cab 3 named each other 11 ms apart) ----------

    [Fact]
    public void Same_tick_decide_lower_seat_opens_the_team_like_the_official_lm_v2_cab2_cab3()
    {
        var rig = new Rig();
        // The wire order of the capture: seat 3 (index 2) first, then seat 2 (index 1), 11 ms later. Each names the other.
        Assert.Empty(rig.Lm[2].OnUlg(Decide(Seat3, 0, 1)));
        Assert.True(rig.Lm[2].TakeDeferred());
        Assert.Empty(rig.Lm[1].OnUlg(Decide(Seat2, 0, 2)));
        Assert.True(rig.Lm[1].TakeDeferred());
        Assert.Empty(rig.Sunk);                                       // nothing decided inside the window
        Assert.Equal(LmLocalGroup.DefaultDecideWindowMs, rig.ScheduledMs);
        Assert.Equal(1, rig.Schedules);                               // one window for the burst, started by the first request

        rig.Fire();

        Assert.Equal(new[] { 1, 2 }, rig.Sunk.Select(s => s.Cab));    // decided lowest seat first
        var seat2 = rig.Sunk[0].Outs; var seat3 = rig.Sunk[1].Outs;
        Assert.Equal(1, OwnReturn(seat2)[16]);                        // cab 2 opened the team (official: flag 1)
        Assert.Equal(0, OwnReturn(seat3)[16]);                        // cab 3 joined it (official: flag 0)
        var four2 = seat2.First(o => Id(o.Payload) == 4 && !o.ToOthers).Payload;
        var four3 = seat3.First(o => Id(o.Payload) == 4 && !o.ToOthers).Payload;
        Assert.Equal((8u, 0u, 0u, 2u), (U(four2, 28), U(four2, 32), U(four2, 36), U(four2, 40))); // team 0, group 0, wants seat index 2
        Assert.Equal((8u, 0u, 0u, None), (U(four3, 28), U(four3, 32), U(four3, 36), U(four3, 40)));
        Assert.Equal(new[] { Seat2, Seat3 }, rig.Hub.Local.Teams().Single().Members);
        Assert.Equal(0, rig.Hub.Local.Teams().Single().Open);
        // the returns still end with the request's last 8 bytes (the cab matches them to its call)
        Assert.Equal(Decide(Seat3, 0, 1)[^8..], OwnReturn(seat3)[^8..]);
    }

    [Fact]
    public void Same_tick_decide_unnamed_pairs_both_wait_for_their_own_partner()
    {
        // 1 names 4 and 4 names 1 (opener = seat 1 either way); 2 and 3 name each other, seat 3 first on the wire.
        var rig = new Rig();
        rig.Lm[3].OnUlg(Decide(Seat4, 0, 0));
        rig.Lm[2].OnUlg(Decide(Seat3, 0, 1));
        rig.Lm[1].OnUlg(Decide(Seat2, 0, 2));
        rig.Lm[0].OnUlg(Decide(Seat1, 0, 3));
        rig.Fire();
        Assert.Equal(new[] { 0, 1, 2, 3 }, rig.Sunk.Select(s => s.Cab));
        Assert.Equal(new byte[] { 1, 1, 0, 0 }, rig.Sunk.Select(s => OwnReturn(s.Outs)[16]).ToArray());
        var teams = rig.Hub.Local.Teams();
        Assert.Equal(new[] { new[] { Seat1, Seat4 }, new[] { Seat2, Seat3 } }, teams.Select(t => t.Members.ToArray()).ToArray());
    }

    [Fact]
    public void A_later_request_after_the_window_starts_a_new_window_and_arrival_order_counts_there()
    {
        var rig = new Rig();
        rig.Lm[1].OnUlg(Decide(Seat2, 0, 2));
        rig.Fire();                                                   // seat 2 alone: opens a team that waits for seat index 2
        Assert.Equal(1, OwnReturn(rig.Sunk.Single().Outs)[16]);
        rig.Lm[2].OnUlg(Decide(Seat3, 0, 1));                         // a different tick: joins the open team
        Assert.Equal(2, rig.Schedules);
        rig.Fire();
        Assert.Equal(0, OwnReturn(rig.Sunk[1].Outs)[16]);
    }

    [Fact]
    public void Without_a_sink_or_with_window_zero_ulg13_is_decided_on_arrival()
    {
        var plain = new Rig(sink: false);
        var first = plain.Lm[2].OnUlg(Decide(Seat3, 0, 1));
        Assert.False(plain.Lm[2].TakeDeferred());
        Assert.Equal(1, OwnReturn(first)[16]);                        // arrival order: seat 3 opens (the behaviour before)
        Assert.Equal(0, plain.Schedules);

        var zero = new Rig();
        zero.Hub.Local.DecideWindowMs = 0;
        var now = zero.Lm[2].OnUlg(Decide(Seat3, 0, 1));
        Assert.Equal(1, OwnReturn(now)[16]);
        Assert.Empty(zero.Sunk);
    }

    [Fact]
    public void Peer_sync_off_has_no_shared_store_so_nothing_is_held()
    {
        var lm = new LmBootResponder(LmIp) { PeerSync = false, DeferredSink = _ => Assert.Fail("held") };
        LmParity.Register(lm, Seat1, 0);
        Assert.Equal(1, OwnReturn(lm.OnUlg(Decide(Seat1, 0, 1)))[16]);
        Assert.False(lm.TakeDeferred());
    }

    [Fact]
    public void Observed_ulg13_updates_state_but_is_never_held_or_sent()
    {
        var hub = new LmTerminalHub();
        var app = new LmApplication(LmIp, terminals: hub, bootSettings: new LmBootSettings { PeerSync = true });
        var sent = 0;
        app.DeferredSink = _ => sent++;
        LmParity.Register(app.GetType().GetField("_responder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(app) as LmBootResponder ?? throw new InvalidOperationException(), Seat1, 0);
        app.Observe(2, Decide(Seat1, 0, 1));
        Assert.Equal(0, sent);
        Assert.Single(hub.Local.Teams());                             // state followed immediately
    }

    [Fact]
    public async Task Held_decides_really_end_by_themselves_on_the_timer()
    {
        var rig = new Rig();
        rig.Hub.Local.Schedule = new LmLocalGroup().Schedule;         // the real timer
        rig.Hub.Local.DecideWindowMs = 150;
        rig.Lm[2].OnUlg(Decide(Seat3, 0, 1));
        await Task.Delay(11);                                         // the 11 ms of the capture
        rig.Lm[1].OnUlg(Decide(Seat2, 0, 2));
        for (var i = 0; i < 100 && rig.Sunk.Count < 2; i++) await Task.Delay(20);
        Assert.Equal(new[] { 1, 2 }, rig.Sunk.Select(s => s.Cab));
        Assert.Equal(1, OwnReturn(rig.Sunk[0].Outs)[16]);
    }

    // ---------- the same through the relay: cab replies and the relays to the other cab ----------

    [Fact]
    public async Task Relay_answers_a_same_tick_decide_in_seat_order()
    {
        var ev = RelayEndToEndTests.Fixture();
        var lan = IPAddress.Parse("127.0.0.2");
        await using var relay = new RelayNode(new RelayOptions
        {
            LanIp = lan, HubHost = "", RelayId = "teamup-order", SessionPort = 0, Discovery = false,
            LmSettings = new LmBootSettings { PeerSync = true }, PeerSyncAfterBoot = false,
            Info = _ => { }, Warn = _ => { }, Debug = _ => { },
        });
        relay.Start();
        await using var a = new SimCab(new IPEndPoint(lan, relay.SessionPort));   // seat index 2 (sends first)
        await using var b = new SimCab(new IPEndPoint(lan, relay.SessionPort));   // seat index 1
        await a.ConnectAsync(); await b.ConnectAsync();
        await a.SendAsync(0, ev.Single(e => e.Dir == "cab" && e.Seq == 1).Bytes);
        await b.SendAsync(0, ev.Single(e => e.Dir == "cab" && e.Seq == 1).Bytes);
        await a.WaitFor(1); await b.WaitFor(1);
        await RelayEndToEndTests.RegisterAsync(a, MultiLmEndToEndTests.Ulg9(2, IPAddress.Parse("10.9.9.3")));
        await RelayEndToEndTests.RegisterAsync(b, MultiLmEndToEndTests.Ulg9(1, IPAddress.Parse("10.9.9.2")));
        await Task.Delay(150);
        var aBefore = (await a.WaitFor(0, 0)).Count; var bBefore = (await b.WaitFor(0, 0)).Count;

        await a.SendAsync(2, Decide(0, 0, 1));
        await b.SendAsync(2, Decide(0, 0, 2));
        var gotA = await a.WaitFor(aBefore + 2); var gotB = await b.WaitFor(bBefore + 2);
        var retA = gotA.Skip(aBefore).Select(g => g.M.Payload).Single(p => Id(p) == 13);
        var retB = gotB.Skip(bBefore).Select(g => g.M.Payload).Single(p => Id(p) == 13);
        Assert.Equal(0, retA[16]);                                    // the higher seat joined
        Assert.Equal(1, retB[16]);                                    // the lower seat opened
        // and each cab heard id 4 code 8 about the other (the relay of the spread)
        await Task.Delay(100);
        Assert.Contains((await a.WaitFor(0, 0)).Skip(aBefore), g => Id(g.M.Payload) == 4 && U(g.M.Payload, 28) == 8);
    }

    // ---------- 2: cosmetic parity of id 4 ----------

    [Fact]
    public void Id4_code6_second_value_is_zero_not_the_lm_id()
    {
        var lm = new LmBootResponder(LmIp);
        LmParity.Register(lm, Seat1, 0);
        var four = lm.OnUlg(Status(Seat1, 8, 1)).First(o => Id(o.Payload) == 4 && !o.ToOthers).Payload;
        Assert.Equal((6u, 1u, 0u), (U(four, 28), U(four, 32), U(four, 36)));
        Assert.NotEqual(lm.LmId, U(four, 36));
        Assert.Equal(56, four.Length);
    }

    [Fact]
    public void Id4_plus40_word_is_one_fixed_nonzero_value_for_codes_0_1_2_6()
    {
        var lm = new LmBootResponder(LmIp);
        LmParity.Register(lm, Seat1, 0);
        var words = new List<uint>();
        foreach (var st in new[] { Status(Seat1, 1, 3), Status(Seat1, 2, 1, 0), Status(Seat1, 8, 0), Status(Seat1, 8, 1), Status(Seat1, 0) })
        {
            var four = lm.OnUlg(st).First(o => Id(o.Payload) == 4 && !o.ToOthers).Payload;
            words.Add(U(four, 40));
        }
        Assert.All(words, w => { Assert.NotEqual(0u, w); Assert.NotEqual(None, w); });
        Assert.Single(words.Distinct());                              // the same in every message
        Assert.Equal(LmBootResponder.ProcessWord, words[0]);
        // another responder in the same process sends the same word
        var other = new LmBootResponder(LmIp);
        LmParity.Register(other, Seat2, 1);
        Assert.Equal(words[0], U(other.OnUlg(Status(Seat2, 8, 1)).First(o => Id(o.Payload) == 4).Payload, 40));
    }

    [Fact]
    public void Id4_words_that_carry_a_value_or_other_codes_are_unchanged()
    {
        var lm = new LmBootResponder(LmIp);
        LmParity.Register(lm, Seat1, 0);
        // code 8 (team) carries the wanted partner at +40 (-1 = anyone); code 3 keeps its old constant
        var team = lm.OnUlg(Decide(Seat1, 0, None)).First(o => Id(o.Payload) == 4 && !o.ToOthers).Payload;
        Assert.Equal((8u, None), (U(team, 28), U(team, 40)));
        var exit = lm.OnUlg(Status(Seat1, 11)).First(o => Id(o.Payload) == 4 && !o.ToOthers).Payload;
        Assert.Equal((3u, 0x1B7D9510u), (U(exit, 28), U(exit, 40)));
    }

    // ---------- 3: live monitor (ULG 27 -> id 28 to every cab) ----------

    static byte[] Live27(uint cab, uint mode, byte lastOctet, uint port)
    {
        // 3400 B in the capture; the stand-in reads +28 (mode), +32 (the cab's address, last octet in the top byte), +48 (port)
        var p = LmParity.Ulg(27, 3400, cab, b => { W(b, 28, mode); W(b, 32, 0x0001A8C0u | ((uint)lastOctet << 24)); W(b, 48, port); });
        return p;
    }

    [Fact]
    public void Live_monitor_is_on_by_default_and_off_gives_only_the_31()
    {
        Assert.True(new LmBootResponder(LmIp).LiveMonitor);
        var on = new LmBootResponder(LmIp);
        LmParity.Register(on, Seat1, 0);
        Assert.Contains(on.OnUlg(Live27(Seat1, 2, 0x47, 0xBB83)), o => Id(o.Payload) == 28);
        var off = new LmBootResponder(LmIp) { LiveMonitor = false };
        LmParity.Register(off, Seat1, 0);
        var outs = off.OnUlg(Live27(Seat1, 2, 0x47, 0xBB83));
        Assert.Equal(new ushort[] { 31 }, outs.Select(o => Id(o.Payload)));
        Assert.Equal(1u, U(outs[0].Payload, 12));
    }

    [Fact]
    public void Live_monitor_on_broadcasts_the_128_byte_id28_to_every_cab_before_the_31()
    {
        var lm = new LmBootResponder(LmIp);
        LmParity.Register(lm, Seat3, 2);
        var outs = lm.OnUlg(Live27(Seat3, 2, 0x47, 0xBB83));
        Assert.Equal(new ushort[] { 28, 28, 31 }, outs.Select(o => Id(o.Payload)));
        Assert.Equal(new[] { false, true, false }, outs.Select(o => o.ToOthers));      // this cab, every other cab, then its 31
        var m = outs[0].Payload;
        Assert.Equal(128, m.Length);
        Assert.Equal(128u, U(m, 0));
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(m.AsSpan(6)));
        Assert.Equal(outs[0].Payload, outs[1].Payload);
        // captured layout, with fake addresses: three entries of 7 dwords from +32, the cab first, then the LM twice
        Assert.Equal(0x006D5A00u, U(m, 16));
        Assert.Equal((1u, 2u), (U(m, 24), U(m, 28)));                                   // 28 = the request's +28
        Assert.Equal(0x4700F50Au, U(m, 32));                                            // 0x0a, LM last octet 245, 0, cab last octet 0x47
        Assert.Equal((0xBB83u, 2u), (U(m, 48), U(m, 52)));
        Assert.Equal(0x0200F50Au, U(m, 60)); Assert.Equal((48000u, 2u), (U(m, 76), U(m, 80)));
        Assert.Equal(0x0200F50Au, U(m, 88)); Assert.Equal((48000u, 0u), (U(m, 104), U(m, 108)));
        Assert.Equal(0x7FFFFFFFu, U(m, 116));
        Assert.Equal(LmBootResponder.ProcessWord, U(m, 120));
        Assert.Equal(0u, U(m, 124));
        foreach (var o in new[] { 36, 40, 44, 56, 64, 68, 72, 84, 92, 96, 100 }) Assert.Equal(0u, U(m, o));   // the rest is zero
        // the 31 return is the one it always was
        Assert.Equal(1u, U(outs[2].Payload, 12));
    }

    [Fact]
    public void Live_monitor_29_gets_only_its_31_and_a_short_27_is_safe()
    {
        var lm = new LmBootResponder(LmIp);
        LmParity.Register(lm, Seat1, 0);
        var o29 = lm.OnUlg(LmParity.Ulg(29, 1104, Seat1));
        Assert.Equal(new ushort[] { 31 }, o29.Select(o => Id(o.Payload)));
        Assert.Equal(0u, U(o29[0].Payload, 12));
        var short27 = lm.OnUlg(LmParity.Ulg(27, 32, Seat1));                           // nothing to copy from: no 28, no exception
        Assert.Equal(new ushort[] { 31 }, short27.Select(o => Id(o.Payload)));
    }

    [Fact]
    public void Live_monitor_setting_defaults_on_and_false_turns_it_off()
    {
        Assert.True(LmBootSettings.LiveMonitorFor(null));
        Assert.True(LmBootSettings.LiveMonitorFor(new LmBootSettings()));
        Assert.True(LmBootSettings.LiveMonitorFor(new LmBootSettings { LiveMonitor = true }));
        var off = new LmBootSettings { LiveMonitor = false };
        Assert.False(LmBootSettings.LiveMonitorFor(off));
        Assert.False(off.IsEmpty);                                    // an explicit off is kept, not tidied away
        Assert.False(off.Clone().LiveMonitor ?? true);
        Assert.Contains("liveMonitor off (set)", off.Describe());
        Assert.Contains("liveMonitor on", new LmBootSettings().Describe());
        Assert.Contains("liveMonitor=off", off.Summary());
        var json = System.Text.Json.JsonSerializer.Serialize(off, new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });
        Assert.Contains("\"liveMonitor\":false", json);

        static IReadOnlyList<LmOutbound> Run(LmBootSettings? s)
        {
            var app = new LmApplication(LmIp, bootSettings: s, terminals: new LmTerminalHub());
            LmParity.Register((LmBootResponder)typeof(LmApplication).GetField("_responder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(app)!, Seat1, 0);
            return app.Handle(2, Live27(Seat1, 0, 0x45, 0xBB81), out _, out _);
        }
        Assert.Contains(Run(null), o => Id(o.Payload) == 28);          // no settings at all: on
        Assert.Contains(Run(new LmBootSettings { TotalConnectionNum = 4 }), o => Id(o.Payload) == 28);
        Assert.DoesNotContain(Run(off), o => Id(o.Payload) == 28);
    }

    [Fact]
    public void Live_monitor_catalog_row_and_command_line()
    {
        var row = Exvs2LmStandin.Config.SettingsCatalog.Everything.Single(r => r.Label == "LM: live monitor");
        var cfg = new Exvs2LmStandin.Config.StandinConfig();
        Assert.Equal("on", row.Get(cfg));
        row.Set(cfg, "off");
        Assert.Equal("off", row.Get(cfg));
        Assert.False(LmBootSettings.LiveMonitorFor(cfg.LmSettings));
        row.Set(cfg, "on");
        Assert.Equal("on", row.Get(cfg));
        Assert.Null(cfg.LmSettings);                                  // back to the default: nothing stored
    }
}
