using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Exvs2LmStandin.Relay;
using Exvs2LmStandin.Seat;
using Xunit;
using SimCab = Exvs2LmStandin.Tests.RelayEndToEndTests.SimCab;

namespace Exvs2LmStandin.Tests;

/// <summary>Fake testmode_pcb.json files in the real layout (svd1 + JSON body + trailing bytes).</summary>
static class FakePcb
{
    public static string Body(int seat, bool typeFirst = false) =>
        "{\n  \"format_version\": 1,\n  \"storage\": {\n" +
        "    \".TestModeParam.debugParam.keyDelay\": {\n      \"value\": 4,\n      \"type\": 1\n    },\n" +
        (typeFirst
            ? $"    \".TestModeParam.game.networkId\": {{\n      \"type\": 1,\n      \"value\": {seat}\n    }},\n"
            : $"    \".TestModeParam.game.networkId\": {{\n      \"value\": {seat},\n      \"type\": 1\n    }},\n") +
        "    \".TestModeParam.gameServerPcb.settingFile.[0].group.[0].battleMode\": {\n      \"value\": 0,\n      \"type\": 1\n    },\n" +
        "    \".TestModeParam.clockSetting.timeOffset\": {\n      \"value\": \"0 0\",\n      \"type\": 3\n    }\n  }\n}";

    public static byte[] Bytes(int seat, bool typeFirst = false, byte[]? trailing = null) =>
        PcbSeatFile.Pack(1, Encoding.UTF8.GetBytes(Body(seat, typeFirst)), trailing ?? new byte[] { 0, 0, 0, 7, 9, 0xff });

    public static string Write(string dir, byte[] bytes)
    {
        var d29 = Directory.CreateDirectory(Path.Combine(dir, "29")).FullName;
        var f = Path.Combine(d29, PcbSeatFile.FileName);
        File.WriteAllBytes(f, bytes);
        return f;
    }

    public static string TempDir() => Directory.CreateTempSubdirectory("seatcfg-").FullName;
}

public class PcbSeatFileTests
{
    [Theory]
    [InlineData(3, 15, false)]
    [InlineData(15, 3, false)]
    [InlineData(1, 16, true)]
    public void Write_ChangesOnlyTheTerminalNumber_BacksUp_ReadsBack(int from, int to, bool typeFirst)
    {
        var dir = FakePcb.TempDir();
        var original = FakePcb.Bytes(from, typeFirst);
        var f = FakePcb.Write(dir, original);
        Assert.Equal(from, PcbSeatFile.Read(f).Seat);

        var r = PcbSeatFile.Write(f, to, new DateTime(2026, 11, 18, 9, 30, 0));
        Assert.Equal(PcbSeatStatus.Ok, r.Status);
        Assert.Equal(from, r.Previous);
        Assert.Equal(to, PcbSeatFile.Read(f).Seat);
        Assert.Equal(f + ".bak-seat-20261118-093000", r.Backup);
        Assert.Equal(original, File.ReadAllBytes(r.Backup!));

        // Exactly the file we'd expect: same body with only those digits changed, same trailing bytes, valid hash.
        Assert.Equal(FakePcb.Bytes(to, typeFirst), File.ReadAllBytes(f));
        var now = File.ReadAllBytes(f);
        Assert.Equal("svd1", Encoding.ASCII.GetString(now, 0, 4));
        var len = (int)BitConverter.ToUInt64(now, 8);
        var hashed = now.AsSpan(0, 16).ToArray().Concat(now.AsSpan(36, len).ToArray()).ToArray();
        Assert.Equal(SHA1.HashData(hashed), now.AsSpan(16, 20).ToArray());
        Assert.Equal(new byte[] { 0, 0, 0, 7, 9, 0xff }, now.AsSpan(36 + len).ToArray());
        Assert.False(File.Exists(f + ".seat-tmp"));
    }

