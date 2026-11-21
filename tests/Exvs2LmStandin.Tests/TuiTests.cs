using System.Net;
using System.Net.Sockets;
using Exvs2LmStandin.Cli;
using Exvs2LmStandin.Cli.Tui;
using Exvs2LmStandin.Config;
using Exvs2LmStandin.Logging;
using Xunit;

namespace Exvs2LmStandin.Tests;

public class AnsiTests
{
    static Func<string, string?> Env(params (string K, string V)[] kv) => k => kv.FirstOrDefault(x => x.K == k).V;

    [Fact] public void ColorsOff_IsNone() => Assert.Equal(ColorMode.None, Ansi.Detect(false, false, Env(("COLORTERM", "truecolor")), false, false));
    [Fact] public void Redirected_IsNone() => Assert.Equal(ColorMode.None, Ansi.Detect(true, true, Env(("COLORTERM", "truecolor")), false, false));
    [Fact] public void NoColorEnv_IsNone() => Assert.Equal(ColorMode.None, Ansi.Detect(true, false, Env(("NO_COLOR", "1")), false, false));
    [Fact] public void DumbTerm_IsNone() => Assert.Equal(ColorMode.None, Ansi.Detect(true, false, Env(("TERM", "dumb")), false, false));
    [Fact] public void ColorTerm_IsTrueColor() => Assert.Equal(ColorMode.TrueColor, Ansi.Detect(true, false, Env(("TERM", "xterm-256color"), ("COLORTERM", "truecolor")), false, false));
    [Fact] public void PlainXterm_Is16() => Assert.Equal(ColorMode.Basic16, Ansi.Detect(true, false, Env(("TERM", "xterm")), false, false));
    [Fact] public void Windows_WithVt_IsTrueColor() => Assert.Equal(ColorMode.TrueColor, Ansi.Detect(true, false, Env(), true, true));
    [Fact] public void Windows_WithoutVt_IsNone() => Assert.Equal(ColorMode.None, Ansi.Detect(true, false, Env(), true, false));

    [Fact]
    public void Sgr_TrueColorUses24Bit_And16UsesBasicCodes()
    {
        Assert.Contains("38;2;212;175;55", Ansi.Sgr(Theme.Accent, ColorMode.TrueColor));
        Assert.Equal("\u001b[1;33m", Ansi.Sgr(Theme.Accent, ColorMode.Basic16));
        Assert.Equal("", Ansi.Sgr(Theme.Accent, ColorMode.None));
    }

    [Fact]
    public void Render_None_IsPlainAscii_NoEscapes()
    {
        var l = new Line().Add("╔═", Theme.Border).Add(" ◄ on ► ", Theme.Accent).Add("▸", Theme.Dim);
        var r = Ansi.Render(l, ColorMode.None, 80);
        Assert.DoesNotContain('\u001b', r);
        Assert.All(r, c => Assert.True(c < 128));
        Assert.Equal("+- < on > >", r);
    }

    [Fact]
    public void Render_CutsAndPadsByVisibleWidth()
    {
        var l = new Line().Add("abcdef", Theme.Accent).Add("ghij", Theme.Text);
        Assert.Equal("abcdefg", Ansi.Render(l, ColorMode.None, 7));
        Assert.Equal("abcdefghij   ", Ansi.Render(l, ColorMode.None, 13, pad: true));
        var colored = Ansi.Render(l, ColorMode.TrueColor, 7);
        Assert.Equal("abcdefg", System.Text.RegularExpressions.Regex.Replace(colored, "\u001b\\[[0-9;]*m", ""));
    }
}

public class ScreenTests
{
    static CabRow Cab(int n, byte? state, bool linked = true) => new(n, $"192.168.1.{50 + n}", n - 1, linked, state, 1, TimeSpan.FromMinutes(3));

    static UiState State(params CabRow[] cabs) => new() { Version = "0.2.0", Listen = "192.168.1.50", Cabs = cabs, Seats = 16 };

