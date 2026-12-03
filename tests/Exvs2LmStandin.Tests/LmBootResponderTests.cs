using System.Buffers.Binary;
using System.Net;
using System.Text.Json;
using Exvs2LmStandin.Lm;
using Exvs2LmStandin.Session;

namespace Exvs2LmStandin.Tests;

/// <summary>Replays the cab side of the real fresh-boot capture and compares our replies with the real LM's.</summary>
public class LmBootResponderTests
{
    private sealed record Ev(string Dir, int Seq, int Kind, byte[] Bytes);

    private static (List<Ev> Events, uint Unix) Load()
    {
        var dir = AppContext.BaseDirectory;
        string? path = null;
        for (var i = 0; i < 8 && path is null; i++)
        {
            var c = Path.Combine(dir, "fixtures", "reallm-freshboot.json");
            if (File.Exists(c)) path = c;
            dir = Path.GetFullPath(Path.Combine(dir, ".."));
        }

        using var doc = JsonDocument.Parse(File.ReadAllText(path!));
        var evs = doc.RootElement.GetProperty("events").EnumerateArray()
            .Select(e => new Ev(e.GetProperty("dir").GetString()!, e.GetProperty("seq").GetInt32(), e.GetProperty("kind").GetInt32(), Convert.FromHexString(e.GetProperty("hex").GetString()!)))
            .ToList();
        return (evs, doc.RootElement.GetProperty("unixTime").GetUInt32());
    }

    private static LmBootResponder NewResponder(uint unix) =>
        new(IPAddress.Parse("192.168.1.245"), 48000, null, () => DateTimeOffset.FromUnixTimeSeconds(unix));

    private static Ev Cab(List<Ev> e, int seq) => e.Single(x => x.Dir == "cab" && x.Seq == seq);
    private static Ev Lm(List<Ev> e, int seq) => e.Single(x => x.Dir == "lm" && x.Seq == seq);

    [Fact]
    public void LmId_DerivedFromAddress()
    {
        Assert.Equal(0xF5026440u, NewResponder(0).LmId);
    }

    [Fact]
    public void Hello_And_Type13_MatchRealLm()
    {
        var (e, unix) = Load();
        var r = NewResponder(unix);
        var hello = r.OnControl(Cab(e, 1).Bytes);
        Assert.Single(hello);
        Assert.Equal(Lm(e, 1).Bytes, hello[0].Payload);

        var t13 = r.OnControl(Cab(e, 2).Bytes);
        Assert.Equal(3, t13.Count);
        // type 0 requests: real ones end with an LM-side pointer; compare everything else.
        Assert.Equal(Lm(e, 2).Bytes[..32], t13[0].Payload[..32]);
        Assert.Equal(Lm(e, 3).Bytes[..32], t13[1].Payload[..32]);
        Assert.Equal(Lm(e, 4).Bytes, t13[2].Payload);
        Assert.Empty(r.OnControl(Cab(e, 7).Bytes)); // cab's type-0 answers need no reply
    }

    [Fact]
    public void BootUlgReplies_MatchRealLm()
    {
        var (e, unix) = Load();
        var r = NewResponder(unix);
        r.OnControl(Cab(e, 1).Bytes);
        // The only intended difference from the 11/17 capture: time rental on by default (2026-11-24), 10r 56 / 9r 260 = 1.
        static byte[] Rental(byte[] b, int off) { var c = (byte[])b.Clone(); Assert.Equal(0, c[off]); c[off] = 1; return c; }
        Assert.Equal(Rental(Lm(e, 5).Bytes, 56), Assert.Single(r.OnUlg(Cab(e, 3).Bytes)).Payload); // 10 -> 10r 1136 B
        Assert.Equal(Lm(e, 6).Bytes, Assert.Single(r.OnUlg(Cab(e, 4).Bytes)).Payload); // 16 -> 16r 640 B
        Assert.Equal(Lm(e, 7).Bytes, Assert.Single(r.OnUlg(Cab(e, 5).Bytes)).Payload); // 17 -> 17r
        var nine = r.OnUlg(Cab(e, 6).Bytes).Where(o => !o.ToOthers).ToList();          // 9 -> push 3 + 9r (+ id 3 relayed to others)
        Assert.Equal(2, nine.Count);
        Assert.Equal(Lm(e, 8).Bytes, nine[0].Payload);
        Assert.Equal(Rental(Lm(e, 9).Bytes, 260), nine[1].Payload);
        var sw = r.OnUlg(Cab(e, 13).Bytes);                                             // 22 -> 22r, later 15
        Assert.Equal(Lm(e, 12).Bytes, sw[0].Payload);
        Assert.Equal(Lm(e, 13).Bytes[..448], sw[1].Payload[..448]);
        Assert.True(sw[1].DelayMs > 0);
        Assert.Empty(r.OnUlg(Cab(e, 11).Bytes));                                        // 31 flag 1: no reply
    }