    [Fact]
    public void SameSeat_IsUnchanged_NoBackup()
    {
        var dir = FakePcb.TempDir();
        var f = FakePcb.Write(dir, FakePcb.Bytes(7));
        var r = PcbSeatFile.Write(f, 7);
        Assert.Equal(PcbSeatStatus.Unchanged, r.Status);
        Assert.True(r.Ok);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(f)!, "*.bak-seat-*"));
    }

    public static IEnumerable<object[]> BadFiles()
    {
        var good = FakePcb.Bytes(3);
        var magic = (byte[])good.Clone(); magic[0] = (byte)'x';
        var hash = (byte[])good.Clone(); hash[20] ^= 1;
        var v2 = PcbSeatFile.Pack(1, Encoding.UTF8.GetBytes(FakePcb.Body(3)), Array.Empty<byte>()); v2[4] = 2;
        byte[] Wrap(string body) => PcbSeatFile.Pack(1, Encoding.UTF8.GetBytes(body), Array.Empty<byte>());
        yield return new object[] { "magic", magic };
        yield return new object[] { "checksum", hash };
        yield return new object[] { "version", v2 };
        yield return new object[] { "short", new byte[] { 1, 2, 3 } };
        yield return new object[] { "no key", Wrap("{\"format_version\":1,\"storage\":{\"a\":{\"value\":1}}}") };
        yield return new object[] { "twice", Wrap("{\"storage\":{\".TestModeParam.game.networkId\":{\"value\":1},\".TestModeParam.game.networkId\":{\"value\":2}}}") };
        yield return new object[] { "string", Wrap("{\"storage\":{\".TestModeParam.game.networkId\":{\"value\":\"3\"}}}") };
        yield return new object[] { "float", Wrap("{\"storage\":{\".TestModeParam.game.networkId\":{\"value\":3.0}}}") };
        yield return new object[] { "negative", Wrap("{\"storage\":{\".TestModeParam.game.networkId\":{\"value\":-3}}}") };
        yield return new object[] { "no value", Wrap("{\"storage\":{\".TestModeParam.game.networkId\":{\"type\":1}}}") };
        yield return new object[] { "not json", Wrap("{\"storage\": nope") };
    }

    [Theory]
    [MemberData(nameof(BadFiles))]
    public void UnexpectedLayout_IsRefused_FileUntouched_NoBackup(string why, byte[] bytes)
    {
        _ = why;
        var dir = FakePcb.TempDir();
        var f = FakePcb.Write(dir, bytes);
        var r = PcbSeatFile.Write(f, 9);
        Assert.False(r.Ok);
        Assert.Equal(bytes, File.ReadAllBytes(f));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(f)!, "*.bak-seat-*"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(17)]
    public void SeatOutOfRange_IsRefused(int seat)
    {
        var f = FakePcb.Write(FakePcb.TempDir(), FakePcb.Bytes(3));
        Assert.Equal(PcbSeatStatus.BadSeat, PcbSeatFile.Write(f, seat).Status);
        Assert.Equal(3, PcbSeatFile.Read(f).Seat);
    }

    [Fact]
    public void Resolve_AcceptsFile_GameFolder_Or29Folder_AndFindsGameRoot()
    {
        var dir = FakePcb.TempDir();
        var f = FakePcb.Write(dir, FakePcb.Bytes(3));
        Assert.Equal(f, PcbSeatFile.Resolve(dir));
        Assert.Equal(f, PcbSeatFile.Resolve(Path.Combine(dir, "29")));
        Assert.Equal(f, PcbSeatFile.Resolve("\"" + f + "\""));
        Assert.Equal(Path.GetFullPath(dir), PcbSeatFile.GameRoot(f));
        Assert.Equal(PcbSeatStatus.NotFound, PcbSeatFile.Read(Path.Combine(dir, "nope.json")).Status);
    }

    [Fact]
    public void Backups_KeepTheLastTen()
    {
        var f = FakePcb.Write(FakePcb.TempDir(), FakePcb.Bytes(1));
        var t = new DateTime(2026, 11, 18, 9, 0, 0);
        for (var i = 0; i < 14; i++)
        {
            Assert.Equal(PcbSeatStatus.Ok, PcbSeatFile.Write(f, i % 2 == 0 ? 2 : 1, t.AddSeconds(i)).Status);
            File.SetLastWriteTimeUtc(PcbSeatFile.Write(f, i % 2 == 0 ? 2 : 1).Backup ?? f, DateTime.UtcNow); // unchanged: no backup
        }
        Assert.Equal(PcbSeatFile.KeepBackups, Directory.GetFiles(Path.GetDirectoryName(f)!, "*.bak-seat-*").Length);
    }
}

public class SeatChangerTests
{
    sealed class FakeRunning(string? why) : ICabRunningCheck
    {
        public string? Why = why;
        public string? Running(string? gameRoot, int? seat) => Why;
    }

    const string Code = "K7M2Q9XD";

    static (SeatChanger C, string File, FakeRunning Run) Make(bool allow, int seat = 3, string? running = null, bool configured = true)
    {
        var dir = FakePcb.TempDir();
        var f = FakePcb.Write(dir, FakePcb.Bytes(seat));
        var run = new FakeRunning(running);
        return (new SeatChanger(new SeatChangeOptions { AllowSeatChange = allow, PcbConfigPath = configured ? dir : null, PairCode = Code }, run), f, run);
    }

