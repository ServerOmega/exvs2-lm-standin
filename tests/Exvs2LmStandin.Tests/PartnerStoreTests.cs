using System.Diagnostics;
using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using Exvs2LmStandin.Lm;
using Exvs2LmStandin.Relay;
using Xunit;
using SimCab = Exvs2LmStandin.Tests.RelayEndToEndTests.SimCab;

namespace Exvs2LmStandin.Tests;

/// <summary>[2026-12-16] Partner stores: two cards at different homes on a store of their own (Route Battle and
/// in-store partner play without being on the same LM).</summary>
public class PartnerStoreUnitTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    const string Store = "0123456789abcdef0123456789abcdef";

    [Fact]
    public void Pass_CarriesTheStore_OldPassHasNone()
    {
        using var issuer = CardSignin.NewKey();
        var id = CardSignin.PassId(CardSignin.PublicKey(CardSignin.CardKey(new byte[32])));
        var withStore = CardSignin.IssuePass(issuer, "la", id, T0, TimeSpan.FromMinutes(15), Store);
        var plain = CardSignin.IssuePass(issuer, "la", id, T0, TimeSpan.FromMinutes(15));
        ECDsa? Trust(string iss) => iss == "la" ? issuer : null;
        Assert.Equal(Store, CardSignin.VerifyPass(withStore, Trust, T0, out _)!.Store);
        Assert.Null(CardSignin.VerifyPass(plain, Trust, T0, out _)!.Store);
    }

    [Theory]
    [InlineData("0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("0123")]
    [InlineData("../../etc/passwd0123456789abcdef")]
    public void Pass_BadStore_IsNotIssued(string store)
    {
        using var issuer = CardSignin.NewKey();
        var id = CardSignin.PassId(CardSignin.PublicKey(CardSignin.CardKey(new byte[32])));
        Assert.Throws<ArgumentException>(() => CardSignin.IssuePass(issuer, "la", id, T0, TimeSpan.FromMinutes(15), store));
    }

    [Fact]
    public void StoreOf_OnlyPairIdsWithAWellFormedStore()
    {
        Assert.Equal(Store, PairStoreOptions.StoreOf("pair-" + Store));
        Assert.Null(PairStoreOptions.StoreOf("pair-" + Store.ToUpperInvariant()));
        Assert.Null(PairStoreOptions.StoreOf("pair-abc"));
        Assert.Null(PairStoreOptions.StoreOf("main"));
        Assert.Null(PairStoreOptions.StoreOf(null));
        var d = new PairStoreOptions { Enabled = true }.Definition(Store);
        Assert.Equal("pair-" + Store, d.Id);
        Assert.False(d.Public);
        Assert.Equal(2, d.MaxCabs);
        Assert.Equal(LmSharing.SharedExperimental, d.Sharing);
        Assert.Equal(PeerAddressMode.Virtual, d.PeerAddress);
    }

    [Fact]
    public void Catalog_PairStoresSection_AndPairIdsAreKept()
    {
        var p = Path.Combine(Directory.CreateTempSubdirectory("lmcat").FullName, "lms.json");
        File.WriteAllText(p, """{"lms":[{"id":"main"}],"pairStores":{"enabled":true,"maxStores":8}}""");
        var c = LmCatalog.Load(p);
        Assert.True(c.PairStores.Enabled);
        Assert.Equal(8, c.PairStores.MaxStores);
        File.WriteAllText(p, """{"lms":[{"id":"main"}]}""");
        Assert.False(LmCatalog.Load(p).PairStores.Enabled); // off unless the hub turns it on
        File.WriteAllText(p, """{"lms":[{"id":"pair-x"}]}""");
        Assert.Contains("partner stores", Assert.Throws<ArgumentException>(() => LmCatalog.Load(p)).Message);
    }

    [Theory]
    [InlineData(3, "192.168.1.21", "198.18.3.21")]
    [InlineData(1, "10.0.0.254", "198.18.1.254")]
    public void VirtualAddress_KeepsTheLastByte_SeatInTheThird(int seat, string lan, string want)
    {
        var v = PeerAddressRewrite.VirtualAddress(seat, IPAddress.Parse(lan))!;
        Assert.Equal(IPAddress.Parse(want), v);
        Assert.True(PeerAddressRewrite.IsVirtual(v));
        Assert.False(PeerAddressRewrite.IsVirtual(IPAddress.Parse(lan)));
        // the terminal id the game builds from the address (last byte << 24 | 0x026400 | 0x40 + seat) is unchanged
        var id = ((uint)IPAddress.Parse(lan).GetAddressBytes()[3] << 24) | 0x026400u | (uint)(0x40 + seat);
        Assert.Equal(v, PeerAddressRewrite.VirtualAddressOfCabId(id));
    }

    [Fact]
    public void VirtualAddress_RefusesWhatItCannotMap()
    {
        Assert.Null(PeerAddressRewrite.VirtualAddress(0, IPAddress.Parse("192.168.1.2")));
        Assert.Null(PeerAddressRewrite.VirtualAddress(3, IPAddress.Parse("2001:db8::1")));
        Assert.Null(PeerAddressRewrite.VirtualAddressOfCabId(0x00026440u | 21u << 24)); // seat 0
        Assert.Null(PeerAddressRewrite.VirtualAddressOfCabId(0x15000043u));
        Assert.True(PeerAddressRewrite.IsVirtual(IPAddress.Parse("198.19.255.1")));
        Assert.False(PeerAddressRewrite.IsVirtual(IPAddress.Parse("198.20.0.1")));
    }

    [Fact]
    public void OwnClockList_IsRecognized()
    {
        var p = new byte[128];
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(8), 0x15026443);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(20), 0x15026443);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(24), uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(28), uint.MaxValue);
        Assert.Equal(0x15026443u, LmTerminalHub.OwnClockListId(p));
        var probe = new byte[24];
        Assert.Null(LmTerminalHub.OwnClockListId(probe));
        p[24] = 0;
        Assert.Null(LmTerminalHub.OwnClockListId(p));
    }

    [Fact]
    public void RemoteClockList_AnswersProbes_ALocalCabWins()
    {
        var hub = LmApplication.NewTrackingHub();
        hub.SetRemoteClockList(7, new byte[] { 1 });
        Assert.Equal(new byte[] { 1 }, hub.ClockListOf(7));
        hub.Join(new object(), 7);
        hub.SetClockList(7, new byte[] { 2 });
        Assert.Equal(new byte[] { 2 }, hub.ClockListOf(7));
        hub.ClearRemoteClockLists();
        Assert.Empty(hub.RemoteClockIds);
    }
}


