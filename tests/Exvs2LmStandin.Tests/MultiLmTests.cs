using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Exvs2LmStandin.Cli.Tui;
using Exvs2LmStandin.Config;
using Exvs2LmStandin.Relay;
using Exvs2LmStandin.Session;
using Xunit;
using SimCab = Exvs2LmStandin.Tests.RelayEndToEndTests.SimCab;

namespace Exvs2LmStandin.Tests;

public class SeatGuardTests
{
    static IPEndPoint Ep(string ip, int port) => new(IPAddress.Parse(ip), port);

    [Fact]
    public void FirstCabHoldsSeat_SecondIpIsRefused_SameIpMayReconnect()
    {
        var g = new SeatGuard();
        Assert.Equal(SeatVerdict.Allow, g.Claim(Ep("10.0.0.5", 48004), 0).Verdict);
        var d = g.Claim(Ep("10.0.0.6", 48004), 100);
        Assert.Equal(SeatVerdict.Refuse, d.Verdict);
        Assert.Equal(4, d.Seat);
        Assert.Equal(IPAddress.Parse("10.0.0.5"), d.Holder!.Address);
        Assert.Equal(SeatVerdict.Allow, g.Claim(Ep("10.0.0.5", 48004), 200).Verdict); // reboot of the same cab
        Assert.Equal(SeatVerdict.Allow, g.Claim(Ep("10.0.0.6", 48005), 200).Verdict); // another seat is fine
        Assert.Equal(new[] { 4, 5 }, g.Snapshot().Select(s => s.Seat));
    }

    [Fact]
    public void SilentHolder_LosesSeatAfterHoldTime()
    {
        var g = new SeatGuard(SeatConflictPolicy.Keep, holdMs: 5000);
        g.Claim(Ep("10.0.0.5", 48001), 0);
        Assert.Equal(SeatVerdict.Refuse, g.Claim(Ep("10.0.0.6", 48001), 4000).Verdict);
        Assert.Equal(SeatVerdict.Allow, g.Claim(Ep("10.0.0.6", 48001), 5001 + 0).Verdict);
        Assert.Equal(IPAddress.Parse("10.0.0.6"), g.Snapshot().Single().Cab.Address);
    }

    [Fact]
    public void ParkedHolder_SameCabReclaims_OthersWaitUntilParkEnds()
    {
        var g = new SeatGuard(SeatConflictPolicy.Keep, holdMs: 100);
        var a = Ep("10.0.0.5", 48004);
        g.Claim(a, 0);
        g.Park(a, 1_000, holdMs: 5_000); // parked at t=1000 until t=6000, even though live hold is 100 ms
        Assert.Equal(SeatVerdict.Refuse, g.Claim(Ep("10.0.0.6", 48004), 3_000).Verdict);
        Assert.Equal(SeatVerdict.Allow, g.Claim(a, 3_000).Verdict); // same cab, same port
        Assert.Equal(SeatVerdict.Allow, g.Claim(Ep("10.0.0.5", 48014), 4_000).Verdict); // same cab, new port
        // After the park ends, a different cab may take the seat.
        var g2 = new SeatGuard(SeatConflictPolicy.Keep, holdMs: 100);
        g2.Claim(a, 0);
        g2.Park(a, 1_000, holdMs: 5_000);
        Assert.Equal(SeatVerdict.Refuse, g2.Claim(Ep("10.0.0.6", 48004), 5_999).Verdict);
        Assert.Equal(SeatVerdict.Allow, g2.Claim(Ep("10.0.0.6", 48004), 6_000).Verdict);
    }

    [Fact]
    public void ReplacePolicy_NewcomerTakesOver_PeekChangesNothing_ReleaseFrees()
    {
        var g = new SeatGuard(SeatConflictPolicy.Replace);
        g.Claim(Ep("10.0.0.5", 48002), 0);
        Assert.Equal(SeatVerdict.Replace, g.Peek(Ep("10.0.0.6", 48002), 10).Verdict);
        Assert.Equal(IPAddress.Parse("10.0.0.5"), g.Snapshot().Single().Cab.Address); // peek didn't claim
        var d = g.Claim(Ep("10.0.0.6", 48002), 20);
        Assert.Equal(SeatVerdict.Replace, d.Verdict);
        Assert.Equal(IPAddress.Parse("10.0.0.5"), d.Holder!.Address);
        Assert.Equal(SeatVerdict.Refuse, g.Claim(Ep("10.0.0.5", 48002), 30).Verdict); // the replaced cab can't flip it back
        g.Release(Ep("10.0.0.5", 48002)); // old holder's late release must not free the new holder's seat
        Assert.Single(g.Snapshot());
        g.Release(Ep("10.0.0.6", 48002));
        Assert.Empty(g.Snapshot());
    }

    [Fact]
    public void NonStandardPort_HasNoSeat_AlwaysAllowed()
    {
        var g = new SeatGuard();
        Assert.Null(SeatGuard.SeatOf(Ep("10.0.0.5", 50000)));
        Assert.Equal(16, SeatGuard.SeatOf(Ep("10.0.0.5", 48016)));
        Assert.Equal(SeatVerdict.Allow, g.Claim(Ep("10.0.0.5", 50000), 0).Verdict);
        Assert.Equal(SeatVerdict.Allow, g.Claim(Ep("10.0.0.6", 50000), 0).Verdict);
        Assert.Empty(g.Snapshot());
    }

    [Theory]
    [InlineData("keep", SeatConflictPolicy.Keep)]
    [InlineData("REPLACE", SeatConflictPolicy.Replace)]
    [InlineData(null, SeatConflictPolicy.Keep)]
    public void Policy_Parses(string? text, SeatConflictPolicy want) => Assert.Equal(want, SeatGuard.Parse(text));

    [Fact]
    public void Policy_Unknown_Throws() => Assert.Throws<ArgumentException>(() => SeatGuard.Parse("kick"));

    [Fact]
    public void StandinConfig_SeatConflict_DefaultsToKeep_AndIsValidated()
    {
        Assert.Equal("keep", new StandinConfig().SeatConflict);
        var c = StandinConfig.FromJson("{\"seatConflict\":\"replace\"}");
        Assert.Empty(c.Validate());
        Assert.Contains(StandinConfig.FromJson("{\"seatConflict\":\"evict\"}").Validate(), e => e.StartsWith("seatConflict"));
        Assert.Contains(SettingsCatalog.All, d => d.Key == "seatConflict");
    }

    [Fact]
    public void CabsPanel_ShowsTakenSeats()
    {
        var cabs = new[]
        {
            new CabRow(1, "192.168.1.69", 4, true, 2, 0, TimeSpan.FromMinutes(3)),
            new CabRow(2, "192.168.1.70", 11, true, 2, 0, TimeSpan.FromMinutes(1)),
            new CabRow(3, "192.168.1.71", 7, false, null, 0, null), // still connecting: not a taken seat yet
        };
        var map = Screens.SeatMap(cabs, 16, BoxChars.Ascii).Plain;
        Assert.StartsWith(" SEATS ", map);
        Assert.Contains("[4]", map);
        Assert.Contains("[11]", map);
        Assert.DoesNotContain("[7]", map);
        Assert.DoesNotContain("[1]", map);
        Assert.Contains(Screens.CabsPanel(new UiState { Cabs = cabs }, BoxChars.Ascii, 80), l => l.Plain.Contains("[4]"));
    }
}

public class LmCatalogTests
{
    [Fact]
    public void Default_IsOnePublicMain() => Assert.Equal("main", LmCatalog.Single().DefaultId);