    [Fact]
    public void Off_RefusesSet_ButReportsStatus()
    {
        var (c, f, _) = Make(allow: false);
        var before = File.ReadAllBytes(f);
        var r = c.Handle(new SeatCommand("1", "set", 15, Code));
        Assert.Equal(SeatStatus.Off, r.Status);
        Assert.Equal(before, File.ReadAllBytes(f));
        var st = c.Handle(new SeatCommand("2", "status", null, Code));
        Assert.Equal(SeatStatus.Status, st.Status);
        Assert.False(st.Allow);
        Assert.Null(st.CabSeat);   // off: nothing about the cab is reported
        Assert.Equal("2", st.Id);
    }

    [Fact]
    public void NotConfigured_IsSaid()
    {
        var (c, _, _) = Make(allow: true, configured: false);
        Assert.Equal(SeatStatus.NotConfigured, c.Handle(new SeatCommand("1", "set", 15, Code)).Status);
        Assert.False(c.Status().Configured);
        var missing = new SeatChanger(new SeatChangeOptions { AllowSeatChange = true, PcbConfigPath = Path.Combine(FakePcb.TempDir(), "none"), PairCode = Code }, new FakeRunning(null));
        Assert.Equal(SeatStatus.NotConfigured, missing.Handle(new SeatCommand("1", "set", 15, Code)).Status);
    }

    [Fact]
    public void CabRunning_Refuses_FileUntouched()
    {
        var (c, f, _) = Make(allow: true, running: "the game (vsac29_Release) is running");
        var before = File.ReadAllBytes(f);
        var r = c.Handle(new SeatCommand("1", "set", 15, Code));
        Assert.Equal(SeatStatus.CabRunning, r.Status);
        Assert.True(r.CabRunning);
        Assert.Equal(3, r.CabSeat);
        Assert.Equal(before, File.ReadAllBytes(f));
    }

    [Fact]
    public void Allowed_Closed_Sets_ThenSameSeatIsOk()
    {
        var (c, f, run) = Make(allow: true);
        var r = c.Handle(new SeatCommand("1", "set", 15, Code));
        Assert.Equal(SeatStatus.Ok, r.Status);
        Assert.Equal(15, r.CabSeat);
        Assert.Equal(15, PcbSeatFile.Read(f).Seat);
        run.Why = "running";   // already on that seat: fine even while running, nothing written
        Assert.Equal(SeatStatus.Ok, c.Handle(new SeatCommand("2", "set", 15, Code)).Status);
        Assert.Equal(SeatStatus.BadSeat, c.Handle(new SeatCommand("3", "set", 0, Code)).Status);
    }

