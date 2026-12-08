using System.Buffers.Binary;
using System.Net;
using System.Text;
using Exvs2LmStandin.Config;
using Exvs2LmStandin.Lm;
using Xunit;

namespace Exvs2LmStandin.Tests;

/// <summary>
/// [2026-12-05] Names went blank after a loss (and after a dropped match) when the hook's free-play-never-ends patch kept the
/// player in play. The cab sends ULG 8 type 5 with (seat flag, a1, a2): a1 = 1 for a loss, 2 for a failed match, a2 = 0. The
/// official LM spreads id 4 code 10 with those values and every cab wipes that seat's name block (a2 = 0). KeepNamesOnLeave
/// changes the a2 to 1, the value the official LM spreads when a rental goes on. Ids and names are fake.
/// </summary>
public class KeepNamesOnLeaveTests
{
    const uint CabId = 0x99026441; // fake terminal id
    static readonly IPAddress LmIp = IPAddress.Parse("192.168.1.245");

    static uint U(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o));
    static void W(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), v);
    static ushort Id(byte[] b) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(4));
    static byte[] Card(string chip) => LmParity.Ulg(11, 80, CabId, p => Encoding.ASCII.GetBytes(chip).CopyTo(p, 28));
    static byte[] Prepare(string name) => LmParity.Ulg(12, 160, CabId, p => { Encoding.ASCII.GetBytes(name).CopyTo(p, 36); W(p, 32, 1); W(p, 100, 1); W(p, 104, 2); W(p, 108, 1); W(p, 112, 7); });
    static byte[] Leave(uint a0, uint a1, uint a2) => LmParity.Ulg(8, 56, CabId, p => { W(p, 28, 5); W(p, 32, a0); W(p, 36, a1); W(p, 40, a2); });

    static LmBootResponder Seated(bool keep)
    {
        var lm = new LmBootResponder(LmIp) { KeepNamesOnLeave = keep };
        LmParity.Register(lm, CabId, 0);
        lm.OnUlg(Card("CHIP-FAKE-0"));
        lm.OnUlg(Prepare("FakeA"));
        return lm;
    }

    static byte[] Spread(IReadOnlyList<LmOutbound> outs) => outs.First(o => !o.ToOthers && Id(o.Payload) == 4).Payload;
    static string NameOf(LmBootResponder lm) => Encoding.ASCII.GetString(lm.Local.RecordOf(CabId)!, LmLocalGroup.OffName, 5);

    [Theory]
    [InlineData(1u)] // a loss
    [InlineData(2u)] // a failed (dropped) match
    public void Off_is_the_official_LM_and_wipes_the_name(uint a1)
    {
        var lm = Seated(keep: false);
        var s = Spread(lm.OnUlg(Leave(0, a1, 0)));
        Assert.Equal(10u, U(s, 28));
        Assert.Equal(a1, U(s, 36));
        Assert.Equal(0u, U(s, 40));                                   // every cab wipes the name block
        Assert.NotEqual("FakeA", NameOf(lm));
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public void On_resets_the_seat_but_keeps_the_name(uint a1)
    {
        var lm = Seated(keep: true);
        var outs = lm.OnUlg(Leave(0, a1, 0));
        var s = Spread(outs);
        Assert.Equal(10u, U(s, 28));
        Assert.Equal(a1, U(s, 36));
        Assert.Equal(1u, U(s, 40));                                   // a2 = 1: seat reset, name and card stay
        Assert.Contains(outs, o => o.ToOthers && o.Payload.SequenceEqual(s));
        Assert.Equal("FakeA", NameOf(lm));
        Assert.Equal(0u, U(lm.Local.RecordOf(CabId)!, LmLocalGroup.OffEntryState));
    }

    [Fact]
    public void On_leaves_a_winner_and_an_explicit_a2_alone()
    {
        var lm = Seated(keep: true);
        var win = Spread(lm.OnUlg(Leave(0, 0, 0)));                   // a winner: (0, 0, 0), nothing to keep
        Assert.Equal(0u, U(win, 36)); Assert.Equal(0u, U(win, 40));
        Assert.Equal("FakeA", NameOf(lm));
        var rental = Spread(lm.OnUlg(Leave(0, 2, 1)));                // the official rental values pass through
        Assert.Equal(2u, U(rental, 36)); Assert.Equal(1u, U(rental, 40));
    }

    [Fact]
    public void On_does_not_touch_other_status_types()
    {
        var lm = Seated(keep: true);
        var s = Spread(lm.OnUlg(LmParity.Ulg(8, 56, CabId, p => { W(p, 28, 2); W(p, 32, 0); W(p, 36, 1); W(p, 40, 0); })));
        Assert.Equal(2u, U(s, 28));                                   // a plain entry-state message is untouched
        Assert.Equal(1u, U(s, 36));
        Assert.Equal("FakeA", NameOf(lm));
    }

    [Fact]
    public void The_forwarding_helper_changes_only_a_name_wiping_leave_and_copies()
    {
        var wipe = Leave(0, 1, 0);
        var kept = LmBootResponder.KeepNameOnLeave(wipe);
        Assert.NotSame(wipe, kept);
        Assert.Equal(0u, U(wipe, 40));                                // the cab's own bytes are not touched
        Assert.Equal(1u, U(kept, 40));
        foreach (var same in new[] { Leave(0, 0, 0), Leave(0, 2, 1), Prepare("FakeA"), Card("CHIP-FAKE-0"),
                     LmParity.Ulg(8, 56, CabId, p => { W(p, 28, 2); W(p, 36, 1); }) })
            Assert.Same(same, LmBootResponder.KeepNameOnLeave(same));
    }

    [Fact]
    public void Setting_round_trips_and_is_off_by_default()
    {
        Assert.False(LmBootSettings.KeepNamesOnLeaveFor(null));
        Assert.False(LmBootSettings.KeepNamesOnLeaveFor(new LmBootSettings()));
        var on = new LmBootSettings { KeepNamesOnLeave = true };
        Assert.True(LmBootSettings.KeepNamesOnLeaveFor(on));
        Assert.False(on.IsEmpty);
        Assert.True(on.Clone().KeepNamesOnLeave);
        Assert.Contains("keepNamesOnLeave on (set)", on.Describe());
        Assert.Contains("keepNamesOnLeave=on", on.Summary());
        Assert.Contains("keepNamesOnLeave off", new LmBootSettings().Describe());
        var json = System.Text.Json.JsonSerializer.Serialize(on, new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });
        Assert.Contains("\"keepNamesOnLeave\":true", json);
    }

    [Fact]
    public void Command_line_flag_sets_it()
    {
        var on = new StandinConfig();
        Assert.Empty(CommandLine.Apply(on, new[] { "--lm-keep-names", "on" }));
        Assert.True(LmBootSettings.KeepNamesOnLeaveFor(on.LmSettings));
        var off = new StandinConfig();
        Assert.Empty(CommandLine.Apply(off, new[] { "--lm-keep-names", "off" }));
        Assert.False(LmBootSettings.KeepNamesOnLeaveFor(off.LmSettings));
        Assert.True(CommandLine.Overrides(new[] { "--lm-keep-names", "on" }, "lmSettings"));
    }

    [Fact]
    public void The_application_passes_the_setting_to_its_responder()
    {
        uint A2(bool on)
        {
            var app = new Exvs2LmStandin.Relay.LmApplication(LmIp, bootSettings: on ? new LmBootSettings { KeepNamesOnLeave = true } : null);
            const byte K = Exvs2LmStandin.Session.SessionFraming.MessageKind;
            app.Handle(K, LmParity.Terminal9(CabId, 0), out _, out _);
            app.Handle(K, Prepare("FakeA"), out _, out _);
            return U(Spread(app.Handle(K, Leave(0, 1, 0), out _, out _)), 40);
        }
        Assert.Equal(1u, A2(true));
        Assert.Equal(0u, A2(false));
    }
}