    [Fact]
    public void Load_ReadsJson_CodeFromFile_NoCodeInListing()
    {
        var dir = Directory.CreateTempSubdirectory("lmcat").FullName;
        File.WriteAllText(Path.Combine(dir, "friends.code"), "sekrit-123\n");
        File.WriteAllText(Path.Combine(dir, "lms.json"), """
            { // comments allowed
              "default": "casual",
              "lms": [
                { "id": "main", "name": "Main" },
                { "id": "casual", "name": "Casuals", "description": "anyone", "maxCabs": 8, "group": 5 },
                { "id": "friends", "name": "Friends", "visibility": "private", "joinCodeFile": "friends.code", "sharing": "shared-experimental", "seatConflict": "replace" },
              ]
            }
            """);
        var c = LmCatalog.Load(Path.Combine(dir, "lms.json"));
        Assert.Equal("casual", c.DefaultId);
        var f = c.Find("friends")!;
        Assert.False(f.Public);
        Assert.True(f.CodeMatches("sekrit-123"));
        Assert.False(f.CodeMatches("sekrit-12"));
        Assert.False(f.CodeMatches(null));
        Assert.Equal(LmSharing.SharedExperimental, f.Sharing);
        Assert.Equal(SeatConflictPolicy.Replace, f.SeatConflict);
        Assert.Equal(8, c.Find("casual")!.MaxCabs);
        Assert.Equal(5u, c.Find("casual")!.Group);
        Assert.True(c.Find("main")!.CodeMatches(null));
    }

    [Theory]
    [InlineData("""{"lms":[{"id":"a","maxCabs":17}]}""", "maxCabs")]
    [InlineData("""{"lms":[{"id":"a","visibility":"private"}]}""", "no join code")]
    [InlineData("""{"lms":[{"id":"a"},{"id":"a"}]}""", "twice")]
    [InlineData("""{"default":"b","lms":[{"id":"a"}]}""", "default")]
    [InlineData("""{"lms":[{"id":"Bad Id"}]}""", "must be")]
    [InlineData("""{"lms":[]}""", "at least one")]
    [InlineData("""{"lms":[{"id":"a","sharing":"yes"}]}""", "sharing")]
    [InlineData("""{"lms":[{"id":"a","privat":true,"joinCode":"x"}]}""", "privat")]
    [InlineData("""{"lms":[{"id":"a","public":true,"visibility":"private","joinCode":"x"}]}""", "contradicts")]
    [InlineData("""{"lms":[{"id":"a","public":false}]}""", "no join code")]
    public void Load_RejectsBadLists(string json, string why)
    {
        var p = Path.Combine(Directory.CreateTempSubdirectory("lmcat").FullName, "lms.json");
        File.WriteAllText(p, json);
        Assert.Contains(why, Assert.Throws<ArgumentException>(() => LmCatalog.Load(p)).Message);
    }

    [Fact]
    public void Load_PublicFalse_MeansPrivate()
    {
        var p = Path.Combine(Directory.CreateTempSubdirectory("lmcat").FullName, "lms.json");
        File.WriteAllText(p, """{"lms":[{"id":"a"},{"id":"b","public":false,"joinCode":"c0de-123"},{"id":"c","public":true}]}""");
        var c = LmCatalog.Load(p);
        Assert.True(c.Find("a")!.Public);
        Assert.False(c.Find("b")!.Public);
        Assert.True(c.Find("c")!.Public);
    }

    [Theory]
    [InlineData("--out")]
    [InlineData("-o")]
    public void RelayToken_RefusesOptionAsFileName(string arg)
    {
        Assert.Throws<ArgumentException>(() => RelaysFile.TokenOutputPath(new[] { "relay-token", arg }));
        Assert.Throws<ArgumentException>(() => RelaysFile.TokenOutputPath(new[] { "relay-token", "a.token", "extra" }));
        Assert.Throws<ArgumentException>(() => RelaysFile.TokenOutputPath(new[] { "relay-token" }));
        Assert.EndsWith("relay.token", RelaysFile.TokenOutputPath(new[] { "relay-token", "relay.token" }));
    }

    [Fact]
    public void ResyncSlots_HelloTerminalStateCard_Only()
    {
        var f = RelayEndToEndTests.Fixture().Where(e => e.Dir == "cab").ToDictionary(e => e.Seq);
        Assert.Equal(0, LmApplication.ResyncSlot((byte)f[1].Kind, f[1].Bytes));   // control hello
        Assert.Equal(2, LmApplication.ResyncSlot((byte)f[15].Kind, f[15].Bytes)); // ULG 8 status
        Assert.Equal(-1, LmApplication.ResyncSlot((byte)f[2].Kind, f[2].Bytes));  // control 13
        Assert.Equal(-1, LmApplication.ResyncSlot(4, new byte[24]));              // clock
        var card = new byte[80];
        BinaryPrimitives.WriteUInt32LittleEndian(card, 80);
        BinaryPrimitives.WriteUInt16LittleEndian(card.AsSpan(4), 11);
        Assert.Equal(3, LmApplication.ResyncSlot(2, card));
        Assert.Contains(f.Values, e => LmApplication.ResyncSlot((byte)e.Kind, e.Bytes) == 1);  // ULG 9 terminal in the boot
    }

    [Fact]
    public void RelaysFile_TokenRestrictsLms()
    {
        var (tokens, allowed) = RelaysFile.Parse(new[]
        {
            "# comment",
            "home-a token-aaaaaaaaaaaaaaaaaaaa casual,friends",
            "home-b token-bbbbbbbbbbbbbbbbbbbb *",
            "home-c token-cccccccccccccccccccc",
        }, "relays.txt");
        Assert.Equal(3, tokens.Count);
        Assert.Equal(new[] { "casual", "friends" }, allowed["home-a"].OrderBy(x => x));
        Assert.False(allowed.ContainsKey("home-b"));
        Assert.False(allowed.ContainsKey("home-c"));
        Assert.Throws<ArgumentException>(() => RelaysFile.Parse(new[] { "only-an-id" }, "x"));
    }

    [Fact]
    public void RewriteLmId_ChangesAlignedCopiesOnly()
    {
        uint from = 0x02026440, to = 0x03026440;
        var p = new byte[48];
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(4), from);  // header: left alone
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(36), from);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(41), from); // unaligned: left alone
        var r = HubServer.RewriteLmId(p, from, to);
        Assert.Equal(from, BinaryPrimitives.ReadUInt32LittleEndian(r.AsSpan(4)));
        Assert.Equal(to, BinaryPrimitives.ReadUInt32LittleEndian(r.AsSpan(36)));
        Assert.Equal(from, BinaryPrimitives.ReadUInt32LittleEndian(r.AsSpan(41)));
        Assert.Same(p, HubServer.RewriteLmId(p, from, from));
    }

    [Fact]
    public void NewTunnelTypes_RoundTrip()
    {
        foreach (var t in new[] { TunnelType.List, TunnelType.ListReply, TunnelType.Join, TunnelType.JoinResult, TunnelType.CabRefused })
        {
            var m = TunnelMessage.Data(t, new byte[] { 1, 2, 3 }, 7);
            Assert.True(TunnelMessage.TryDecode(m.Encode(), out var back));
            Assert.Equal(t, back.Type); Assert.Equal(7, back.Key); Assert.Equal(new byte[] { 1, 2, 3 }, back.Payload);
        }
    }

    [Fact]
    public void Browser_ShowsSeatsAndHomes_NoIps()
    {
        var since = new DateTime(2026, 11, 18, 7, 30, 0, DateTimeKind.Utc);
        var l = new LmListing("casual", "Casuals", "anyone", 2, 6, 8, 2, true, false,
            new[] { new SeatInfo(1, "home-a", since), new SeatInfo(4, "home-b", since) });
        var table = string.Join("\n", LmBrowser.Table(new[] { l }));
        Assert.Contains("casual", table); Assert.Contains("2/8", table); Assert.Contains("1,4", table); Assert.Contains("[shared]", table);
        var map = LmBrowser.SeatMap(new[] { l }, "casual").ToList();
        Assert.Contains(map, s => s.Contains("seat  1  TAKEN  home-a"));
        Assert.Contains(map, s => s.Contains("seat  4  TAKEN  home-b"));
        Assert.Contains(map, s => s.Contains("seat  2  free"));
        Assert.Equal(17, map.Count);
        Assert.Contains("not found", LmBrowser.SeatMap(Array.Empty<LmListing>(), "x").Single());
    }

    [Fact]
    public void Browser_Json_IsOneVersionedLine_WithSeats_NoIps()
    {
        var since = new DateTime(2026, 11, 18, 7, 30, 0, DateTimeKind.Utc);
        var l = new LmListing("casual", "Casuals", "anyone", 2, 6, 8, 2, false, true,
            new[] { new SeatInfo(1, "home-a", since), new SeatInfo(4, "home-b (reconnecting)", since) });
        var json = LmBrowser.Json(new[] { l }, "home-a\n");
        Assert.DoesNotContain("\n", json);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("home-a", root.GetProperty("relayId").GetString());
        var lm = root.GetProperty("lms")[0];
        Assert.Equal("casual", lm.GetProperty("id").GetString());
        Assert.Equal(8, lm.GetProperty("maxCabs").GetInt32());
        Assert.Equal(4, lm.GetProperty("seats")[1].GetProperty("seat").GetInt32());
        Assert.DoesNotMatch(@"\d+\.\d+\.\d+\.\d+", json);

        using var err = System.Text.Json.JsonDocument.Parse(LmBrowser.JsonError("timeout", "timed out"));
        Assert.False(err.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("timeout", err.RootElement.GetProperty("error").GetString());
    }
}