    [Fact]
    public void BadFile_IsReported_NotWritten()
    {
        var dir = FakePcb.TempDir();
        var f = FakePcb.Write(dir, new byte[] { 1, 2, 3, 4 });
        var c = new SeatChanger(new SeatChangeOptions { AllowSeatChange = true, PcbConfigPath = f, PairCode = Code }, new FakeRunning(null));
        Assert.Equal(SeatStatus.BadFile, c.Handle(new SeatCommand("1", "set", 5, Code)).Status);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(f));
    }

    [Fact]
    public void WrongOrMissingPairCode_RefusesSetAndStatus_FileUntouched()
    {
        var (c, f, _) = Make(allow: true);
        var before = File.ReadAllBytes(f);
        foreach (var code in new string?[] { null, "", "AAAA-BBBB", "K7M2Q9X" })
        {
            Assert.Equal(SeatStatus.PairCodeWrong, c.Handle(new SeatCommand("1", "set", 15, code)).Status);
            var st = c.Handle(new SeatCommand("2", "status", null, code));
            Assert.Equal(SeatStatus.PairCodeWrong, st.Status);
            Assert.Null(st.CabSeat);
        }
        Assert.Equal(before, File.ReadAllBytes(f));
        Assert.Equal(SeatStatus.Ok, c.Handle(new SeatCommand("3", "set", 15, "k7m2-q9xd")).Status); // same code, typed loosely
        var noCode = new SeatChanger(new SeatChangeOptions { AllowSeatChange = true, PcbConfigPath = Path.GetDirectoryName(Path.GetDirectoryName(f)) }, new FakeRunning(null));
        Assert.Equal(SeatStatus.PairCodeWrong, noCode.Handle(new SeatCommand("4", "set", 2, "")).Status); // a relay without a code refuses all
    }

    [Fact]
    public void PairCode_IsMadeOnce_ReadBack_Normalized()
    {
        var path = Path.Combine(FakePcb.TempDir(), "seat-pair.code");
        var a = SeatPairCode.LoadOrCreate(path);
        Assert.Matches("^[A-HJ-NP-Z2-9]{8}$", a);
        Assert.Equal(a, SeatPairCode.LoadOrCreate(path));
        Assert.Contains("-", File.ReadAllText(path));
        Assert.True(SeatPairCode.Matches(a, SeatPairCode.Show(a).ToLowerInvariant()));
        Assert.False(SeatPairCode.Matches(a, null));
        Assert.False(SeatPairCode.Matches(null, a));
    }

    [Fact]
    public void Options_ConfigFile_ThenFlagsWin_DefaultOff()
    {
        Assert.False(SeatChangeOptions.From(null, null, null).AllowSeatChange);
        var o = SeatChangeOptions.From("{ \"allowSeatChange\": true, \"pcbConfigPath\": \"E:\\\\g\\\\29\\\\testmode_pcb.json\", // c\n }", null, null);
        Assert.True(o.AllowSeatChange);
        Assert.Equal(@"E:\g\29\testmode_pcb.json", o.PcbConfigPath);
        Assert.False(SeatChangeOptions.From("{\"allowSeatChange\":true}", false, null).AllowSeatChange);
        Assert.True(SeatChangeOptions.From("{\"AllowSeatChange\":false}", true, "x").AllowSeatChange);
        Assert.Equal("x", SeatChangeOptions.From("{\"pcbConfigPath\":\"y\"}", null, "x").PcbConfigPath);
        Assert.False(SeatChangeOptions.From("{\"allowSeatChange\":\"yes\"}", null, null).AllowSeatChange); // only JSON true
    }

    [Fact]
    public void DefaultCheck_LiveLinkFromThisPcOnTheSeat_CountsAsRunning()
    {
        var check = new DefaultCabRunningCheck(seat => seat == 4 ? new[] { IPAddress.Loopback } : seat == 5 ? new[] { IPAddress.Parse("203.0.113.9") } : Array.Empty<IPAddress>());
        var root = FakePcb.TempDir(); // no game process runs from a fresh temp folder
        Assert.NotNull(check.Running(root, 4));
        Assert.Null(check.Running(root, 5));   // another PC's cab on that seat: not this cab
        Assert.Null(check.Running(root, 6));
    }

    // EXVS2IB_V29_P2 used to match EXVS2IB_V29 because the check used StartsWith on the folder path.
    static string Exe(params string[] parts) => Path.Combine(Path.Combine(parts), "vsac29_Release.exe");

    [Fact]
    public void IsFromGameRoot_V29_And_V29_P2_Are_Different_Cabs()
    {
        var parent = Path.Combine(Path.GetTempPath(), "seatcfg-path-" + Guid.NewGuid().ToString("N"));
        var v29 = Path.Combine(parent, "EXVS2IB_V29");
        var p2 = Path.Combine(parent, "EXVS2IB_V29_P2");
        Assert.True(DefaultCabRunningCheck.IsFromGameRoot(Exe(v29), v29));
        Assert.True(DefaultCabRunningCheck.IsFromGameRoot(Exe(p2), p2));
        Assert.False(DefaultCabRunningCheck.IsFromGameRoot(Exe(p2), v29));
        Assert.False(DefaultCabRunningCheck.IsFromGameRoot(Exe(v29), p2));
        // Trailing separators on the cab folder don't change the result.
        Assert.True(DefaultCabRunningCheck.IsFromGameRoot(Exe(v29), v29 + Path.DirectorySeparatorChar));
        Assert.False(DefaultCabRunningCheck.IsFromGameRoot(Exe(p2), v29 + Path.DirectorySeparatorChar));
    }

    [Fact]
    public void IsFromGameRoot_Nested_Subfolder_Is_Inside_The_Cab_Folder()
    {
        var parent = Path.Combine(Path.GetTempPath(), "seatcfg-path-" + Guid.NewGuid().ToString("N"));
        var v29 = Path.Combine(parent, "EXVS2IB_V29");
        var p2 = Path.Combine(parent, "EXVS2IB_V29_P2");
        var nested = Exe(v29, "bin", "ship");
        Assert.True(DefaultCabRunningCheck.IsFromGameRoot(nested, v29));
        Assert.False(DefaultCabRunningCheck.IsFromGameRoot(nested, p2));
        Assert.True(DefaultCabRunningCheck.IsFromGameRoot(nested, Path.Combine(v29, "bin")));
    }

    [Fact]
    public void IsFromGameRoot_Case_Insensitive_Only_When_Asked()
    {
        var parent = Path.Combine(Path.GetTempPath(), "SeatCfgPath-" + Guid.NewGuid().ToString("N"));
        var v29 = Path.Combine(parent, "EXVS2IB_V29");
        var exe = Exe(v29);
        // Same letters, different case: a Windows comparison matches; a case-sensitive one only
        // matches when the strings are already equal after normalization (Linux paths stay as given).
        var folded = v29.ToLowerInvariant();
        Assert.True(DefaultCabRunningCheck.IsFromGameRoot(exe, folded, ignoreCase: true));
        if (!v29.Equals(folded, StringComparison.Ordinal))
            Assert.False(DefaultCabRunningCheck.IsFromGameRoot(exe, folded, ignoreCase: false));
    }
}