    [Theory]
    [InlineData(ColorMode.None)]
    [InlineData(ColorMode.Basic16)]
    [InlineData(ColorMode.TrueColor)]
    public void MainScreen_Fits80x25_With16Cabs(ColorMode mode)
    {
        var s = State(Enumerable.Range(1, 16).Select(i => Cab(i, 10)).ToArray());
        var lines = Screens.Render(s, mode, 79, 24);
        Assert.Equal(24, lines.Count);
        Assert.All(lines, l => Assert.True(l.Width <= 79, $"too wide ({l.Width}): {l.Plain}"));
        var text = string.Join("\n", lines.Select(l => l.Plain));
        for (var i = 1; i <= 16; i++) Assert.Contains($"CAB {i} ", text);
        Assert.Contains("[1] CABS", text);
        Assert.Contains("[0] QUIT", text);
    }

    [Fact]
    public void AsciiFallback_HasNoBoxCharacters()
    {
        var lines = Screens.Render(State(Cab(1, 5)), ColorMode.None, 79, 24).Select(l => Ansi.Render(l, ColorMode.None, 79));
        Assert.All(lines, r => Assert.All(r, c => Assert.True(c < 128, $"non-ASCII '{c}' in: {r}")));
    }

    [Fact]
    public void StatusBadge_FollowsCabsAndErrors()
    {
        Assert.Equal("WAITING FOR CABS", Screens.StatusBadge(State()).Text);
        Assert.Equal("READY", Screens.StatusBadge(State(Cab(1, 2))).Text);
        Assert.Equal("WAITING FOR CABS", Screens.StatusBadge(State(Cab(1, null, linked: false))).Text);
        Assert.Equal("ERROR", Screens.StatusBadge(new UiState { Error = "x", Cabs = new[] { Cab(1, 2) } }).Text);
    }

    [Theory]
    [InlineData(null, false, "CONNECTING")]
    [InlineData((byte)2, true, "CONNECTED")]
    [InlineData((byte)6, true, "CARD IN")]
    [InlineData((byte)10, true, "CARD IN|SEARCHING")]
    [InlineData((byte)5, true, "CARD IN|IN BATTLE")]
    [InlineData((byte)11, true, "TEST MENU")]
    public void CabBadges(byte? state, bool linked, string expected) =>
        Assert.Equal(expected, string.Join("|", Cab(1, state, linked).Badges().Select(b => b.Text)));

    [Fact]
    public void CabLine_ShowsNumberIpAndBadges()
    {
        var l = Screens.CabLine(Cab(1, 5), BoxChars.Ascii).Plain;
        Assert.Contains("CAB 1", l);
        Assert.Contains("192.168.1.51", l);
        Assert.Contains("[CARD IN] [IN BATTLE]", l);
    }

    [Fact]
    public void WaitingScreen_TellsYouWhatToDo()
    {
        var text = string.Join("\n", Screens.Render(State(), ColorMode.None, 79, 24).Select(l => l.Plain));
        Assert.Contains("Ready on 192.168.1.50. Start your game now.", text);
        Assert.Contains("Waiting for cabs", text);
    }

    [Fact]
    public void NoticeLines_UseShortTime_AndNoTechnicalBits()
    {
        var n = new Notice(new DateTime(2026, 11, 17, 15, 4, 59), FriendlyText.Joined(1, "192.168.1.69"), LogLevel.Info);
        Assert.Equal(" 15:04 CAB 1 joined (192.168.1.69)", Screens.NoticeLine(n).Plain);
    }

    [Fact]
    public void Help_ShortAndAdvanced()
    {
        var shortHelp = string.Join("\n", Screens.Help(false).Select(l => l.Plain));
        Assert.Contains("settings", shortHelp);
        Assert.DoesNotContain("loglevel", shortHelp);
        var adv = string.Join("\n", Screens.Help(true).Select(l => l.Plain));
        Assert.Contains("loglevel", adv);
        Assert.Contains("details on|off", adv);
    }
}