/// <summary>[2026-12-16] Partner stores through a real hub: card pass with a store claim, two homes.</summary>
public class PartnerStoreHubTests
{
    const string Store = "00112233445566778899aabbccddeeff";
    const string Other = "ffeeddccbbaa99887766554433221100";

    sealed class Rig : IAsyncDisposable
    {
        public required HubServer Hub;
        public required ECDsa Issuer;
        public required ECDsa HubKey;
        public readonly List<string> Log = new();
        public readonly List<RelayNode> Relays = new();
        public string All() { lock (Log) return string.Join("\n", Log); }
        public CardCredential Cred(int owner, string? store)
        {
            var card = CardSignin.CardKey(Owner(owner));
            var pass = CardSignin.IssuePass(Issuer, "la", CardSignin.PassId(CardSignin.PublicKey(card)), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(10), store);
            return new CardCredential { CardKey = card, Pass = pass, HubKeyPin = CardSignin.Fingerprint(CardSignin.PublicKey(HubKey)) };
        }
        public async ValueTask DisposeAsync() { foreach (var r in Relays) await r.DisposeAsync(); await Hub.DisposeAsync(); }
    }

    static byte[] Owner(int n) { var b = new byte[32]; b[0] = (byte)n; b[31] = 0x5a; return b; }

    static Rig Start(bool enabled = true, int maxStores = 64)
    {
        var issuer = CardSignin.NewKey();
        var hubKey = CardSignin.NewKey();
        var log = new List<string>();
        void L(string s) { lock (log) log.Add(s); }
        var catalog = new LmCatalog(new[] { new LmDefinition { Id = "main", Name = "Main" } })
        {
            PairStores = new PairStoreOptions { Enabled = enabled, MaxStores = maxStores, LmSettings = new LmBootSettings { PeerSync = true } },
        };
        var hub = new HubServer(new HubOptions
        {
            Listen = new IPEndPoint(IPAddress.Loopback, 0), TokenFor = _ => TunnelCrypto.TokenBytes("partner-store-token-0123456789"),
            Catalog = catalog,
            Card = new CardSigninOptions { HubKey = hubKey, IssuerKey = iss => iss == "la" ? issuer : null, MaxCabsPerCard = 2, MaxCardsPerIp = 8, HandshakesPerIpPerMinute = 600, BannedCards = new HashSet<string>() },
            Info = L, Debug = L,
        });
        hub.Start();
        var rig = new Rig { Hub = hub, Issuer = issuer, HubKey = hubKey };
        rig.Log.Clear();
        return rig;
    }