/// <summary>Web seat change end to end on loopback: hub + relays + the card server's seat-control client.</summary>
public class SeatChangeEndToEndTests
{
    const string Tok = "seat-change-test-token-0123456789";
    const string CtlTok = "seat-control-test-token-9876543210";
    const string PairCode = "ABCD2345";
    static readonly byte[] TokBytes = TunnelCrypto.TokenBytes(Tok);
    static readonly byte[] CtlBytes = TunnelCrypto.TokenBytes(CtlTok);
    static int _ipBase = 140;
    static string NextIp() => $"127.0.{Interlocked.Increment(ref _ipBase)}.";

    sealed class NeverRunning : ICabRunningCheck { public string? Why; public string? Running(string? g, int? s) => Why; }

    sealed class Rig : IAsyncDisposable
    {
        public required HubServer Hub;
        public List<RelayNode> Relays { get; } = new();
        public List<string> Log { get; } = new();
        public void L(string s) { lock (Log) Log.Add(s); }
        public bool Logged(string part) { lock (Log) return Log.Any(l => l.Contains(part)); }
        public string All() { lock (Log) return string.Join("\n", Log); }

        public async Task<RelayNode> Relay(string lanIp, string lm, string id, SeatChangeOptions? seat = null, ICabRunningCheck? running = null)
        {
            var r = new RelayNode(new RelayOptions
            {
                LanIp = IPAddress.Parse(lanIp), HubHost = "127.0.0.1", HubPort = Hub.Port, RelayId = id, Token = TokBytes,
                SessionPort = 0, Discovery = false, Lm = lm, Info = L, Warn = L, Debug = L,
                SeatChange = seat ?? new SeatChangeOptions(), CabRunningCheck = running ?? new NeverRunning(),
            });
            r.Start();
            Relays.Add(r);
            Assert.True(await Until(() => r.JoinedLm is not null && r.HubSeatControl, 5000), All());
            return r;
        }

        public Task<SeatControlResult> Set(string relay, string lm, int seat, byte[]? token = null, string? code = PairCode) =>
            RelayNode.SeatControlAsync("127.0.0.1", Hub.Port, token ?? CtlBytes, new SeatControlRequest("set", relay, lm, seat, code), new CancellationTokenSource(10_000).Token);
        public Task<SeatControlResult> Status(string relay, string? code = PairCode) =>
            RelayNode.SeatControlAsync("127.0.0.1", Hub.Port, CtlBytes, new SeatControlRequest("status", relay, null, null, code), new CancellationTokenSource(10_000).Token);

        public async Task<IReadOnlyList<SeatInfo>> Seats(string lm) =>
            (await RelayNode.ListLmsAsync("127.0.0.1", Hub.Port, "x", TokBytes, CancellationToken.None)).Single(l => l.Id == lm).Seats!;

        public async ValueTask DisposeAsync()
        {
            foreach (var r in Relays) await r.DisposeAsync();
            await Hub.DisposeAsync();
        }
    }

    static Rig Start(byte[]? control = null, int holdMs = 120_000, LmSharing sharing = LmSharing.SharedExperimental, int max = 16, int timeoutMs = 8000)
    {
        var rig = new Rig { Hub = null! };
        rig.Hub = new HubServer(new HubOptions
        {
            Listen = new IPEndPoint(IPAddress.Loopback, 0), TokenFor = _ => TokBytes, ControlToken = control ?? CtlBytes,
            Catalog = new LmCatalog(new[]
            {
                new LmDefinition { Id = "main", Name = "Main" },
                new LmDefinition { Id = "casual", Name = "Casuals", Sharing = sharing, MaxCabs = max },
            }),
            SeatChangeHoldMs = holdMs, SeatCommandTimeoutMs = timeoutMs, Info = rig.L, Debug = rig.L,
        });
        rig.Hub.Start();
        return rig;
    }