public class FriendlyTextTests
{
    [Fact]
    public void Messages_ArePlain()
    {
        foreach (var m in new[] { FriendlyText.Joined(2, "192.168.1.73"), FriendlyText.Left(2, 120), FriendlyText.CardIn(2), FriendlyText.AnotherLm("192.168.1.20"), FriendlyText.ExitSave(1) })
        {
            Assert.DoesNotMatch("port|msg id|ulg|seat|group|ms\\b|0x", m);
            Assert.True(m.Length < 78, m);
        }
        Assert.Equal("CAB 2 left (no response for 2 minutes)", FriendlyText.Left(2, 120));
        Assert.Contains("21-11", FriendlyText.AnotherLm("192.168.1.20"));
    }

    [Fact]
    public void BindFailure_GivesAFix()
    {
        Assert.Contains("already in use", FriendlyText.BindFailure("192.168.1.50", 49000, SocketError.AddressAlreadyInUse)[0]);
        Assert.Contains("isn't an IP address on this PC", FriendlyText.BindFailure("192.168.1.50", 49000, SocketError.AddressNotAvailable)[0]);
        Assert.All(new SocketError?[] { SocketError.AddressAlreadyInUse, SocketError.AddressNotAvailable, SocketError.AccessDenied, null },
            c => Assert.Equal(2, FriendlyText.BindFailure("1.2.3.4", 1, c).Length));
    }
}

public class ConfigFileWriterTests
{
    [Fact]
    public void NoFile_CreatesMinimalJson()
    {
        var t = ConfigFileWriter.SetValue(null, "listen", "192.168.1.50");
        Assert.Equal("192.168.1.50", StandinConfig.FromJson(t).Listen);
    }

    [Fact]
    public void ReplacesValue_KeepsComments()
    {
        var text = "{\n  // my LM IP\n  \"listen\": \"auto\", // keep me\n  \"seats\": 16\n}\n";
        var t = ConfigFileWriter.SetValue(text, "seats", 4);
        Assert.Contains("// my LM IP", t);
        Assert.Contains("// keep me", t);
        Assert.Equal(4, StandinConfig.FromJson(t).Seats);
        t = ConfigFileWriter.SetValue(t, "LISTEN", "10.0.0.5");
        Assert.Equal("10.0.0.5", StandinConfig.FromJson(t).Listen);
        Assert.Contains("// keep me", t);
    }

    [Fact]
    public void AddsMissingKey_WithCommaAfterTrailingComment()
    {
        var text = "{\n  \"listen\": \"auto\" // the IP\n}\n";
        var t = ConfigFileWriter.SetValue(text, "verbose", true);
        var c = StandinConfig.FromJson(t);
        Assert.True(c.Verbose);
        Assert.Equal("auto", c.Listen);
        Assert.Contains("// the IP", t);
    }

    [Fact]
    public void IgnoresKeyInsideComment()
    {
        var text = "{\n  // \"seats\": 3\n  \"seats\": 16\n}";
        var t = ConfigFileWriter.SetValue(text, "seats", 5);
        Assert.Contains("// \"seats\": 3", t);
        Assert.Equal(5, StandinConfig.FromJson(t).Seats);
    }

    [Fact]
    public void Lists_NullsAndBooleans()
    {
        var t = ConfigFileWriter.SetValue("{ \"allowCabs\": [\"1.2.3.4\"] }", "allowCabs", new List<string> { "10.0.0.1", "10.0.0.2" });
        Assert.Equal(new[] { "10.0.0.1", "10.0.0.2" }, StandinConfig.FromJson(t).AllowCabs);
        t = ConfigFileWriter.SetValue(t, "lmSerialFile", null);
        Assert.Null(StandinConfig.FromJson(t).LmSerialFile);
        t = ConfigFileWriter.SetValue(t, "rawPackets", false);
        Assert.False(StandinConfig.FromJson(t).RawPackets);
    }

    [Fact]
    public void EmptyObject_AddsWithoutComma()
    {
        var t = ConfigFileWriter.SetValue("{}", "seats", 2);
        Assert.Equal(2, StandinConfig.FromJson(t).Seats);
    }
}