/// <summary>Named LMs end to end on loopback: hub + one or two relays + simulated cabs.</summary>
public partial class MultiLmEndToEndTests
{
    const string Tok = "multi-lm-test-token-0123456789";
    static readonly byte[] TokBytes = TunnelCrypto.TokenBytes(Tok);
    static int _ipBase = 40;

    /// <summary>A fresh 127.0.0.x per test so tests in parallel never share a cab address.</summary>
    static string NextIp() => $"127.0.{Interlocked.Increment(ref _ipBase)}.";

    static LmCatalog Catalog(LmSharing casualSharing = LmSharing.Isolated, int casualMax = 16, SeatConflictPolicy conflict = SeatConflictPolicy.Keep, bool peerSync = false)
    {
        var settings = new Exvs2LmStandin.Lm.LmBootSettings { PeerSync = peerSync };
        return new(new[]
        {
            new LmDefinition { Id = "main", Name = "Main", LmSettings = settings },
            new LmDefinition { Id = "casual", Name = "Casuals", Description = "anyone", MaxCabs = casualMax, Sharing = casualSharing, SeatConflict = conflict, LmSettings = settings },
            new LmDefinition { Id = "friends", Name = "Friends", Public = false, JoinCode = "let-me-in-42", LmSettings = settings },
        });
    }

    sealed class Rig : IAsyncDisposable
    {
        public required HubServer Hub;
        public required HubOptions HubOptions;

        /// <summary>Stops the hub (all its state gone) and starts a fresh one on the same port.</summary>
        public async Task RestartHub()
        {
            var port = Hub.Port;
            await Hub.DisposeAsync();
            L("--- hub restarted ---");
            Hub = new HubServer(new HubOptions
            {
                Listen = new IPEndPoint(IPAddress.Loopback, port), TokenFor = HubOptions.TokenFor, AllowedLmsFor = HubOptions.AllowedLmsFor,
                Catalog = HubOptions.Catalog, Info = L, Debug = L, SeatHoldMs = HubOptions.SeatHoldMs, SeatStateFile = HubOptions.SeatStateFile,
            });
            Hub.Start();
        }
        public List<RelayNode> Relays { get; } = new();
        public List<string> Log { get; } = new();
        public void L(string s) { lock (Log) Log.Add(s); }
        public bool Logged(string part) { lock (Log) return Log.Any(l => l.Contains(part)); }
        public string All() { lock (Log) return string.Join("\n", Log); }