    static byte[] Hello => RelayEndToEndTests.Fixture().Single(e => e.Dir == "cab" && e.Seq == 1).Bytes;

    static async Task<SimCab> Cab(RelayNode relay, string relayIp, string cabIp, int seat)
    {
        var c = new SimCab(new IPEndPoint(IPAddress.Parse(relayIp), relay.SessionPort), new IPEndPoint(IPAddress.Parse(cabIp), 48000 + seat));
        await c.ConnectAsync();
        await c.SendAsync(0, Hello);
        Assert.Single(await c.WaitFor(1));
        return c;
    }

    static async Task<bool> Until(Func<bool> cond, int ms = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms) { if (cond()) return true; await Task.Delay(10); }
        return cond();
    }

    static (SeatChangeOptions Opts, string File) Pcb(int seat, bool allow = true)
    {
        var dir = FakePcb.TempDir();
        var f = FakePcb.Write(dir, FakePcb.Bytes(seat));
        return (new SeatChangeOptions { AllowSeatChange = allow, PcbConfigPath = dir, PairCode = allow ? PairCode : null }, f);
    }

    [Fact]
    public async Task Set_FreeSeat_RelayWritesFile_HubReservesSeat_OthersRefused_OwnCabTakesIt()
    {
        var net = NextIp();
        await using var rig = Start();
        var (opts, file) = Pcb(3);
        var ra = await rig.Relay(net + "2", "casual", "home-a", opts);
        var rb = await rig.Relay(net + "3", "casual", "home-b");

        var r = await rig.Set("home-a", "casual", 15);
        Assert.True(r.Ok, r.Message);
        Assert.Equal(SeatStatus.Ok, r.Status);
        Assert.Equal(15, r.CabSeat);
        Assert.Equal(120, r.HoldSeconds);
        Assert.Equal(15, PcbSeatFile.Read(file).Seat);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.bak-seat-*"));
        Assert.True(rig.Logged("web seat change: terminal number 3 -> 15"), rig.All());

        var seat = Assert.Single(await rig.Seats("casual"));
        Assert.Equal(15, seat.Seat);
        Assert.Equal("home-a (reserved)", seat.Relay);
        Assert.Equal(1, rig.Hub.HeldOn("casual"));

        // Someone else can't pick it on the web, nor boot a cab on it meanwhile.
        Assert.Equal(SeatStatus.SeatHeld, (await rig.Set("home-b", "casual", 15)).Status);
        await using var other = await Cab(rb, net + "3", net + "31", 15);
        Assert.True(await Until(() => rig.Logged("is held for a cab on 'home-a'")), rig.All());
        Assert.Equal(0, rig.Hub.CabsOn("casual"));

        // home-a's cab boots on 15: it gets the seat, and the reservation is used up.
        await using var mine = await Cab(ra, net + "2", net + "21", 15);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1 && rig.Hub.HeldOn("casual") == 0), rig.All());
        Assert.Equal("home-a", Assert.Single(await rig.Seats("casual")).Relay);
    }

    [Fact]
    public async Task Status_ReportsCabSeat_AndSetting()
    {
        await using var rig = Start();
        var (opts, _) = Pcb(7, allow: false);
        await rig.Relay(NextIp() + "2", "casual", "home-a", opts);
        var st = await rig.Status("home-a");
        Assert.True(st.Ok);
        Assert.Equal(SeatStatus.Status, st.Status);
        Assert.Null(st.CabSeat);   // off: the relay says only that
        Assert.False(st.Allow);
        Assert.Equal("casual", st.RelayLm);

        var (on, _) = Pcb(9);
        await rig.Relay(NextIp() + "2", "casual", "home-b", on);
        var st2 = await rig.Status("home-b");
        Assert.Equal(9, st2.CabSeat);
        Assert.True(st2.Allow);
        Assert.True(st2.Configured);
        var wrong = await rig.Status("home-b", code: "ZZZZ9999");
        Assert.Equal(SeatStatus.PairCodeWrong, wrong.Status);
        Assert.Null(wrong.CabSeat);
    }

    [Fact]
    public async Task WrongPairCode_ThroughTheHub_Refused_FileUntouched_NoHold_CodeNotLogged()
    {
        await using var rig = Start();
        var (opts, file) = Pcb(3);
        await rig.Relay(NextIp() + "2", "casual", "home-a", opts);
        var r = await rig.Set("home-a", "casual", 15, code: "WRONG234");
        Assert.Equal(SeatStatus.PairCodeWrong, r.Status);
        Assert.Equal(3, PcbSeatFile.Read(file).Seat);
        Assert.Equal(0, rig.Hub.HeldOn("casual"));
        Assert.True((await rig.Set("home-a", "casual", 15)).Ok);
        Assert.DoesNotContain(PairCode, rig.All());
        Assert.DoesNotContain("WRONG234", rig.All());
    }

    [Fact]
    public async Task RelaySettingOff_Refused_FileUntouched_NoHold()
    {
        await using var rig = Start();
        var (opts, file) = Pcb(3, allow: false);
        await rig.Relay(NextIp() + "2", "casual", "home-a", opts);
        var before = File.ReadAllBytes(file);
        var r = await rig.Set("home-a", "casual", 15);
        Assert.False(r.Ok);
        Assert.Equal(SeatStatus.Off, r.Status);
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.Equal(0, rig.Hub.HeldOn("casual"));
    }

    [Fact]
    public async Task CabRunning_Refused_NoHold()
    {
        await using var rig = Start();
        var (opts, file) = Pcb(3);
        await rig.Relay(NextIp() + "2", "casual", "home-a", opts, new NeverRunning { Why = "the game (vsac29_Release) is running" });
        var r = await rig.Set("home-a", "casual", 15);
        Assert.Equal(SeatStatus.CabRunning, r.Status);
        Assert.True(r.CabRunning);
        Assert.Equal(3, PcbSeatFile.Read(file).Seat);
        Assert.Equal(0, rig.Hub.HeldOn("casual"));
    }

    [Fact]
    public async Task NotConfigured_Refused()
    {
        await using var rig = Start();
        await rig.Relay(NextIp() + "2", "casual", "home-a", new SeatChangeOptions { AllowSeatChange = true, PairCode = PairCode });
        Assert.Equal(SeatStatus.NotConfigured, (await rig.Set("home-a", "casual", 2)).Status);
    }

    [Fact]
    public async Task TakenSeat_WrongLm_Offline_BadSeat_AreRefused_BeforeTheRelayIsAsked()
    {
        var net = NextIp();
        await using var rig = Start(sharing: LmSharing.Isolated);
        var (opts, file) = Pcb(3);
        await rig.Relay(net + "2", "casual", "home-a", opts);
        var rb = await rig.Relay(net + "3", "casual", "home-b");
        await using var b = await Cab(rb, net + "3", net + "31", 9);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1));

        Assert.Equal(SeatStatus.SeatTaken, (await rig.Set("home-a", "casual", 9)).Status);  // isolated LM: still strict, like the web
        var wrong = await rig.Set("home-a", "main", 4);
        Assert.Equal(SeatStatus.WrongLm, wrong.Status);
        Assert.Equal("casual", wrong.RelayLm);
        Assert.Equal(SeatStatus.RelayOffline, (await rig.Set("nobody", "casual", 4)).Status);
        Assert.Equal(SeatStatus.Invalid, (await rig.Set("home-a", "casual", 17)).Status);
        Assert.Equal(3, PcbSeatFile.Read(file).Seat);
        Assert.False(rig.Logged("web seat change:"), rig.All());
    }

    [Fact]
    public async Task FullLm_Refused()
    {
        var net = NextIp();
        await using var rig = Start(max: 1);
        var (opts, _) = Pcb(3);
        var rb = await rig.Relay(net + "3", "casual", "home-b");
        await using var b = await Cab(rb, net + "3", net + "31", 9);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1));
        // home-a can't even join a full LM, so it sits on main; ask for casual anyway
        var ra = new RelayNode(new RelayOptions { LanIp = IPAddress.Parse(net + "2"), HubHost = "127.0.0.1", HubPort = rig.Hub.Port, RelayId = "home-a", Token = TokBytes, SessionPort = 0, Discovery = false, Lm = "main", SeatChange = opts, CabRunningCheck = new NeverRunning() });
        ra.Start(); rig.Relays.Add(ra);
        Assert.True(await Until(() => ra.JoinedLm == "main"));
        Assert.Equal(SeatStatus.WrongLm, (await rig.Set("home-a", "casual", 4)).Status);
    }

    [Fact]
    public async Task RelayToken_CannotActAsSeatControl_AndRelaysCannotSendSeatControl()
    {
        await using var rig = Start();
        var (opts, file) = Pcb(3);
        await rig.Relay(NextIp() + "2", "casual", "home-a", opts);
        // The relay token doesn't open the seat-control id.
        await Assert.ThrowsAsync<TunnelAuthException>(() => rig.Set("home-a", "casual", 15, token: TokBytes));
        // A relay connection sending SeatControl is refused.
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", rig.Hub.Port);
        await using var conn = await TunnelConnection.ConnectAsClientAsync(tcp.GetStream(), "sneaky", TokBytes, CancellationToken.None);
        await conn.SendAsync(TunnelMessage.Data(TunnelType.SeatControl, LmJson.Encode(new SeatControlRequest("set", "home-a", "casual", 15))), CancellationToken.None);
        TunnelMessage? m;
        using (var cts = new CancellationTokenSource(5000))
            do m = await conn.ReceiveAsync(cts.Token); while (m is not null && m.Type != TunnelType.SeatControlResult);
        var res = LmJson.Decode<SeatControlResult>(m!.Payload)!;
        Assert.Equal(SeatStatus.NotAllowed, res.Status);
        Assert.Equal(3, PcbSeatFile.Read(file).Seat);
    }

    [Fact]
    public async Task NoControlTokenOnHub_SeatControlRefused()
    {
        var rig = new Rig { Hub = new HubServer(new HubOptions { Listen = new IPEndPoint(IPAddress.Loopback, 0), TokenFor = _ => TokBytes }) };
        rig.Hub.Start();
        await using (rig)
            await Assert.ThrowsAsync<TunnelAuthException>(() => rig.Set("home-a", "main", 2));
    }

    [Fact]
    public async Task OldRelay_WithoutCaps_IsUnsupported_AndNeverGetsSeatCommands()
    {
        var net = NextIp();
        await using var rig = Start();
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", rig.Hub.Port);
        await using var conn = await TunnelConnection.ConnectAsClientAsync(tcp.GetStream(), "old-relay", TokBytes, CancellationToken.None);
        // A 0.3.2 relay: JOIN without caps (the field is absent from its JSON).
        await conn.SendAsync(TunnelMessage.Data(TunnelType.Join, Encoding.UTF8.GetBytes("{\"lm\":\"casual\",\"code\":null}")), CancellationToken.None);
        await conn.SendAsync(TunnelMessage.RelayInfo(IPAddress.Parse(net + "2"), 16), CancellationToken.None);
        Assert.True(await Until(() => rig.Logged("relay 'old-relay' joined LM 'casual'")), rig.All());
        var r = await rig.Set("old-relay", "casual", 4);
        Assert.Equal(SeatStatus.Unsupported, r.Status);
        Assert.Equal(0, rig.Hub.HeldOn("casual"));
    }

    [Fact]
    public async Task Reservation_Expires_ThenOthersMayPickIt_AndANewPickReplacesTheOld()
    {
        var net = NextIp();
        await using var rig = Start(holdMs: 600);
        var (opts, file) = Pcb(3);
        await rig.Relay(net + "2", "casual", "home-a", opts);
        await rig.Relay(net + "3", "casual", "home-b", Pcb(5).Opts);
        Assert.True((await rig.Set("home-a", "casual", 10)).Ok);
        Assert.True((await rig.Set("home-a", "casual", 11)).Ok);   // changed my mind: one reservation only
        var s = Assert.Single(await rig.Seats("casual"));
        Assert.Equal(11, s.Seat);
        Assert.Equal(11, PcbSeatFile.Read(file).Seat);
        Assert.True(await Until(() => rig.Hub.HeldOn("casual") == 0, 3000));
        Assert.True((await rig.Set("home-b", "casual", 11)).Ok, rig.All());
    }

    [Fact]
    public async Task RelayThatDoesNotAnswer_TimesOut()
    {
        await using var rig = Start(timeoutMs: 500);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", rig.Hub.Port);
        await using var conn = await TunnelConnection.ConnectAsClientAsync(tcp.GetStream(), "mute", TokBytes, CancellationToken.None);
        await conn.SendAsync(TunnelMessage.Data(TunnelType.Join, LmJson.Encode(new JoinRequest("casual", null, "seat1"))), CancellationToken.None);
        Assert.True(await Until(() => rig.Logged("relay 'mute' joined LM 'casual'")), rig.All());
        var r = await rig.Set("mute", "casual", 4);
        Assert.Equal(SeatStatus.Timeout, r.Status);
        Assert.Equal(0, rig.Hub.HeldOn("casual"));
    }
}