public class SettingsMenuTests
{
    sealed class Harness
    {
        public StandinConfig Cfg = new() { Listen = "auto" };
        public string? File;
        public readonly List<string> Saved = new();
        public SettingsMenu Menu;
        public Harness()
        {
            Menu = new SettingsMenu(() => Cfg,
                () => new List<(string, IPAddress)> { ("Ethernet", IPAddress.Parse("192.168.1.50")), ("Wi-Fi", IPAddress.Parse("192.168.1.80")) },
                (def, next) => { File = ConfigFileWriter.SetValue(File, def.Key, def.FileValue(next)); Cfg = next; Saved.Add(def.Key); return new SaveResult(true, def.Live ? "Applied now." : "Restart the stand-in to use it."); });
        }
    }

    [Fact]
    public void Catalog_CoversEverySettingInTheConfigFile()
    {
        var keys = System.Text.Json.JsonDocument.Parse(new StandinConfig().ToJson()).RootElement.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var catalog = SettingsCatalog.Everything.Select(s => s.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(keys.OrderBy(k => k), catalog.OrderBy(k => k));
        Assert.Equal(new[] { "listen", "seats" }, SettingsCatalog.Page(SettingPage.Basic).Select(s => s.Key));
    }

    [Fact]
    public void Basic_PickAdapterByNumber_Saves()
    {
        var h = new Harness();
        Assert.True(h.Menu.Handle("1"));
        Assert.Equal(SettingsMenu.Page.AdapterPick, h.Menu.CurrentPage);
        Assert.True(h.Menu.Handle("2"));
        Assert.Equal("192.168.1.80", h.Cfg.Listen);
        Assert.Equal(SettingsMenu.Page.Basic, h.Menu.CurrentPage);
        Assert.Contains("SAVED!", h.Menu.MessageLine()!.Plain);
        Assert.Contains("Restart", h.Menu.MessageLine()!.Plain);
        Assert.Equal("192.168.1.80", StandinConfig.FromJson(h.File!).Listen);
    }

    [Fact]
    public void Basic_Seats_ValidatesRange()
    {
        var h = new Harness();
        h.Menu.Handle("2");
        Assert.Equal(SettingsMenu.Page.Edit, h.Menu.CurrentPage);
        h.Menu.Handle("20");
        Assert.Empty(h.Saved);
        Assert.False(h.Menu.MessageOk);
        Assert.StartsWith("Not saved: 20 is out of range", h.Menu.Message);
        h.Menu.Handle("2");
        h.Menu.Handle("4");
        Assert.Equal(4, h.Cfg.Seats);
    }

    [Fact]
    public void Edit_EmptyCancels()
    {
        var h = new Harness();
        h.Menu.Handle("2");
        h.Menu.Handle("");
        Assert.Empty(h.Saved);
        Assert.Equal("Cancelled.", h.Menu.Message);
    }

    [Fact]
    public void Advanced_ChoiceCycles_AndFreeTextEdits()
    {
        var h = new Harness();
        h.Menu.Handle("a");
        var adv = SettingsCatalog.Page(SettingPage.Advanced).ToList();
        var level = adv.FindIndex(s => s.Key == "logLevel") + 1;
        h.Cfg.LogLevel = "info";
        h.Menu.Handle(level.ToString());
        Assert.Equal("debug", h.Cfg.LogLevel);
        h.Menu.Handle(level.ToString());
        Assert.Equal("error", h.Cfg.LogLevel);
        var allow = adv.FindIndex(s => s.Key == "allowCabs") + 1;
        h.Menu.Handle(allow.ToString());
        h.Menu.Handle("192.168.1.69, 192.168.1.73");
        Assert.Equal(new[] { "192.168.1.69", "192.168.1.73" }, h.Cfg.AllowCabs);
        h.Menu.Handle(allow.ToString());
        h.Menu.Handle("nope");
        Assert.False(h.Menu.MessageOk);
    }

    [Fact]
    public void BackAndQuit()
    {
        var h = new Harness();
        h.Menu.Handle("a");
        h.Menu.Handle("b");
        Assert.Equal(SettingsMenu.Page.Basic, h.Menu.CurrentPage);
        Assert.True(h.Menu.Handle("x"));
        Assert.False(h.Menu.MessageOk);
        Assert.False(h.Menu.Handle("b"));
        Assert.True(h.Menu.Done);
    }

    [Fact]
    public void Render_FitsTheScreen()
    {
        var h = new Harness();
        h.Menu.Handle("a");
        var lines = h.Menu.Render(79, includeMessage: false);
        Assert.True(lines.Count <= 19, $"advanced page has {lines.Count} lines");
        Assert.All(lines, l => Assert.True(l.Width <= 79, l.Plain));
    }
}

public class ConsoleUiTests
{
    internal static UiSource Source(List<CabRow> cabs, List<ConsoleCommand>? seen = null) => new()
    {
        Version = "0.2.0", Listen = () => "192.168.1.50", Seats = () => 16, Cabs = () => cabs, Info = () => new[] { "uptime 0h01m" },
        Command = c => { seen?.Add(c); return c.Kind == CommandKind.Reload ? "Reloaded." : null; },
    };