    [Fact]
    public void StateAndEntryPrepare_MatchRealLm()
    {
        var (e, unix) = Load();
        var r = NewResponder(unix);
        r.OnUlg(Cab(e, 6).Bytes);           // [2026-11-29] the cab registers first (ULG 9), as in the capture
        var st = r.OnUlg(Cab(e, 15).Bytes); // id 8 state 2 -> id 4 + 31 (+ id 4 relayed to other cabs)
        Assert.Equal(3, st.Count);
        Assert.True(st[2].ToOthers);
        Assert.Equal(Lm(e, 14).Bytes[16..40], st[0].Payload[16..40]);
        // +40 was ffffffff in the 11/17 capture; the 12-02 captures show a nonzero per-process stack word there (cosmetic)
        Assert.Equal(LmBootResponder.ProcessWord, BinaryPrimitives.ReadUInt32LittleEndian(st[0].Payload.AsSpan(40)));
        Assert.Equal(Lm(e, 14).Bytes[44..48], st[0].Payload[44..48]);
        Assert.Equal(Lm(e, 15).Bytes[..24], st[1].Payload[..24]);
        var ep = r.OnUlg(Cab(e, 17).Bytes); // id 12 -> id 6 echo
        Assert.Equal(Lm(e, 16).Bytes[..152], ep[0].Payload[..152]);
    }

    [Fact]
    public void ClockSync_ShapesMatchRealLm()
    {
        var (e, unix) = Load();
        var r = NewResponder(unix);
        r.OnControl(Cab(e, 1).Bytes);
        var a = Assert.Single(r.OnClock(Cab(e, 9).Bytes)).Payload;
        var b = Assert.Single(r.OnClock(Cab(e, 10).Bytes)).Payload;
        var realA = Lm(e, 10).Bytes; var realB = Lm(e, 11).Bytes;
        Assert.Equal(40, a.Length); Assert.Equal(128, b.Length);
        Assert.Equal(realA[0], a[0]); Assert.Equal(realA[16..32], a[16..32]);
        Assert.Equal(realB[..8], b[..8]); Assert.Equal(realB[8], b[8]); Assert.Equal(realB[16..], b[16..]);
        Assert.Empty(r.OnClock(Cab(e, 12).Bytes)); // cab's 128 B list: no reply
    }

    [Fact]
    public void Fragments_SplitAt512_LikeRealLm()
    {
        var payload = new byte[3688];
        var parts = SessionFraming.EncodeReliable(9, 1, payload, 2);
        Assert.Equal(8, parts.Count);
        Assert.All(parts, p => Assert.Equal(0xC0, p[0]));
        Assert.Equal(36 + 512, parts[0].Length);
        Assert.Equal(36 + 3688 - 7 * 512, parts[7].Length);
        var rec = SessionFraming.Decode(parts[7]);
        Assert.Equal(0xC0, rec[0].Subtype);
        Assert.Equal(9u, rec[0].Sequence);
        Assert.Single(SessionFraming.EncodeReliable(1, 1, new byte[240], 2));
    }

    [Fact]
    public void TestMenuExit_Ctl3_MatchesRealLm()
    {
        // Real cab ctl 3 and real LM answers (hang capture 2026-11-15; cab id masked as 41640299).
        var req = Convert.FromHexString("30000000030000000000000000000000503820000000000041640299000000000100000" + "0a6000000408c439bf67f0000");
        var realReply = Convert.FromHexString("200000000300010000000000000000000100000000000000408c439bf67f0000");
        var realCtl0 = Convert.FromHexString("2800000000000000000000007e02000040e32000000000004164029900000000");
        var r = new LmBootResponder(IPAddress.Parse("192.168.1.245")).OnControl(req);
        Assert.Equal(2, r.Count);
        Assert.Equal(realCtl0, r[0].Payload[..32]);
        Assert.Equal(realReply, r[1].Payload);
    }

    [Fact]
    public void CardInsert_Id11_MatchesRealLm()
    {
        // Real cab id 11 and LM answers (capture 2026-11-15), chip id replaced with a fake one.
        var req = Convert.FromHexString("500000000b000000000000000000000010526d00000000004f64024930313233343536373839414243444546303132333435363738394142434445460053000000000000f67f000030469fb6f67f0000");
        var realFive = Convert.FromHexString("5000000005000000000000003031323300606d00000000004f6402493031323334353637383941424344454630313233343536373839414243444546005300000100000000000000");
        var realEleven = Convert.FromHexString("200000000b000100000000000200000000000000000000003046" + "9fb6f67f0000");
        var lm = new LmBootResponder(IPAddress.Parse("192.168.1.245"));
        LmParity.Register(lm, 0x4902644f, 0);   // [2026-11-29] registered first, as every cab is
        var r = lm.OnUlg(req);
        Assert.Equal(3, r.Count);
        Assert.Equal(realFive, r[0].Payload[..72]);
        Assert.Equal(80, r[0].Payload.Length);
        Assert.Equal(realEleven, r[1].Payload);
        Assert.True(r[2].ToOthers);
        Assert.Equal(r[0].Payload, r[2].Payload);
    }
}