    static int _ipBase = 140;
    static string NextIp() => $"127.0.{Interlocked.Increment(ref _ipBase)}.";

    static async Task<RelayNode> Relay(Rig r, int owner, string? store, string lm, string lan, bool waitJoin = true)
    {
        var relay = new RelayNode(new RelayOptions
        {
            HubLocalAddress = IPAddress.Parse(lan), LanIp = IPAddress.Parse(lan), HubHost = "127.0.0.1", HubPort = r.Hub.Port, RelayId = "home" + owner,
            CardAuth = _ => Task.FromResult(r.Cred(owner, store)), SessionPort = 0, Discovery = false, Lm = lm, JoinRetryMs = 60_000,
            LmSettings = new LmBootSettings { PeerSync = true },
            HubRetryMinMs = 200, HubRetryMaxMs = 1000, HubRetryJitter = 0,
            Info = s => { lock (r.Log) r.Log.Add(s); }, Warn = s => { lock (r.Log) r.Log.Add("W " + s); }, Debug = s => { lock (r.Log) r.Log.Add(s); },
        });
        relay.Start();
        r.Relays.Add(relay);
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 5000 && (waitJoin ? relay.JoinedLm is null : relay.LastJoinError is null)) await Task.Delay(10);
        if (waitJoin) Assert.True(relay.JoinedLm is not null, r.All());
        return relay;
    }

    static async Task<bool> Until(Func<bool> cond, int ms = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms) { if (cond()) return true; await Task.Delay(10); }
        return cond();
    }

    [Fact]
    public async Task TwoCards_SameStoreClaim_JoinTheirStore_NeverListed()
    {
        var net = NextIp();
        await using var r = Start();
        var a = await Relay(r, 1, Store, "pair-" + Store, net + "2");
        var b = await Relay(r, 2, Store, "pair-" + Store, net + "3");
        Assert.Equal("pair-" + Store, a.JoinedLm);
        Assert.True(a.JoinedShared && b.JoinedShared);
        Assert.Equal(1, r.Hub.PairStoreCount);
        var lms = await RelayNode.ListLmsAsync("127.0.0.1", r.Hub.Port, "lister", r.Cred(3, Store), new CancellationTokenSource(5000).Token);
        Assert.DoesNotContain(lms, l => l.Id.StartsWith("pair-"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Other)]
    public async Task ACardWithoutThatStoreInItsPass_IsToldThereIsNoSuchLm(string? passStore)
    {
        var net = NextIp();
        await using var r = Start();
        var x = await Relay(r, 1, passStore, "pair-" + Store, net + "2", waitJoin: false);
        Assert.Null(x.JoinedLm);
        Assert.Contains("no LM called", x.LastJoinError);
        Assert.Equal(passStore is null ? 0 : 0, r.Hub.PairStoreCount);
    }

    [Fact]
    public async Task PartnerStoresOff_NoStoreIsMade()
    {
        var net = NextIp();
        await using var r = Start(enabled: false);
        var x = await Relay(r, 1, Store, "pair-" + Store, net + "2", waitJoin: false);
        Assert.Null(x.JoinedLm);
        Assert.Equal(0, r.Hub.PairStoreCount);
    }

    [Fact]
    public async Task HubFull_SaysTryAgain()
    {
        var net = NextIp();
        await using var r = Start(maxStores: 1);
        await Relay(r, 1, Store, "pair-" + Store, net + "2");
        var x = await Relay(r, 2, Other, "pair-" + Other, net + "3", waitJoin: false);
        Assert.Contains("no room", x.LastJoinError);
    }

    // ---- what the cabs are told ----

    static byte[] Hello => RelayEndToEndTests.Fixture().Single(e => e.Dir == "cab" && e.Seq == 1).Bytes;
    static uint CabIdFor(string ip, int seat) => ((uint)IPAddress.Parse(ip).GetAddressBytes()[3] << 24) | 0x026400u | (uint)(0x40 + seat);

    static byte[] Ulg9(string cab, int seat)
    {
        var p = (byte[])RelayEndToEndTests.Fixture().Single(e => e.Dir == "cab" && e.Seq == 6).Bytes.Clone();
        var index = (uint)(seat - 1);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(24), CabIdFor(cab, seat));
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(28), index);
        IPAddress.Parse(cab).GetAddressBytes().CopyTo(p, 32);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(48), (uint)(48000 + seat));
        return p;
    }

    static async Task<SimCab> Cab(RelayNode relay, string relayIp, string cabIp, int seat)
    {
        var c = new SimCab(new IPEndPoint(IPAddress.Parse(relayIp), relay.SessionPort), new IPEndPoint(IPAddress.Parse(cabIp), 48000 + seat));
        await c.ConnectAsync();
        await c.SendAsync(0, Hello);
        Assert.Single(await c.WaitFor(1));
        return c;
    }

    static async Task<(IPAddress Ip, uint Port)> InfoAbout(SimCab c, uint index)
    {
        for (var i = 0; i < 300; i++)
        {
            foreach (var (_, m) in await c.WaitFor(0, 0))
                if (RelayEndToEndTests.Id(m) == (3, 0) && m.Payload.Length >= 56 && BinaryPrimitives.ReadUInt32LittleEndian(m.Payload.AsSpan(28)) == index)
                    return (new IPAddress(m.Payload.AsSpan(36, 4)), BinaryPrimitives.ReadUInt32LittleEndian(m.Payload.AsSpan(52)));
            await Task.Delay(10);
        }
        throw new Xunit.Sdk.XunitException($"no ULG 3 about terminal {index}");
    }

    static async Task<byte[]?> ClockAbout(SimCab c, uint id, int ms = 3000, Func<byte[], bool>? also = null)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            foreach (var (_, m) in await c.WaitFor(0, 0))
                if (m.Kind == 4 && m.Payload.Length is 120 or 128 && BinaryPrimitives.ReadUInt32LittleEndian(m.Payload.AsSpan(20)) == id && (also is null || also(m.Payload))) return m.Payload;
            await Task.Delay(10);
        }
        return null;
    }

    static byte[] OwnClockList(uint id)
    {
        var p = new byte[128];
        BinaryPrimitives.WriteUInt64LittleEndian(p, 0x1234_5600 | 2);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(8), id);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(20), id);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(24), uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(28), uint.MaxValue);
        for (var o = 40; o + 8 <= 128; o += 8) { BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(o), (uint)(o / 8)); BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(o + 4), 0x100u | (uint)o); }
        return p;
    }

    static byte[] Probe(uint target)
    {
        var p = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(12), target);
        p[16] = 0xab; p[23] = 0xcd;
        return p;
    }

    [Fact]
    public async Task TwoHomes_EachCabSeesTheOtherAtItsStandInAddress_AndCanProbeItsClock()
    {
        var netA = NextIp();
        var netB = NextIp();
        await using var r = Start();
        var ra = await Relay(r, 1, Store, "pair-" + Store, netA + "2");
        var rb = await Relay(r, 2, Store, "pair-" + Store, netB + "2");
        // The same LAN last byte at both homes (both 21 is common: .21 at home A, .21 at home B) with different seats.
        await using var a = await Cab(ra, netA + "2", netA + "21", 1);
        await using var b = await Cab(rb, netB + "2", netB + "21", 2);
        Assert.True(await Until(() => r.Hub.CabsOn("pair-" + Store) == 2), r.All());
        await RelayEndToEndTests.RegisterAsync(a, Ulg9(netA + "21", 1));
        await RelayEndToEndTests.RegisterAsync(b, Ulg9(netB + "21", 2));

        Assert.Equal((IPAddress.Parse("198.18.2.21"), 48002u), await InfoAbout(a, 1));
        Assert.Equal((IPAddress.Parse("198.18.1.21"), 48001u), await InfoAbout(b, 0));

        // Cab A's own clock list reaches home B, and B's probe for A is answered (team select lists A).
        var idA = CabIdFor(netA + "21", 1);
        await a.SendAsync(4, OwnClockList(idA));
        var relayed = await ClockAbout(b, idA, also: p => p[24] == 0xff);
        Assert.NotNull(relayed);
        Assert.Contains(idA, rb.RemoteClockIds);
        await b.SendAsync(4, Probe(idA));
        var reply = await ClockAbout(b, idA, also: p => p[24] == 0xab);
        Assert.NotNull(reply);
        Assert.Equal(0xab, reply![24]);
    }
}

public class PartnerStorePassFormatTests
{
    [Fact]
    public void PlainPass_HasNoStoreField_SameAsTheServersPasses()
    {
        using var issuer = CardSignin.NewKey();
        var id = CardSignin.PassId(CardSignin.PublicKey(CardSignin.CardKey(new byte[32])));
        var plain = CardSignin.IssuePass(issuer, "la", id, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));
        Assert.DoesNotContain("store", System.Text.Encoding.UTF8.GetString(CardSignin.FromB64(plain.Split('.')[0])!));
    }
}