        public async Task<RelayNode> Relay(string lanIp, string? lm = null, string? code = null, string id = "home-a", bool waitJoin = true, SeatConflictPolicy seat = SeatConflictPolicy.Keep, int retryMs = 60_000, int joinWaitMs = 5000, string? from = null, int? idleSeconds = null, int? deadAfterMs = null, int? idleHoldMs = null, bool peerSync = false)
        {
            var r = new RelayNode(new RelayOptions
            {
                HubLocalAddress = from is null ? null : IPAddress.Parse(from),
                LanIp = IPAddress.Parse(lanIp), HubHost = "127.0.0.1", HubPort = Hub.Port, RelayId = id, Token = TokBytes,
                SessionPort = 0, Discovery = false, Lm = lm, LmCode = code, JoinRetryMs = retryMs, SeatConflict = seat,
                IdleSeconds = idleSeconds ?? RelayDefaults.IdleSeconds, DeadAfterMs = deadAfterMs ?? RelayDefaults.DeadAfterMs,
                IdleHoldMs = idleHoldMs ?? RelayDefaults.SeatHoldMs,
                LmSettings = new Exvs2LmStandin.Lm.LmBootSettings { PeerSync = peerSync },
                // Tests expect a fast reconnect; production defaults are 10 s .. 5 min.
                HubRetryMinMs = 200, HubRetryMaxMs = 1000, HubRetryJitter = 0,
                Info = L, Warn = L, Debug = L,
            });
            r.Start();
            Relays.Add(r);
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < joinWaitMs && (waitJoin ? r.JoinedLm is null : r.LastJoinError is null)) await Task.Delay(10);
            if (waitJoin) Assert.True(r.JoinedLm is not null, All());
            return r;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var r in Relays) await r.DisposeAsync();
            await Hub.DisposeAsync();
        }
    }

    static Rig Start(LmCatalog catalog, Func<string, IReadOnlySet<string>?>? allowed = null, int holdMs = 60_000, int injectRttMs = 0, string? stateFile = null, Func<IPAddress?, IPAddress?>? publicOf = null)
    {
        var rig = new Rig { Hub = null!, HubOptions = null! };
        rig.HubOptions = new HubOptions
        {
            Listen = new IPEndPoint(IPAddress.Loopback, 0), TokenFor = _ => TokBytes, AllowedLmsFor = allowed ?? (_ => null),
            Catalog = catalog, Info = rig.L, Debug = rig.L, SeatHoldMs = holdMs, InjectRttMs = injectRttMs, SeatStateFile = stateFile, SeatStateIntervalMs = 200,
            PublicAddressOf = publicOf ?? Exvs2LmStandin.Lm.PeerAddressRewrite.PublicIPv4,
        };
        rig.Hub = new HubServer(rig.HubOptions);
        rig.Hub.Start();
        return rig;
    }

    static byte[] Hello => RelayEndToEndTests.Fixture().Single(e => e.Dir == "cab" && e.Seq == 1).Bytes;
    static byte[] State(byte state)
    {
        var p = (byte[])RelayEndToEndTests.Fixture().Single(e => e.Dir == "cab" && e.Seq == 15).Bytes.Clone();
        p[28] = state;
        return p;
    }
    static uint LmIdOf(string ip) => 0x00026440u | ((uint)IPAddress.Parse(ip).GetAddressBytes()[3] << 24);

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

    [Fact]
    public async Task List_ShowsPublicLms_WithSeatsAndHomes_NotPrivateOnes()
    {
        var net = NextIp();
        await using var rig = Start(Catalog());
        var relay = await rig.Relay(net + "1", lm: "casual", id: "home-a");
        await using var cab = await Cab(relay, net + "1", net + "11", 4);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1));

        var list = await RelayNode.ListLmsAsync("127.0.0.1", rig.Hub.Port, "home-b", TokBytes, CancellationToken.None);
        Assert.Equal(new[] { "main", "casual" }, list.Select(l => l.Id));
        var casual = list.Single(l => l.Id == "casual");
        Assert.Equal(1, casual.Cabs); Assert.Equal(15, casual.SeatsFree); Assert.Equal(1, casual.Relays);
        var seat = Assert.Single(casual.Seats!);
        Assert.Equal(4, seat.Seat); Assert.Equal("home-a", seat.Relay);
        Assert.True(list.Single(l => l.Id == "main").IsDefault);

        // Seat map of a private LM needs its code; with it, the LM shows up.
        Assert.Empty(await RelayNode.ListLmsAsync("127.0.0.1", rig.Hub.Port, "home-b", TokBytes, CancellationToken.None, new JoinRequest("friends", "nope")));
        Assert.Single(await RelayNode.ListLmsAsync("127.0.0.1", rig.Hub.Port, "home-b", TokBytes, CancellationToken.None, new JoinRequest("friends", "let-me-in-42")));
        Assert.DoesNotContain("let-me-in-42", rig.All());
    }

    [Fact]
    public async Task Join_NamedLm_HubAnswers_DefaultWhenNoneGiven()
    {
        var net = NextIp();
        await using var rig = Start(Catalog());
        var a = await rig.Relay(net + "1", lm: "casual");
        var b = await rig.Relay(net + "2", id: "home-b");
        Assert.Equal("casual", a.JoinedLm); Assert.Equal("Casuals", a.JoinedLmName);
        Assert.Equal("main", b.JoinedLm);
        await using var cab = await Cab(a, net + "1", net + "11", 1);
        Assert.True(a.HubAnswers > 0);
        Assert.Equal(0, a.LocalAnswers);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1 && rig.Hub.CabsOn("main") == 0));
    }

    [Fact]
    public async Task PrivateLm_RightCodeJoins_WrongCodeFallsBackLocally_CodeNeverLogged()
    {
        var net = NextIp();
        await using var rig = Start(Catalog());
        var ok = await rig.Relay(net + "1", lm: "friends", code: "let-me-in-42");
        Assert.Equal("friends", ok.JoinedLm);

        var bad = await rig.Relay(net + "2", lm: "friends", code: "guess", id: "home-b", waitJoin: false);
        Assert.Null(bad.JoinedLm);
        Assert.Contains("wrong join code", bad.LastJoinError);
        await using var cab = await Cab(bad, net + "2", net + "12", 2); // still boots: answered by the relay itself
        Assert.True(bad.LocalAnswers > 0);
        Assert.True(rig.Logged("hub refused LM 'friends'"), rig.All());
        Assert.DoesNotContain("let-me-in-42", rig.All());
        Assert.DoesNotContain("guess", rig.All());
    }

    [Fact]
    public async Task MissingLm_FallsBackLocally_CabStaysUp()
    {
        var net = NextIp();
        await using var rig = Start(Catalog());
        var r = await rig.Relay(net + "1", lm: "nope", waitJoin: false);
        Assert.Null(r.JoinedLm);
        Assert.Contains("no LM called 'nope'", r.LastJoinError);
        await using var cab = await Cab(r, net + "1", net + "11", 3);
        var n = await RelayEndToEndTests.RegisterAsync(cab);
        await cab.SendAsync(2, State(2));
        Assert.True((await cab.WaitFor(n + 2)).Count >= n + 2, "status answered locally");
        Assert.True(r.LocalAnswers >= 2);
        Assert.Equal(0, r.HubAnswers);
    }

    [Fact]
    public async Task FullLm_ExtraCabGetsNoSeat_AnsweredLocally_FirstKeepsHub()
    {
        var net = NextIp();
        await using var rig = Start(Catalog(casualMax: 1));
        var r = await rig.Relay(net + "1", lm: "casual");
        await using var first = await Cab(r, net + "1", net + "11", 1);
        await using var second = await Cab(r, net + "1", net + "12", 2); // hello still answered (locally)
        Assert.True(await Until(() => rig.Logged("no seat")), rig.All());
        Assert.True(rig.Logged("is full (1 cabs)"));
        Assert.Equal(1, rig.Hub.CabsOn("casual"));
        Assert.True(r.LocalAnswers >= 1);
        // Another relay can't even join a full LM.
        var other = await rig.Relay(net + "2", lm: "casual", id: "home-b", waitJoin: false);
        Assert.Contains("full", other.LastJoinError);
    }

    [Fact]
    public async Task TokenRestriction_LimitsListAndJoin()
    {
        var net = NextIp();
        var only = new HashSet<string> { "casual" };
        await using var rig = Start(Catalog(), id => id == "home-a" ? only : null);
        var list = await RelayNode.ListLmsAsync("127.0.0.1", rig.Hub.Port, "home-a", TokBytes, CancellationToken.None);
        Assert.Equal(new[] { "casual" }, list.Select(l => l.Id));
        var denied = await rig.Relay(net + "1", lm: "main", waitJoin: false);
        Assert.Contains("may not join 'main'", denied.LastJoinError);
        var defaulted = await rig.Relay(net + "2", waitJoin: false); // default "main" isn't allowed either
        Assert.Null(defaulted.JoinedLm);
        var ok = await rig.Relay(net + "3", lm: "casual");
        Assert.Equal("casual", ok.JoinedLm);
    }

    [Fact]
    public async Task TwoRelays_SharedLm_StateFansOutAcrossRelays_WithReceiversLmId()
    {
        var net = NextIp();
        await using var rig = Start(Catalog(LmSharing.SharedExperimental));
        var ra = await rig.Relay(net + "2", lm: "casual", id: "home-a");
        var rb = await rig.Relay(net + "3", lm: "casual", id: "home-b");
        await using var a = await Cab(ra, net + "2", net + "21", 3);
        await using var b = await Cab(rb, net + "3", net + "31", 5);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 2));
        await RelayEndToEndTests.RegisterAsync(a, Ulg9(2, IPAddress.Parse(net + "21"))); await RelayEndToEndTests.RegisterAsync(b, Ulg9(4, IPAddress.Parse(net + "31")));
        await Task.Delay(150);
        var before = (await b.WaitFor(0, 0)).Count;

        var st = State(6);
        BinaryPrimitives.WriteUInt32LittleEndian(st.AsSpan(24), BinaryPrimitives.ReadUInt32LittleEndian(Ulg9(2, IPAddress.Parse(net + "21")).AsSpan(24)));
        await a.SendAsync(2, st); // card session: the relayed id 4 names the LM
        var got = await b.WaitFor(before + 1);
        Assert.True(got.Count >= before + 1, rig.All());
        var relayed = got[before].M;
        Assert.Equal((4, 0), RelayEndToEndTests.Id(relayed));
        Assert.Equal(LmIdOf(net + "3"), BinaryPrimitives.ReadUInt32LittleEndian(relayed.Payload.AsSpan(36))); // b's own LM, not a's

        var list = await RelayNode.ListLmsAsync("127.0.0.1", rig.Hub.Port, "x", TokBytes, CancellationToken.None);
        var seats = list.Single(l => l.Id == "casual").Seats!;
        Assert.Equal(new[] { (3, "home-a"), (5, "home-b") }, seats.Select(s => (s.Seat!.Value, s.Relay)));
    }

    [Fact]
    public async Task TwoRelays_IsolatedLm_NoFanOutAcrossRelays()
    {
        var net = NextIp();
        await using var rig = Start(Catalog());
        var ra = await rig.Relay(net + "2", lm: "casual", id: "home-a");
        var rb = await rig.Relay(net + "3", lm: "casual", id: "home-b");
        await using var a = await Cab(ra, net + "2", net + "21", 3);
        await using var b = await Cab(rb, net + "3", net + "31", 3); // same seat number in another home: fine when isolated
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 2));
        await a.SendAsync(2, State(6));
        Assert.Single(await b.WaitFor(2, 800));
    }

    [Fact]
    public async Task SharedLm_SeatCollision_NewcomerRefused_ExistingKeepsSeat()
    {
        var net = NextIp();
        await using var rig = Start(Catalog(LmSharing.SharedExperimental));
        var ra = await rig.Relay(net + "2", lm: "casual", id: "home-a");
        var rb = await rig.Relay(net + "3", lm: "casual", id: "home-b");
        await using var a = await Cab(ra, net + "2", net + "21", 4);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1));
        await using var b = await Cab(rb, net + "3", net + "31", 4); // answered locally by its relay
        Assert.True(await Until(() => rig.Logged("seat 4 is taken by cab 1 on 'home-a'") && rig.Logged("on shared LM 'casual'; keeping that cab")), rig.All());
        Assert.Equal(1, rig.Hub.CabsOn("casual"));
        var list = await RelayNode.ListLmsAsync("127.0.0.1", rig.Hub.Port, "x", TokBytes, CancellationToken.None);
        Assert.Equal("home-a", list.Single(l => l.Id == "casual").Seats!.Single().Relay);
        var n = await RelayEndToEndTests.RegisterAsync(a);
        await a.SendAsync(2, State(2));
        Assert.True((await a.WaitFor(n + 2)).Count >= n + 2, "existing cab still served by the hub");
    }

    [Fact]
    public async Task SharedLm_SeatCollision_ReplacePolicy_NewcomerTakesSeat()
    {
        var net = NextIp();
        await using var rig = Start(Catalog(LmSharing.SharedExperimental, conflict: SeatConflictPolicy.Replace));
        var ra = await rig.Relay(net + "2", lm: "casual", id: "home-a");
        var rb = await rig.Relay(net + "3", lm: "casual", id: "home-b");
        await using var a = await Cab(ra, net + "2", net + "21", 4);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1));
        await using var b = await Cab(rb, net + "3", net + "31", 4);
        Assert.True(await Until(() => rig.Logged("seat 4 taken over by relay 'home-b'")), rig.All());
        var list = await RelayNode.ListLmsAsync("127.0.0.1", rig.Hub.Port, "x", TokBytes, CancellationToken.None);
        Assert.Equal("home-b", list.Single(l => l.Id == "casual").Seats!.Single().Relay);
        Assert.True(await Until(() => rig.Logged("no seat (seat 4 was taken over")), rig.All()); // a's relay now answers a locally
    }

    [Fact]
    public async Task SameLan_SeatCollision_SecondCabIgnored_FirstStaysUp()
    {
        var net = NextIp();
        await using var rig = Start(Catalog());
        var r = await rig.Relay(net + "1");
        await using var first = await Cab(r, net + "1", net + "11", 6);
        await using var second = new SimCab(new IPEndPoint(IPAddress.Parse(net + "1"), r.SessionPort), new IPEndPoint(IPAddress.Parse(net + "12"), 48006));
        await second.ConnectAsync(expectAccept: false, timeoutMs: 600); // never accepted: seat 6 is taken
        Assert.True(rig.Logged("cab " + net + "12 refused: seat 6 is taken by cab " + net + "11"), rig.All());
        Assert.Equal(6, r.TakenSeats.Single().Seat);
        var n = await RelayEndToEndTests.RegisterAsync(first);
        await first.SendAsync(2, State(2));
        Assert.True((await first.WaitFor(n + 2)).Count >= n + 2, "first cab still served");
        Assert.Equal(1, rig.Hub.CabsOn("main"));
    }

    [Fact]
    public async Task SameLan_SeatCollision_ReplacePolicy_SecondCabTakesOver()
    {
        var net = NextIp();
        await using var rig = Start(Catalog());
        var r = await rig.Relay(net + "1", seat: SeatConflictPolicy.Replace);
        await using var first = await Cab(r, net + "1", net + "11", 7);
        await using var second = await Cab(r, net + "1", net + "12", 7);
        Assert.True(rig.Logged("seat 7 taken over by the cab at " + net + "12"), rig.All());
        Assert.Equal(IPAddress.Parse(net + "12"), r.TakenSeats.Single().Cab.Address);
        Assert.True(await Until(() => rig.Hub.CabsOn("main") == 1));
    }

    /// <summary>Synthetic ULG 11 card insert (no real card data).</summary>
    static byte[] Card()
    {
        var p = new byte[80];
        BinaryPrimitives.WriteUInt32LittleEndian(p, 80);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4), 11);
        System.Text.Encoding.ASCII.GetBytes("TESTCARD0000000000000000000000").CopyTo(p, 28);
        return p;
    }

    [Fact]
    public async Task HubRestart_RelayResyncsCabState_CardAlreadyIn_HubAnswersAgain()
    {
        var net = NextIp();
        await using var rig = Start(Catalog());
        var r = await rig.Relay(net + "1", lm: "casual");
        await using var cab = await Cab(r, net + "1", net + "11", 3);
        var n = await RelayEndToEndTests.RegisterAsync(cab);
        await cab.SendAsync(2, Card());
        Assert.True((await cab.WaitFor(n + 2)).Count >= n + 2, rig.All());
        Assert.True(await Until(() => rig.Logged("cab 1 card inserted")), rig.All());

        await rig.RestartHub();
        Assert.True(await Until(() => rig.Logged("resynced (card already in)"), 15_000), rig.All());
        Assert.True(rig.Logged("sent the hub the current state of 1 cab(s)"), rig.All());
        Assert.Equal(1, rig.Hub.CabsOn("casual"));
        var before = r.HubAnswers;
        var got = (await cab.WaitFor(1)).Count;
        await cab.SendAsync(2, State(2));
        Assert.True((await cab.WaitFor(got + 2)).Count >= got + 2, rig.All());
        Assert.True(await Until(() => r.HubAnswers >= before + 2), rig.All());
    }

    [Fact]
    public async Task RefusedCab_AsksAgain_GetsSeatOnceFreed_WarnsOnce()
    {
        var net = NextIp();
        await using var rig = Start(Catalog(LmSharing.SharedExperimental), holdMs: 500);
        var ra = await rig.Relay(net + "2", lm: "casual", id: "home-a");
        var rb = await rig.Relay(net + "3", lm: "casual", id: "home-b", retryMs: 1000);
        await using var a = await Cab(ra, net + "2", net + "21", 4);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1));
        await using var b = await Cab(rb, net + "3", net + "31", 4);
        Assert.True(await Until(() => rig.Logged("no seat (seat 4")), rig.All());
        await Task.Delay(4500); // two more asks, same answer
        int Warned() { lock (rig.Log) return rig.Log.Count(l => l.Contains("hub gave cab " + net + "31 no seat")); }
        Assert.Equal(1, Warned());

        await ra.DisposeAsync(); rig.Relays.Remove(ra);   // home-a goes away: seat 4 frees up
        Assert.True(await Until(async () => (await RelayNode.ListLmsAsync("127.0.0.1", rig.Hub.Port, "x", TokBytes, CancellationToken.None))
            .Single(l => l.Id == "casual").Seats!.SingleOrDefault()?.Relay == "home-b", 10_000), rig.All());
        await b.SendAsync(2, State(2));
        Assert.True(await Until(() => rig.Logged("cab " + net + "31 got a seat on the hub")), rig.All());
    }

    static async Task<bool> Until(Func<Task<bool>> cond, int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms) { if (await cond()) return true; await Task.Delay(200); }
        return await cond();
    }

    [Fact]
    public async Task DroppedRelay_SeatsHeld_OthersRefused_SameRelayGetsThemBack()
    {
        var net = NextIp();
        await using var rig = Start(Catalog(LmSharing.SharedExperimental, casualMax: 2));
        var ra = await rig.Relay(net + "2", lm: "casual", id: "home-a");
        var rb = await rig.Relay(net + "3", lm: "casual", id: "home-b");
        var a = await Cab(ra, net + "2", net + "21", 4);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1));

        await a.DisposeAsync(); await ra.DisposeAsync(); rig.Relays.Remove(ra);   // home-a crashes
        Assert.True(await Until(() => rig.Hub.HeldOn("casual") == 1), rig.All());
        Assert.True(rig.Logged("relay 'home-a' dropped: holding its 1 seat(s) on LM 'casual'"), rig.All());
        var seat = (await RelayNode.ListLmsAsync("127.0.0.1", rig.Hub.Port, "x", TokBytes, CancellationToken.None)).Single(l => l.Id == "casual").Seats!.Single();
        Assert.Equal(4, seat.Seat); Assert.Equal("home-a (reconnecting)", seat.Relay);

        await using var b = await Cab(rb, net + "3", net + "31", 4);   // someone else on seat 4 meanwhile
        Assert.True(await Until(() => rig.Logged("is held for a cab on 'home-a'")), rig.All());
        Assert.Equal(0, rig.Hub.CabsOn("casual"));

        var ra2 = await rig.Relay(net + "2", lm: "casual", id: "home-a");   // home-a is back, same cab
        await using var a2 = await Cab(ra2, net + "2", net + "21", 4);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1 && rig.Hub.HeldOn("casual") == 0), rig.All());
        var back = (await RelayNode.ListLmsAsync("127.0.0.1", rig.Hub.Port, "x", TokBytes, CancellationToken.None)).Single(l => l.Id == "casual").Seats!.Single();
        Assert.Equal("home-a", back.Relay);
        Assert.Equal(seat.SinceUtc, back.SinceUtc);   // same seat, same "since"
    }

    [Fact]
    public async Task HeldSeat_Expires_ThenOthersMayTakeIt()
    {
        var net = NextIp();
        await using var rig = Start(Catalog(casualMax: 1), holdMs: 700);
        var ra = await rig.Relay(net + "2", lm: "casual", id: "home-a");
        var a = await Cab(ra, net + "2", net + "21", 1);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1));
        await a.DisposeAsync(); await ra.DisposeAsync(); rig.Relays.Remove(ra);
        Assert.True(await Until(() => rig.Hub.HeldOn("casual") == 1), rig.All());
        var early = await rig.Relay(net + "3", lm: "casual", id: "home-b", waitJoin: false);  // LM full while held
        Assert.Contains("full", early.LastJoinError);
        Assert.True(await Until(() => rig.Hub.HeldOn("casual") == 0, 3000));
        var late = await rig.Relay(net + "4", lm: "casual", id: "home-c");
        Assert.Equal("casual", late.JoinedLm);
    }

    [Fact]
    public async Task QuietCab_SameTerminalReclaimsSeat_OtherCabIsHeldOff()
    {
        // After 15 s (1 s in this test) with no packets the cab is dropped locally, but CabDown is
        // delayed for the hold window so the hub (even an older one) still lists the seat as taken.
        // The same cab reclaiming that TERMINAL No. is not a 21-01; another home is refused.
        var net = NextIp();
        await using var rig = Start(Catalog(LmSharing.SharedExperimental));
        var ra = await rig.Relay(net + "2", lm: "casual", id: "home-a", idleSeconds: 1, idleHoldMs: 5_000);
        var rb = await rig.Relay(net + "3", lm: "casual", id: "home-b");
        var a = await Cab(ra, net + "2", net + "21", 4);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1));
        await a.DisposeAsync();
        Assert.True(await Until(() => rig.Logged("left (no packets for 1 s)"), 4000), rig.All());
        // Still listed on the hub during the hold (no CabDown yet).
        Assert.Equal(1, rig.Hub.CabsOn("casual"));
        Assert.Equal(0, rig.Hub.HeldOn("casual"));

        await using var b = await Cab(rb, net + "3", net + "31", 4);
        Assert.True(await Until(() => rig.Logged("seat 4 is taken by cab") && rig.Logged("on 'home-a'")), rig.All());
        Assert.Equal(1, rig.Hub.CabsOn("casual"));

        await using var a2 = await Cab(ra, net + "2", net + "21", 4);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1), rig.All());
        var seat = (await RelayNode.ListLmsAsync("127.0.0.1", rig.Hub.Port, "x", TokBytes, CancellationToken.None)).Single(l => l.Id == "casual").Seats!.Single();
        Assert.Equal(4, seat.Seat);
        Assert.Equal("home-a", seat.Relay);
        Assert.DoesNotContain("(reconnecting)", seat.Relay);
    }

    [Fact]
    public async Task QuietCab_HoldExpires_OtherCabMayTakeSeat()
    {
        var net = NextIp();
        await using var rig = Start(Catalog(LmSharing.SharedExperimental));
        var ra = await rig.Relay(net + "2", lm: "casual", id: "home-a", idleSeconds: 1, idleHoldMs: 800);
        var rb = await rig.Relay(net + "3", lm: "casual", id: "home-b");
        var a = await Cab(ra, net + "2", net + "21", 4);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1));
        await a.DisposeAsync();
        Assert.True(await Until(() => rig.Logged("left (no packets for 1 s)"), 4000), rig.All());
        Assert.Equal(1, rig.Hub.CabsOn("casual")); // still listed during the hold
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 0, 3000), rig.All()); // CabDown after hold
        await using var b = await Cab(rb, net + "3", net + "31", 4);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1), rig.All());
        var seat = (await RelayNode.ListLmsAsync("127.0.0.1", rig.Hub.Port, "x", TokBytes, CancellationToken.None)).Single(l => l.Id == "casual").Seats!.Single();
        Assert.Equal("home-b", seat.Relay);
    }

    [Fact]
    public async Task CabLinks_ReportQuietTimeAndDropCountdown_ThenClear()
    {
        // [2026-11-20] The Client's import guard shows "cab on Seat 4 drops in N s" from this.
        var net = NextIp();
        await using var rig = Start(Catalog());
        var r = await rig.Relay(net + "1", lm: "casual", idleSeconds: 2);
        var c = await Cab(r, net + "1", net + "11", 4);
        Assert.True(await Until(() => r.CabCount == 1), rig.All());
        var live = r.CabLinks().Single();
        Assert.Equal(net + "11", live.Address);
        Assert.InRange(live.DropsInMs, 1, 2000);
        await c.DisposeAsync();
        Assert.True(await Until(() => r.CabLinks().SingleOrDefault() is { QuietMs: >= 500 } q && q.DropsInMs <= 1500, 3000), rig.All());
        Assert.True(await Until(() => r.CabLinks().Count == 0 && r.CabCount == 0, 4000), rig.All());
    }

    [Fact]
    public async Task ReleaseSeat_FreesAtOnce_AndTellsTheHub_WithoutWaitingForIdle()
    {
        // [2026-11-20] The Client calls this when a cab's game process exits: the seat must not stay taken for the idle timeout.
        var net = NextIp();
        await using var rig = Start(Catalog());
        var r = await rig.Relay(net + "1", lm: "casual", idleSeconds: 60);
        var c = await Cab(r, net + "1", net + "11", 4);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1 && r.TakenSeats.Count == 1), rig.All());
        var seat = r.TakenSeats.Single().Seat;
        Assert.True(r.SeatLinked(seat));
        await c.DisposeAsync();   // the game process exited: no more packets
        await Task.Delay(300);
        Assert.Equal(0, r.ReleaseSeat(seat, System.Net.IPAddress.Parse(net + "99")));   // another IP's cab: left alone
        Assert.Single(r.TakenSeats);
        Assert.Equal(1, r.ReleaseSeat(seat, System.Net.IPAddress.Parse(net + "11")));
        Assert.Empty(r.TakenSeats);
        Assert.False(r.SeatLinked(seat));
        Assert.Equal(0, r.CabCount);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 0, 3000), rig.All());
        Assert.Equal(0, r.ReleaseSeat(seat));
    }

    [Fact]
    public async Task LastCabLeaves_KeepaliveContinues()
    {
        // Live bug 2026-11-18: after the only cab went idle the hub keepalive looked like it died
        // with the cab. It must keep pinging with no cabs on the LAN.
        var net = NextIp();
        await using var rig = Start(Catalog());
        var r = await rig.Relay(net + "1", lm: "casual", idleSeconds: 1);
        var c = await Cab(r, net + "1", net + "11", 4);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1));
        await c.DisposeAsync();
        Assert.True(await Until(() => rig.Logged("left (no packets for 1 s)"), 4000), rig.All());
        int trips;
        lock (rig.Log) trips = rig.Log.Count(l => l.Contains("hub round trip"));
        Assert.True(await Until(() =>
        {
            lock (rig.Log) return rig.Log.Count(l => l.Contains("hub round trip")) >= trips + 2;
        }, 8000), rig.All());
        Assert.True(r.HubConnected);
        Assert.Equal("casual", r.JoinedLm);
        Assert.False(rig.Logged("hub stopped answering"));
        Assert.False(rig.Logged("hub connection closed"));
    }

    [Fact]
    public void HubRetryDelay_DoublesUpToTheCeiling()
    {
        Assert.Equal(10_000, RelayNode.HubRetryDelayMs(10_000, 300_000, 0, 0));
        Assert.Equal(20_000, RelayNode.HubRetryDelayMs(10_000, 300_000, 1, 0));
        Assert.Equal(40_000, RelayNode.HubRetryDelayMs(10_000, 300_000, 2, 0));
        Assert.Equal(160_000, RelayNode.HubRetryDelayMs(10_000, 300_000, 4, 0));
        Assert.Equal(300_000, RelayNode.HubRetryDelayMs(10_000, 300_000, 5, 0));
        Assert.Equal(300_000, RelayNode.HubRetryDelayMs(10_000, 300_000, 20, 0));
        var rng = new Random(1);
        var jittered = RelayNode.HubRetryDelayMs(10_000, 300_000, 0, 0.2, rng);
        Assert.InRange(jittered, 8_000, 12_000);
    }

    [Fact]
    public async Task EmptyHubHost_DoesNotTryToReconnect()
    {
        // Live bug 2026-11-22: Local mode sets HubHost to "" and the tunnel loop
        // spammed "reconnecting to the hub" every 10 s without ever reaching a hub.
        var net = NextIp();
        var log = new List<string>();
        void L(string s) { lock (log) log.Add(s); }
        await using var r = new RelayNode(new RelayOptions
        {
            LanIp = IPAddress.Parse(net + "1"), HubHost = "", HubPort = 48100, RelayId = "local",
            Token = TokBytes, SessionPort = 0, Discovery = false, LocalFallback = true,
            HubRetryMinMs = 20, HubRetrySummaryMs = 50, Info = L, Warn = L, Debug = L,
        });
        r.Start();
        await Task.Delay(300);
        lock (log)
        {
            Assert.DoesNotContain(log, l => l.Contains("reconnecting to the hub"));
            Assert.DoesNotContain(log, l => l.Contains("unavailable"));
            Assert.DoesNotContain(log, l => l.Contains("still can't reach the hub"));
        }
        Assert.False(r.HubConnected);
    }

    [Fact]
    public async Task UnreachableHub_LogsFirstErrorThenASummary_NotReconnectSpam()
    {
        var net = NextIp();
        var log = new List<string>();
        void L(string s) { lock (log) log.Add(s); }
        await using var r = new RelayNode(new RelayOptions
        {
            LanIp = IPAddress.Parse(net + "1"), HubHost = "127.0.0.1", HubPort = 1, RelayId = "home-a",
            Token = TokBytes, SessionPort = 0, Discovery = false, LocalFallback = true,
            HubRetryMinMs = 40, HubRetryMaxMs = 80, HubRetrySummaryMs = 150, HubRetryJitter = 0,
            Info = L, Warn = L, Debug = L,
        });
        r.Start();
        Assert.True(await Until(() => { lock (log) return log.Any(l => l.Contains("unavailable")); }, 3000), string.Join("\n", log));
        await Task.Delay(80);
        lock (log)
        {
            Assert.Equal(1, log.Count(l => l.Contains("unavailable")));
            Assert.Equal(0, log.Count(l => l.Contains("reconnecting to the hub")));
            Assert.Equal(0, log.Count(l => l.Contains("still can't reach the hub")));
        }
        Assert.True(await Until(() => { lock (log) return log.Any(l => l.Contains("still can't reach the hub")); }, 2000), string.Join("\n", log));
        await Task.Delay(200);
        lock (log)
        {
            Assert.Equal(1, log.Count(l => l.Contains("unavailable")));
            Assert.Equal(0, log.Count(l => l.Contains("reconnecting to the hub")));
            var summaries = log.Where(l => l.Contains("still can't reach the hub")).ToList();
            Assert.True(summaries.Count is >= 1 and <= 3, string.Join("\n", log));
            Assert.Contains("tries", summaries[0], StringComparison.Ordinal);
            Assert.Contains("last error", summaries[0], StringComparison.Ordinal);
        }
        Assert.False(r.HubConnected);
    }

    [Fact]
    public async Task HubSilence_ReconnectsAndRejoins()
    {
        // Live bug 2026-11-18: "hub stopped answering" returned from the receive loop and never
        // retried, so new cabs got 21-01 until the relay was restarted.
        var net = NextIp();
        await using var rig = Start(Catalog());
        var r = await rig.Relay(net + "1", lm: "casual", deadAfterMs: 800);
        await using var c = await Cab(r, net + "1", net + "11", 4);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1));
        int joined;
        lock (rig.Log) joined = rig.Log.Count(l => l.Contains("joined LM"));
        rig.Hub.MuteConnectedRelays();
        Assert.True(await Until(() => rig.Logged("hub stopped answering"), 5000), rig.All());
        Assert.False(rig.Logged("reconnecting to the hub"));
        Assert.True(await Until(() =>
        {
            lock (rig.Log) return rig.Log.Count(l => l.Contains("joined LM")) > joined;
        }, 10_000), rig.All());
        Assert.Equal("casual", r.JoinedLm);
        Assert.True(r.HubConnected);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1, 10_000), rig.All());
    }

    [Fact]
    public async Task HubDiesWithMessagesInFlight_RelayAnswersThemLocally()
    {
        var net = NextIp();
        await using var rig = Start(Catalog(), injectRttMs: 8000);   // the hub takes 8 s to answer anything
        var r = await rig.Relay(net + "1", lm: "casual", joinWaitMs: 9500);
        var c = new SimCab(new IPEndPoint(IPAddress.Parse(net + "1"), r.SessionPort), new IPEndPoint(IPAddress.Parse(net + "11"), 48002));
        await using var _ = c;
        await c.ConnectAsync();
        await c.SendAsync(0, Hello);                       // goes to the slow hub
        await Task.Delay(1000);
        await rig.Hub.DisposeAsync();                      // hub dies before answering
        Assert.Single(await c.WaitFor(1, 5000));           // answered by the relay instead of waiting for the cab's timeout
        Assert.True(await Until(() => rig.Logged("unanswered messages locally after the hub connection dropped")), rig.All());
        rig.Hub = new HubServer(rig.HubOptions);           // so DisposeAsync has something to stop
    }

    [Fact]
    public async Task HubRestart_SeatedCabsComeBackFirst_RefusedOnesWaitForRetry()
    {
        var net = NextIp();
        await using var rig = Start(Catalog(LmSharing.SharedExperimental), holdMs: 0);
        var ra = await rig.Relay(net + "2", lm: "casual", id: "home-a");
        var rb = await rig.Relay(net + "3", lm: "casual", id: "home-b", retryMs: 60_000);
        await using var a = await Cab(ra, net + "2", net + "21", 4);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1));
        await using var b = await Cab(rb, net + "3", net + "31", 4);           // refused: home-a holds seat 4
        Assert.True(await Until(() => rig.Logged("no seat (seat 4")), rig.All());
        await rig.RestartHub();
        // Whichever relay reconnects first, the refused cab does not re-claim seat 4 on reconnect.
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1, 15_000), rig.All());
        await Task.Delay(1500);
        var seat = (await RelayNode.ListLmsAsync("127.0.0.1", rig.Hub.Port, "x", TokBytes, CancellationToken.None)).Single(l => l.Id == "casual").Seats!.Single();
        Assert.Equal("home-a", seat.Relay);
    }

    static async Task<IReadOnlyList<SeatInfo>> SeatsOn(Rig rig, string lm) =>
        (await RelayNode.ListLmsAsync("127.0.0.1", rig.Hub.Port, "x", TokBytes, CancellationToken.None)).Single(l => l.Id == lm).Seats!;

    [Fact]
    public async Task HubRestart_HeldAndPlayingSeats_SurviveViaStateFile_OthersRefusedMeanwhile()
    {
        // Bug: held seats lived only in memory. A hub restart while home-a was reconnecting freed its
        // seat, and home-b's retrying cab took it.
        var net = NextIp();
        var state = Path.Combine(Path.GetTempPath(), $"hub-seats-test-{Guid.NewGuid():N}.json");
        try
        {
            await using var rig = Start(Catalog(LmSharing.SharedExperimental), holdMs: 60_000, stateFile: state);
            var ra = await rig.Relay(net + "2", lm: "casual", id: "home-a");
            var rc = await rig.Relay(net + "4", lm: "casual", id: "home-c");
            var a = await Cab(ra, net + "2", net + "21", 4);
            await using var c = await Cab(rc, net + "4", net + "41", 6);
            Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 2));
            await a.DisposeAsync(); await ra.DisposeAsync(); rig.Relays.Remove(ra);      // home-a drops: seat 4 held
            Assert.True(await Until(() => rig.Hub.HeldOn("casual") == 1), rig.All());
            await rig.RestartHub();                                                       // hub restarts while held
            Assert.True(rig.Logged("holding 2 seat(s) from before the restart"), rig.All());
            Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1 && rig.Hub.HeldOn("casual") == 1, 10_000), rig.All()); // home-c reclaimed seat 6

            var rb = await rig.Relay(net + "3", lm: "casual", id: "home-b", retryMs: 300);   // keeps asking for seat 4
            await using var b = await Cab(rb, net + "3", net + "31", 4);
            Assert.True(await Until(() => rig.Logged("is held for a cab on 'home-a'")), rig.All());
            await Task.Delay(1000);
            Assert.DoesNotContain(await SeatsOn(rig, "casual"), x => x.Seat == 4 && x.Relay == "home-b");

            var ra2 = await rig.Relay(net + "2", lm: "casual", id: "home-a");               // home-a is back
            await using var a2 = await Cab(ra2, net + "2", net + "21", 4);
            Assert.True(await Until(async () => (await SeatsOn(rig, "casual")).Any(x => x.Seat == 4 && x.Relay == "home-a"), 3000), rig.All());
            Assert.DoesNotContain(Tok, File.ReadAllText(state));
        }
        finally { File.Delete(state); }
    }

    [Fact]
    public async Task HubRestart_FastRetryingCab_DoesNotBeatThePlayingCab_WithStateFile()
    {
        var net = NextIp();
        var state = Path.Combine(Path.GetTempPath(), $"hub-seats-test-{Guid.NewGuid():N}.json");
        try
        {
            await using var rig = Start(Catalog(LmSharing.SharedExperimental), holdMs: 60_000, stateFile: state);
            var ra = await rig.Relay(net + "2", lm: "casual", id: "home-a");
            var rb = await rig.Relay(net + "3", lm: "casual", id: "home-b", retryMs: 200);
            await using var a = await Cab(ra, net + "2", net + "21", 4);
            Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1));
            await using var b = await Cab(rb, net + "3", net + "31", 4);
            Assert.True(await Until(() => rig.Logged("no seat (seat 4")), rig.All());
            await rig.RestartHub();
            await Task.Delay(4000);   // both relays back; home-b asked again many times
            var seat = Assert.Single(await SeatsOn(rig, "casual"), x => x.Seat == 4);
            Assert.Equal("home-a", seat.Relay);
        }
        finally { File.Delete(state); }
    }

    [Fact]
    public async Task SameRelayName_FromAnotherAddress_RefusedJoin_CantStealSeatOrHold()
    {
        // Bug: seats were matched to relays by name alone. Another home using the same relay name (shared
        // token) took a held seat, or pushed a playing cab with the same LAN address off its seat.
        var net = NextIp();
        await using var rig = Start(Catalog(LmSharing.SharedExperimental));
        var ra = await rig.Relay(net + "2", lm: "casual", id: "home", from: "127.0.0.1");
        await using var a = await Cab(ra, net + "2", net + "21", 4);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1));

        var twin = await rig.Relay(net + "3", lm: "casual", id: "home", from: "127.0.0.2", waitJoin: false);
        Assert.Contains("already connected from somewhere else", twin.LastJoinError);
        var twinUpper = await rig.Relay(net + "4", lm: "casual", id: "HOME", from: "127.0.0.3", waitJoin: false);
        Assert.Contains("already connected from somewhere else", twinUpper.LastJoinError);
        await twin.DisposeAsync(); rig.Relays.Remove(twin); await twinUpper.DisposeAsync(); rig.Relays.Remove(twinUpper);

        await a.DisposeAsync(); await ra.DisposeAsync(); rig.Relays.Remove(ra);   // the real "home" drops: seat 4 held
        Assert.True(await Until(() => rig.Hub.HeldOn("casual") == 1), rig.All());
        var other = await rig.Relay(net + "2", lm: "casual", id: "home", from: "127.0.0.2");   // same name + LAN, other place
        await using var o = await Cab(other, net + "2", net + "21", 4);
        Assert.True(await Until(() => rig.Logged("is held for a cab on 'home'")), rig.All());
        Assert.Equal(1, rig.Hub.HeldOn("casual"));
        Assert.Equal(0, rig.Hub.CabsOn("casual"));
    }

    [Fact]
    public async Task CabLinkReset_KeepsItsSeat_NoGap_AndFullLmDoesNotRefuseIt()
    {
        // Bug: on a cab's link reset (it reconnects) the relay sent CabDown first: for a moment the seat
        // was free for another home, and on a full LM the cab's own old entry could count against it.
        var net = NextIp();
        await using var rig = Start(Catalog(LmSharing.SharedExperimental, casualMax: 2));
        var ra = await rig.Relay(net + "2", lm: "casual", id: "home-a");
        var rb = await rig.Relay(net + "3", lm: "casual", id: "home-b", retryMs: 200);
        var rc = await rig.Relay(net + "4", lm: "casual", id: "home-c");
        await using var a = await Cab(ra, net + "2", net + "21", 4);
        await using var c = await Cab(rc, net + "4", net + "41", 7);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 2));
        await using var b = await Cab(rb, net + "3", net + "31", 4);   // refused, asks again every 200 ms
        for (var i = 0; i < 5; i++)
        {
            await a.ConnectAsync();                                     // cab reconnects its link
            await a.SendAsync(0, Hello);
            Assert.NotEmpty(await a.WaitFor(1));
            await Task.Delay(150);
        }
        await Task.Delay(600);
        var seats = await SeatsOn(rig, "casual");
        Assert.Equal("home-a", Assert.Single(seats, x => x.Seat == 4).Relay);
        Assert.Equal(2, rig.Hub.CabsOn("casual"));
        Assert.False(rig.Logged($"({net}21) refused"), rig.All());
    }

    [Fact]
    public async Task RelayBackWithAnotherCabOnTheSeat_DropsItsOwnStaleHold()
    {
        // Bug (churn sim): a relay that came back with a different cab on the same seat left the old cab's
        // held seat behind, so the seat map showed "home-a (reconnecting)" next to home-a's live cab and the
        // LM counted the seat twice for a minute.
        var net = NextIp();
        await using var rig = Start(Catalog(LmSharing.SharedExperimental));
        var ra = await rig.Relay(net + "2", lm: "casual", id: "home-a");
        var x = await Cab(ra, net + "2", net + "21", 5);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1));
        await x.DisposeAsync(); await ra.DisposeAsync(); rig.Relays.Remove(ra);
        Assert.True(await Until(() => rig.Hub.HeldOn("casual") == 1), rig.All());
        var ra2 = await rig.Relay(net + "2", lm: "casual", id: "home-a");
        await using var y = await Cab(ra2, net + "2", net + "22", 5);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1 && rig.Hub.HeldOn("casual") == 0), rig.All());
        Assert.Equal("home-a", Assert.Single(await SeatsOn(rig, "casual")).Relay);
    }
}