    [Fact]
    public void LineMode_PrintsStartAndNotices_NoEscapes()
    {
        var w = new StringWriter();
        var ui = new ConsoleUi(w, ColorMode.None, fullScreen: true, Source(new()), () => (80, 25));
        Assert.False(ui.FullScreen); // no colours => no full-screen redraw
        ui.Start();
        ui.Notify(FriendlyText.Joined(1, "192.168.1.69"));
        var text = w.ToString();
        Assert.Contains("Ready on 192.168.1.50. Start your game now.", text);
        Assert.Contains("CAB 1 joined (192.168.1.69)", text);
        Assert.False(text.Contains('\u001b'), "escape codes in line mode");
    }

    [Fact]
    public void Headless_SaysHowToStop()
    {
        var w = new StringWriter();
        new ConsoleUi(w, ColorMode.None, false, Source(new()), () => (80, 25)) { Headless = true }.Start();
        Assert.Contains("Ctrl+C", w.ToString());
    }

    [Fact]
    public void FullScreen_RedrawsOnlyChangedLines()
    {
        var w = new StringWriter();
        var cabs = new List<CabRow>();
        var ui = new ConsoleUi(w, ColorMode.TrueColor, true, Source(cabs), () => (80, 25));
        ui.Start();
        Assert.Contains(Ansi.AltScreenOn, w.ToString());
        w.GetStringBuilder().Clear();
        ui.Redraw(false);
        Assert.DoesNotContain(Ansi.MoveTo(1, 1), w.ToString()); // nothing changed, nothing rewritten
        cabs.Add(new CabRow(1, "192.168.1.69", 3, true, 10, 1, TimeSpan.Zero));
        w.GetStringBuilder().Clear();
        ui.Redraw(false);
        var delta = w.ToString();
        Assert.Contains("SEARCHING", delta);
        Assert.DoesNotContain(Ansi.MoveTo(1, 1), delta); // title box unchanged
        Assert.StartsWith(Ansi.SaveCursor, delta);       // typing position is kept
        ui.Stop();
        Assert.EndsWith(Ansi.AltScreenOff, w.ToString());
    }

    [Fact]
    public void Quit_NeedsConfirmation()
    {
        var ui = new ConsoleUi(new StringWriter(), ColorMode.None, false, Source(new()), () => (80, 25));
        ui.Start();
        Assert.True(ui.Input("0"));
        Assert.False(ui.Input("0"));
        Assert.True(ui.Input("quit"));
        Assert.True(ui.Input("help"));   // cancels the pending quit
        Assert.True(ui.Input("quit"));
        Assert.False(ui.Input("exit"));
    }

