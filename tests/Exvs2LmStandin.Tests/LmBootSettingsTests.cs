using System.Buffers.Binary;
using System.Net;
using Exvs2LmStandin.Config;
using Exvs2LmStandin.Lm;
using Exvs2LmStandin.Relay;

namespace Exvs2LmStandin.Tests;

/// <summary>lmSettings: defaults send the captured bytes; each field changes only its own bytes (10r and the 9r copy).</summary>
public class LmBootSettingsTests
{
    private static readonly byte[] Template10 = LmBootSettings.TemplateBootInfo10();
    private static readonly byte[] Template9 = LmBootSettings.TemplateTerminalTable9();

    private static byte[] Request(ushort id, int size = 64)
    {
        var b = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)size);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(4), id);
        for (var i = size - 8; i < size; i++) b[i] = (byte)(0xA0 + i % 8);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(24), 0x1234);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(28), 2);
        return b;
    }

    private static (byte[] R10, byte[] R9) Boot(LmBootSettings? s)
    {
        var r = new LmBootResponder(IPAddress.Parse("192.168.1.245"), 48000, null, () => DateTimeOffset.FromUnixTimeSeconds(1_700_000_000)) { BootSettings = s };
        var r10 = r.OnUlg(Request(10)).Single().Payload;
        var r9 = r.OnUlg(Request(9)).Single(o => o.Why.Contains("terminal table")).Payload;
        return (r10, r9);
    }

    private static int I32(byte[] b, int off) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(off, 4));

    private static List<int> Diff(byte[] a, byte[] b)
    {
        Assert.Equal(a.Length, b.Length);
        return Enumerable.Range(0, a.Length).Where(i => a[i] != b[i]).ToList();
    }

    [Fact]
    public void Template_LayoutMatchesTheLmJsonItCameFrom()
    {
        // Values of 29/testmode_lm.json on the capture PC (11/17): settingFile[0] totals 16, [1..4] 4;
        // [0].networkGroup 0, others -1; [4].useSettingType 2; [4].group[0] battleMode 6, cpuMode 1, trainingMode 2, freePlay 1.
        for (var n = 0; n < 5; n++)
        {
            var rec = LmBootSettings.Record0In10 + LmBootSettings.RecordSize * n;
            Assert.Equal(n == 0 ? 16 : 4, I32(Template10, rec));
            Assert.Equal(n == 0 ? 0 : -1, I32(Template10, rec + 4));
            Assert.Equal(n == 4 ? 2 : 0, I32(Template10, rec + 8));
            Assert.Equal(n == 0 ? 16 : 4, I32(Template10, rec + 12));
            Assert.Equal(4, I32(Template10, rec + 52));
            Assert.Equal(4, I32(Template10, rec + 92));
            // tail: attractSound 2, battleBgm 0, three coin costs 1, timeRentalCost 5
            Assert.Equal(new[] { 2, 0, 1, 1, 1, 5 }, Enumerable.Range(0, 6).Select(k => I32(Template10, rec + 132 + 4 * k)));
        }
        var r4g0 = LmBootSettings.Record0In10 + LmBootSettings.RecordSize * 4 + LmBootSettings.OffGroups;
        Assert.Equal(new[] { 4, 6, 1, 2 }, Enumerable.Range(0, 4).Select(k => I32(Template10, r4g0 + 4 * k)));
        Assert.Equal(1, I32(Template10, r4g0 + 36));
        // 9r repeats 10r[28..385) at 232.
        Assert.Equal(Template10[28..LmBootSettings.Mirror9End], Template9[232..(LmBootSettings.Mirror9End + LmBootSettings.Mirror9Delta)]);
    }

    [Fact]
    public void Default_IsByteIdenticalToTheOldTemplate()
    {
        var (old10, old9) = Boot(null);
        foreach (var s in new[] { new LmBootSettings(), new LmBootSettings { Groups = new() { null, new LmGroupSettings() }, Raw = new() } })
        {
            var (n10, n9) = Boot(s);
            Assert.Equal(old10, n10);
            Assert.Equal(old9, n9);
            Assert.True(s.IsEmpty);
        }
        var direct = (byte[])Template10.Clone();
        new LmBootSettings().ApplyTo10(direct);
        Assert.Equal(Template10, direct);
    }

    [Fact]
    public void SettingTheTemplateValues_ChangesNothing()
    {
        var s = new LmBootSettings { TotalConnectionNum = 16 };
        var g = s.Group(0);
        g.ConnectionNum = 16; g.BattleMode = 0; g.CpuMode = 0; g.TrainingMode = 0; g.FreePlay = 0; g.TimeRental = 1; // time rental is on in the template since 2026-11-24
        Assert.Equal(Boot(null), Boot(s), new PairEq());
    }

    private sealed class PairEq : IEqualityComparer<(byte[], byte[])>
    {
        public bool Equals((byte[], byte[]) x, (byte[], byte[]) y) => x.Item1.SequenceEqual(y.Item1) && x.Item2.SequenceEqual(y.Item2);
        public int GetHashCode((byte[], byte[]) o) => 0;
    }

    public static IEnumerable<object[]> Fields() => new[]
    {
        new object[] { "total", -1, 28, 7 },
        new object[] { "connectionNum", 0, 40, 9 },
        new object[] { "battleMode", 0, 44, 3 },
        new object[] { "cpuMode", 0, 48, 1 },
        new object[] { "trainingMode", 0, 52, 2 },
        new object[] { "freePlay", 0, 76, 0 },  // off; on also writes timeRental (see FreePlay_on_...)
        new object[] { "timeRental", 0, 56, 0 },   // template has 1 (on by default); 0 turns it off
        new object[] { "timeRental", 2, 136, 1 },
        new object[] { "battleMode", 2, 124, 5 },
    };

    [Theory]
    [MemberData(nameof(Fields))]
    public void EachField_PatchesOnlyItsBytes(string field, int group, int off10, int value)
    {
        var s = new LmBootSettings();
        if (field == "total") s.TotalConnectionNum = value; else s.Group(group).Set(field, value);
        Assert.Empty(s.Validate());
        var (old10, old9) = Boot(null);
        var (n10, n9) = Boot(s);
        Assert.Equal(Enumerable.Range(off10, 4).Where(i => old10[i] != n10[i]), Diff(old10, n10));
        Assert.Equal(value, I32(n10, off10));
        Assert.Equal(Enumerable.Range(off10 + LmBootSettings.Mirror9Delta, 4).Where(i => old9[i] != n9[i]), Diff(old9, n9));
        Assert.Equal(value, I32(n9, off10 + LmBootSettings.Mirror9Delta));
    }

    [Fact]
    public void FreePlay_on_with_time_rental_unset_also_writes_time_rental_off()
    {
        var s = new LmBootSettings();
        s.Group(0).Set("freePlay", 1);
        Assert.Empty(s.Validate());
        var (old10, old9) = Boot(null);
        var (n10, n9) = Boot(s);
        Assert.Equal(1, I32(n10, 76));
        Assert.Equal(0, I32(n10, 56));
        Assert.Equal(new[] { 56, 76 }, Diff(old10, n10));
        Assert.Equal(1, I32(n9, 76 + LmBootSettings.Mirror9Delta));
        Assert.Equal(0, I32(n9, 56 + LmBootSettings.Mirror9Delta));
    }

    [Fact]
    public void Explicit_time_rental_is_kept_when_free_play_is_on()
    {
        var s = new LmBootSettings();
        s.Group(0).Set("freePlay", 1);
        s.Group(0).Set("timeRental", 1);
        Assert.Empty(s.Validate());
        var (n10, _) = Boot(s);
        Assert.Equal(1, I32(n10, 76));
        Assert.Equal(1, I32(n10, 56));
    }

    [Fact]
    public void TimeRental_Group0_Is10rOffset56_9rOffset260_AndRoundTrips()
    {
        // 2026-11-24: the official LM's testmode_lm.json changed only settingFile[0].group[0].timeRental (0 -> 1).
        Assert.Equal(56, LmBootSettings.Record0In10 + LmBootSettings.OffGroups + LmBootSettings.GroupTimeRental);
        // On by default (2026-11-24): no lmSettings = the template = time rental on, in 10r and the 9r copy.
        Assert.Equal(1, I32(Template10, 56));
        Assert.Equal(1, I32(Template9, 260));
        var (d10, d9) = Boot(null);
        Assert.Equal(1, I32(d10, 56));
        Assert.Equal(1, I32(d9, 260));
        Assert.Null(new StandinConfig().LmSettings);
        // Explicit 0 (an operator who saved Off) stays off.
        var off = StandinConfig.FromJson("""{ "lmSettings": { "groups": [ { "timeRental": 0 } ] } }""");
        Assert.Empty(off.Validate());
        var (o10, o9) = Boot(off.LmSettings);
        Assert.Equal(0, I32(o10, 56));
        Assert.Equal(0, I32(o9, 260));
        Assert.Equal(new[] { 56, 57, 58, 59 }.Where(i => d10[i] != o10[i]), Diff(d10, o10));
        var c = StandinConfig.FromJson("""{ "lmSettings": { "groups": [ { "timeRental": 1 } ] } }""");
        Assert.Empty(c.Validate());
        Assert.Equal(1, c.LmSettings!.Groups![0]!.TimeRental);
        Assert.False(c.LmSettings.IsEmpty);
        Assert.Equal("groups[0].timeRental=1", c.LmSettings.Summary());
        Assert.Contains(c.LmSettings.Describe(), l => l.Contains("timeRental 1 (set)"));
        var (n10, n9) = Boot(c.LmSettings);
        Assert.Equal(1, I32(n10, 56));
        Assert.Equal(1, I32(n9, 260));
        Assert.Equal(1, c.LmSettings.Clone().Groups![0]!.TimeRental);
        var cl = new StandinConfig();
        Assert.Empty(CommandLine.Apply(cl, new[] { "--lm-time-rental", "1" }));
        Assert.Equal(1, cl.LmSettings!.Groups![0]!.TimeRental);
    }

    [Fact]
    public void Raw_PatchesOnly10rOutsideTheMirroredPart()
    {
        var s = new LmBootSettings { Raw = new() { new LmRawPatch { Offset = 600, Value = 9 }, new LmRawPatch { Offset = 172, Value = 3 } } };
        Assert.Empty(s.Validate());
        var (old10, old9) = Boot(null);
        var (n10, n9) = Boot(s);
        Assert.Equal(new[] { 172, 600 }, Diff(old10, n10));
        Assert.Equal(new[] { 172 + LmBootSettings.Mirror9Delta }, Diff(old9, n9));
    }

    [Theory]
    [InlineData("total", 0)]
    [InlineData("total", 17)]
    [InlineData("connectionNum", 0)]
    [InlineData("battleMode", 7)]
    [InlineData("battleMode", -1)]
    [InlineData("cpuMode", 2)]
    [InlineData("trainingMode", 3)]
    [InlineData("freePlay", 2)]
    [InlineData("timeRental", 2)]
    [InlineData("timeRental", -1)]
    public void Validate_RejectsOutOfRange(string field, int v)
    {
        var s = new LmBootSettings();
        if (field == "total") s.TotalConnectionNum = v; else s.Group(0).Set(field, v);
        Assert.Single(s.Validate());
    }

    [Theory]
    [InlineData(16)] [InlineData(27)] [InlineData(808)] [InlineData(2000)]
    public void Validate_RejectsRawOutsideTheRecords(int off)
    {
        Assert.Single(new LmBootSettings { Raw = new() { new LmRawPatch { Offset = off, Value = 1 } } }.Validate());
    }

    [Fact]
    public void Validate_RejectsAFourthGroup()
    {
        var s = new LmBootSettings();
        s.Group(3).FreePlay = 1;
        Assert.NotEmpty(s.Validate());
    }

    [Fact]
    public void Config_ParsesLmSettings_AndRejectsUnknownKeys()
    {
        var c = StandinConfig.FromJson("""{ "lmSettings": { "totalConnectionNum": 8, "groups": [ { "freePlay": 1, "cpuMode": 1 } ] } }""");
        Assert.Equal(8, c.LmSettings!.TotalConnectionNum);
        Assert.Equal(1, c.LmSettings.Groups![0]!.FreePlay);
        Assert.Empty(c.Validate());
        Assert.Contains("lmSettings", c.Describe(null, "x", "y").Single(l => l.StartsWith("lmSettings")));
        Assert.Throws<ConfigException>(() => StandinConfig.FromJson("""{ "lmSettings": { "coinsPerCredit": 2 } }"""));
        var bad = StandinConfig.FromJson("""{ "lmSettings": { "groups": [ { "freePlay": 5 } ] } }""");
        Assert.Contains(bad.Validate(), e => e.StartsWith("lmSettings.groups[0].freePlay"));
        Assert.Null(StandinConfig.FromJson("{}").LmSettings);
    }

    [Fact]
    public void Config_LmSettingsNeedARestart_AndCloneIsDeep()
    {
        var a = new StandinConfig();
        var b = a.Clone();
        b.LmSettings = new LmBootSettings();
        Assert.DoesNotContain("lmSettings", StandinConfig.RestartRequired(a, b)); // empty == unset
        b.LmSettings.Group(0).FreePlay = 1;
        Assert.Contains("lmSettings", StandinConfig.RestartRequired(a, b));
        var c = b.Clone();
        c.LmSettings!.Group(0).FreePlay = 0;
        Assert.Equal(1, b.LmSettings.Groups![0]!.FreePlay);
    }

    [Fact]
    public void CommandLine_SetsGroupZero()
    {
        var c = new StandinConfig();
        var errs = CommandLine.Apply(c, new[] { "--lm-free-play", "1", "--lm-battle-mode", "0", "--lm-cpu-mode", "1", "--lm-training-mode", "2", "--lm-connection-num", "8", "--lm-total-connections", "8" });
        Assert.Empty(errs);
        var g = c.LmSettings!.Groups![0]!;
        Assert.Equal((1, 0, 1, 2, 8), (g.FreePlay, g.BattleMode, g.CpuMode, g.TrainingMode, g.ConnectionNum));
        Assert.Equal(8, c.LmSettings.TotalConnectionNum);
        Assert.True(CommandLine.Overrides(new[] { "--lm-free-play", "1" }, "lmSettings"));
        Assert.Empty(c.Validate());
    }

    [Fact]
    public void SettingsMenu_EditsAndClearsBackToTemplate()
    {
        var free = SettingsCatalog.Page(SettingPage.Lm).Single(s => s.Label == "LM: free play");
        var cfg = new StandinConfig();
        Assert.Equal("template (0)", free.Get(cfg));
        var (next, err) = SettingsCatalog.TryChange(cfg, free, "1");
        Assert.Null(err);
        Assert.Equal("1", free.Get(next!));
        Assert.Null(cfg.LmSettings);
        var (back, err2) = SettingsCatalog.TryChange(next!, free, "template");
        Assert.Null(err2);
        Assert.Null(back!.LmSettings);
        var (_, err3) = SettingsCatalog.TryChange(cfg, free, "3");
        Assert.NotNull(err3);
    }

    [Fact]
    public void ConfigFileWriter_ReplacesTheWholeObject()
    {
        var s = new LmBootSettings();
        s.Group(0).FreePlay = 1;
        var text = "{\n  // c\n  \"seats\": 4,\n  \"lmSettings\": { \"groups\": [ { \"cpuMode\": 1 } ] },\n  \"verbose\": true\n}\n";
        var outText = ConfigFileWriter.SetValue(text, "lmSettings", s);
        var c = StandinConfig.FromJson(outText);
        Assert.Equal(1, c.LmSettings!.Groups![0]!.FreePlay);
        Assert.Null(c.LmSettings.Groups[0]!.CpuMode);
        Assert.True(c.Verbose);
        Assert.Contains("// c", outText);
        var added = ConfigFileWriter.SetValue("{\n  \"seats\": 4\n}\n", "lmSettings", s);
        Assert.Equal(1, StandinConfig.FromJson(added).LmSettings!.Groups![0]!.FreePlay);
        var cleared = ConfigFileWriter.SetValue(outText, "lmSettings", null);
        Assert.Null(StandinConfig.FromJson(cleared).LmSettings);
    }

    [Fact]
    public void HubLmsFile_CarriesLmSettingsPerLm()
    {
        var dir = Directory.CreateTempSubdirectory("lmset-").FullName;
        try
        {
            var p = Path.Combine(dir, "lms.json");
            File.WriteAllText(p, """{ "lms": [ { "id": "main" }, { "id": "free", "lmSettings": { "groups": [ { "freePlay": 1 } ] } } ] }""");
            var c = LmCatalog.Load(p);
            Assert.Null(c.Lms.Single(l => l.Id == "main").LmSettings);
            Assert.Equal(1, c.Lms.Single(l => l.Id == "free").LmSettings!.Groups![0]!.FreePlay);

            File.WriteAllText(p, """{ "lms": [ { "id": "bad", "lmSettings": { "groups": [ { "battleMode": 9 } ] } } ] }""");
            Assert.Contains("battleMode", Assert.Throws<ArgumentException>(() => LmCatalog.Load(p)).Message);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void LmApplication_SendsItsSettings()
    {
        var s = new LmBootSettings();
        s.Group(0).FreePlay = 1;
        var app = new LmApplication(IPAddress.Parse("192.168.1.10"), bootSettings: s);
        var r = app.Handle(Exvs2LmStandin.Session.SessionFraming.MessageKind, Request(10), out _, out _);
        Assert.Equal(1, I32(r.Single().Payload, 76));
        var plain = new LmApplication(IPAddress.Parse("192.168.1.10")).Handle(Exvs2LmStandin.Session.SessionFraming.MessageKind, Request(10), out _, out _);
        Assert.Equal(0, I32(plain.Single().Payload, 76));
    }
}

public class LmSettingsMenuTests
{
    [Fact]
    public void LmPage_OpensFromBasic_CyclesFreePlay_AndFits()
    {
        StandinConfig cfg = new();
        string? saved = null;
        var menu = new Exvs2LmStandin.Cli.Tui.SettingsMenu(() => cfg, () => Array.Empty<(string, IPAddress)>(), (def, next) =>
        {
            saved = ConfigFileWriter.SetValue(saved, def.Key, def.FileValue(next));
            cfg = next;
            return new Exvs2LmStandin.Cli.Tui.SaveResult(true, "ok");
        });
        Assert.True(menu.Handle("l"));
        Assert.Equal(Exvs2LmStandin.Cli.Tui.SettingsMenu.Page.Lm, menu.CurrentPage);
        var lines = menu.Render(79, includeMessage: false);
        Assert.True(lines.Count <= 19, $"LM page has {lines.Count} lines");
        Assert.All(lines, l => Assert.True(l.Width <= 79, l.Plain));
        var n = SettingsCatalog.Page(SettingPage.Lm).ToList().FindIndex(s => s.Label == "LM: free play") + 1;
        Assert.True(menu.Handle(n.ToString()));   // template -> 0
        Assert.True(menu.Handle(n.ToString()));   // 0 -> 1
        Assert.Equal(1, StandinConfig.FromJson(saved!).LmSettings!.Groups![0]!.FreePlay);
        Assert.True(menu.Handle(n.ToString()));   // 1 -> template
        Assert.Null(StandinConfig.FromJson(saved!).LmSettings);
    }
}