    [Fact]
    public void TypedCommands_StillWork()
    {
        var seen = new List<ConsoleCommand>();
        var w = new StringWriter();
        var ui = new ConsoleUi(w, ColorMode.None, false, Source(new(), seen), () => (80, 25));
        ui.Start();
        ui.Input("reload");
        ui.Input("loglevel info");
        ui.Input("details on");
        Assert.True(ui.Verbose);
        ui.Input("help advanced");
        Assert.Equal(new[] { CommandKind.Reload, CommandKind.LogLevel, CommandKind.Details }, seen.Select(c => c.Kind));
        Assert.Contains("Reloaded.", w.ToString());
        Assert.Contains("loglevel", w.ToString());
    }
}

public class LanAddressQualifyingTests
{
    static LanAddress.Candidate C(string nic, string ip, bool gw, int order, bool up = true, bool lo = false) => new(nic, IPAddress.Parse(ip), gw, up, lo, order);

    [Fact]
    public void Qualifying_KeepsLanAdapters_GatewayFirst()
    {
        var list = LanAddress.Qualifying(new[]
        {
            C("lo", "127.0.0.1", false, 0, lo: true),
            C("Wi-Fi", "192.168.1.80", false, 1),
            C("Ethernet", "192.168.1.50", true, 2),
            C("Ethernet", "192.168.1.245", true, 3),
            C("docker0", "172.17.0.1", false, 4),
            C("APIPA", "169.254.3.4", false, 5),
            C("Public", "203.0.113.5", true, 6),
            C("Down", "10.0.0.9", true, 7, up: false),
        }).Select(c => c.Address.ToString()).ToList();
        Assert.Equal(new[] { "192.168.1.50", "192.168.1.245", "192.168.1.80" }, list);
    }

    [Fact]
    public void CommandLine_Overrides()
    {
        Assert.True(CommandLine.Overrides(new[] { "--listen", "1.2.3.4" }, "listen"));
        Assert.True(CommandLine.Overrides(new[] { "--no-raw" }, "rawPackets"));
        Assert.False(CommandLine.Overrides(new[] { "--listen", "1.2.3.4" }, "seats"));
    }
}

public class ConsoleCommandMenuTests
{
    [Theory]
    [InlineData("1", CommandKind.Cabs)]
    [InlineData("2", CommandKind.Settings)]
    [InlineData("3", CommandKind.Help)]
    [InlineData("0", CommandKind.Quit)]
    [InlineData("settings", CommandKind.Settings)]
    [InlineData("help advanced", CommandKind.HelpAdvanced)]
    [InlineData("details", CommandKind.Details)]
    [InlineData("details off", CommandKind.Details)]
    [InlineData("verbose on", CommandKind.Details)]
    public void MenuNumbersAndWords(string line, CommandKind kind) => Assert.Equal(kind, ConsoleCommand.Parse(line).Kind);

    [Fact] public void Details_BadArg_IsInvalid() => Assert.Equal(CommandKind.Invalid, ConsoleCommand.Parse("details maybe").Kind);
}

public class InstanceLockTests
{
    [Fact]
    public void AlreadyRunning_IsPlainAndNamesIp()
    {
        var lines = FriendlyText.AlreadyRunning("192.168.1.50");
        Assert.Contains("192.168.1.50", lines[0]);
        Assert.DoesNotContain("port", lines[0]);
    }

    [Fact]
    public void LockName_IsSafe_AndSecondLockFails()
    {
        var n = FriendlyText.InstanceLockName("192.168.1.50");
        Assert.Equal("exvs2-lm-standin-192_168_1_50", n);
        var path = Path.Combine(Path.GetTempPath(), n + "-test.lock");
        using var first = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<IOException>(() => new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
    }
}

public class LineModeWrapTests
{
    [Fact]
    public void LineMode_DoesNotCutLongNotices()
    {
        var w = new StringWriter();
        var ui = new ConsoleUi(w, ColorMode.None, fullScreen: false, ConsoleUiTests.Source(new()), () => (40, 25)) { Headless = true };
        ui.Start();
        var longText = FriendlyText.AnotherLm("192.168.100.200");
        ui.Notify(longText);
        Assert.Contains("Close it or you'll get error 21-11.", w.ToString());
        Assert.Contains("by ending the process.", w.ToString());
    }
}
