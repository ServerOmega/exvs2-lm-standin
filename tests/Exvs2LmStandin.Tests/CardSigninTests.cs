using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using Exvs2LmStandin.Relay;
using Xunit;
using SimCab = Exvs2LmStandin.Tests.RelayEndToEndTests.SimCab;

namespace Exvs2LmStandin.Tests;

/// <summary>[2026-11-20] Card sign-in: passes, the card handshake and the hub's per-card limits.</summary>
public class CardSigninTests
{
    static byte[] Owner(int n) => SHA256.HashData(BitConverter.GetBytes(n));
    static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    [Fact]
    public void CardKey_IsDeterministic_PerCard()
    {
        using var a1 = CardSignin.CardKey(Owner(1));
        using var a2 = CardSignin.CardKey(Owner(1));
        using var b = CardSignin.CardKey(Owner(2));
        var ida = CardSignin.PassId(CardSignin.PublicKey(a1));
        Assert.Equal(ida, CardSignin.PassId(CardSignin.PublicKey(a2)));
        Assert.NotEqual(ida, CardSignin.PassId(CardSignin.PublicKey(b)));
        Assert.True(CardSignin.IsPassId(ida));
        Assert.Throws<ArgumentException>(() => CardSignin.CardKey(new byte[16]));
    }

    [Fact]
    public void Pass_Verifies_AndRejectsForgedExpiredFutureAndUntrusted()
    {
        using var issuer = CardSignin.NewKey();
        using var other = CardSignin.NewKey();
        using var card = CardSignin.CardKey(Owner(1));
        var id = CardSignin.PassId(CardSignin.PublicKey(card));
        ECDsa? Trust(string iss) => iss == "srv-a" ? issuer : null;
        var pass = CardSignin.IssuePass(issuer, "srv-a", id, T0, TimeSpan.FromMinutes(15));

        Assert.Equal(id, CardSignin.VerifyPass(pass, Trust, T0.AddMinutes(1), out _)!.Card);
        // Forged: same claims signed with a key the hub doesn't trust for "srv-a".
        var forged = CardSignin.IssuePass(other, "srv-a", id, T0, TimeSpan.FromMinutes(15));
        Assert.Null(CardSignin.VerifyPass(forged, Trust, T0, out var e1)); Assert.Contains("signature", e1);
        // Tampered claims (swap in another card id) keep the old signature.
        var otherId = CardSignin.PassId(CardSignin.PublicKey(other));
        var tampered = CardSignin.IssuePass(issuer, "srv-a", otherId, T0, TimeSpan.FromMinutes(15)).Split('.')[0] + "." + pass.Split('.')[1];
        Assert.Null(CardSignin.VerifyPass(tampered, Trust, T0, out _));
        // Issuer the hub doesn't know.
        Assert.Null(CardSignin.VerifyPass(CardSignin.IssuePass(other, "hub-b", id, T0, TimeSpan.FromMinutes(15)), Trust, T0, out var e2)); Assert.Contains("trust", e2);
        // Expired, from the future, too long.
        Assert.Null(CardSignin.VerifyPass(pass, Trust, T0.AddMinutes(16), out var e3)); Assert.Contains("expired", e3);
        Assert.Null(CardSignin.VerifyPass(CardSignin.IssuePass(issuer, "srv-a", id, T0.AddHours(1), TimeSpan.FromMinutes(5)), Trust, T0, out var e4)); Assert.Contains("future", e4);
        Assert.Null(CardSignin.VerifyPass(CardSignin.IssuePass(issuer, "srv-a", id, T0, TimeSpan.FromDays(2)), Trust, T0, out _));
        Assert.Null(CardSignin.VerifyPass("junk", Trust, T0, out _));
        Assert.Null(CardSignin.VerifyPass(pass + "." + pass, Trust, T0, out _));
    }

    [Fact]
    public void PassRequest_NeedsTheCardKey_AndACloseClock()
    {
        using var card = CardSignin.CardKey(Owner(3));
        using var other = CardSignin.CardKey(Owner(4));
        var r = CardSignin.MakeRequest(card, T0);
        Assert.Equal(CardSignin.PassId(CardSignin.PublicKey(card)), CardSignin.CheckRequest(r, T0.AddSeconds(30), out _));
        Assert.Null(CardSignin.CheckRequest(r, T0.AddMinutes(5), out var e1)); Assert.Equal("clock", e1);
        // Someone else's public key with this signature: refused.
        var swapped = r with { Card = CardSignin.B64(CardSignin.PublicKey(other)) };
        Assert.Null(CardSignin.CheckRequest(swapped, T0, out var e2)); Assert.Equal("bad signature", e2);
        Assert.Null(CardSignin.CheckRequest(r with { Nonce = "short" }, T0, out _));
        Assert.Null(CardSignin.CheckRequest(null, T0, out _));
    }

    [Fact]
    public void RelayName_HasTheCardTag_AndNoHashFromTheClient()
    {
        Assert.Equal("Home-PC#abcdef", CardSignin.RelayName("Home-PC", "abcdefghijklmnopqrstuv"));
        Assert.Equal("fake#abcdef", CardSignin.RelayName("fake#zzzzzz", "abcdefghijklmnopqrstuv").Replace("fakezzzzzz", "fake"));
        Assert.Equal("card#abcdef", CardSignin.RelayName("", "abcdefghijklmnopqrstuv"));
        Assert.True(CardSignin.RelayName(new string('x', 80), "abcdefghijklmnopqrstuv").Length <= 47);
    }

    // ---- through a real hub ----

    sealed class Rig : IAsyncDisposable
    {
        public required HubServer Hub;
        public required ECDsa Issuer;
        public required ECDsa HubKey;
        public readonly List<string> Log = new();
        public string HubPin => CardSignin.Fingerprint(CardSignin.PublicKey(HubKey));
        public CardCredential Cred(int owner, ECDsa? issuer = null, string iss = "srv-a", DateTimeOffset? at = null, int? passFor = null, string? pin = null)
        {
            var card = CardSignin.CardKey(Owner(owner));
            using var forKey = CardSignin.CardKey(Owner(passFor ?? owner));
            var pass = CardSignin.IssuePass(issuer ?? Issuer, iss, CardSignin.PassId(CardSignin.PublicKey(forKey)), at ?? DateTimeOffset.UtcNow, TimeSpan.FromMinutes(10));
            return new CardCredential { CardKey = card, Pass = pass, HubKeyPin = pin ?? HubPin };
        }
        public async ValueTask DisposeAsync() => await Hub.DisposeAsync();
    }

    const string TokenText = "card-test-token-0123456789";

    static Rig Start(int maxCabsPerCard = 2, int maxPerIp = 4, int shakes = 600, IReadOnlySet<string>? banned = null, bool cardOn = true)
    {
        var issuer = CardSignin.NewKey();
        var hubKey = CardSignin.NewKey();
        List<string> log = new();
        void L(string s) { lock (log) log.Add(s); }
        var token = TunnelCrypto.TokenBytes(TokenText);
        var hub = new HubServer(new HubOptions
        {
            Listen = new IPEndPoint(IPAddress.Loopback, 0),
            TokenFor = id => token,
            Card = cardOn ? new CardSigninOptions
            {
                HubKey = hubKey, IssuerKey = iss => iss == "srv-a" ? issuer : null, MaxCabsPerCard = maxCabsPerCard, MaxCardsPerIp = maxPerIp,
                HandshakesPerIpPerMinute = shakes, BannedCards = banned ?? new HashSet<string>(),
            } : null,
            Info = L, Debug = L,
        });
        hub.Start();
        var rig = new Rig { Hub = hub, Issuer = issuer, HubKey = hubKey };
        return rig;
    }

    static Task<List<LmListing>> List(Rig r, CardCredential c, string id = "home") =>
        RelayNode.ListLmsAsync("127.0.0.1", r.Hub.Port, id, c, new CancellationTokenSource(5000).Token);

    [Fact]
    public async Task ValidCard_ListsLms_WithoutAnyToken()
    {
        await using var r = Start();
        var lms = await List(r, r.Cred(1));
        Assert.Contains(lms, l => l.Id == "main");
    }

    [Fact]
    public async Task ForgedExpiredWrongCardBanned_AreRefusedWithAReason()
    {
        using var rogue = CardSignin.NewKey();
        await using var r = Start(banned: new HashSet<string> { CardSignin.PassId(CardSignin.PublicKey(CardSignin.CardKey(Owner(9)))) });
        var e1 = await Assert.ThrowsAsync<TunnelAuthException>(() => List(r, r.Cred(1, issuer: rogue)));
        Assert.Contains("signature", e1.Message);
        var e2 = await Assert.ThrowsAsync<TunnelAuthException>(() => List(r, r.Cred(1, iss: "hub-b", issuer: rogue)));
        Assert.Contains("trust", e2.Message);
        var e3 = await Assert.ThrowsAsync<TunnelAuthException>(() => List(r, r.Cred(1, at: DateTimeOffset.UtcNow.AddMinutes(-30))));
        Assert.Contains("expired", e3.Message);
        // A pass made for card 2, presented by card 1 (or a stolen pass without card 2's key).
        var e4 = await Assert.ThrowsAsync<TunnelAuthException>(() => List(r, r.Cred(1, passFor: 2)));
        Assert.Contains("another card", e4.Message);
        var e5 = await Assert.ThrowsAsync<TunnelAuthException>(() => List(r, r.Cred(9)));
        Assert.Contains("may not use", e5.Message);
    }

    [Fact]
    public async Task WrongHubKeyPin_ClientRefuses()
    {
        await using var r = Start();
        var e = await Assert.ThrowsAsync<TunnelAuthException>(() => List(r, r.Cred(1, pin: new string('A', 43))));
        Assert.Contains("master list", e.Message);
    }

    [Fact]
    public async Task CardSigninOff_HubSaysSo_TokenStillWorks()
    {
        await using var r = Start(cardOn: false);
        await Assert.ThrowsAnyAsync<Exception>(() => List(r, r.Cred(1)));
        var lms = await RelayNode.ListLmsAsync("127.0.0.1", r.Hub.Port, "op", TunnelCrypto.TokenBytes(TokenText), new CancellationTokenSource(5000).Token);
        Assert.NotEmpty(lms);
    }

    [Fact]
    public async Task TokenPath_StillWorks_WithCardSigninOn()
    {
        await using var r = Start();
        var lms = await RelayNode.ListLmsAsync("127.0.0.1", r.Hub.Port, "op", TunnelCrypto.TokenBytes(TokenText), new CancellationTokenSource(5000).Token);
        Assert.NotEmpty(lms);
        await Assert.ThrowsAsync<TunnelAuthException>(() => RelayNode.ListLmsAsync("127.0.0.1", r.Hub.Port, "op", TunnelCrypto.TokenBytes("wrong-token-0123456789abc"), new CancellationTokenSource(5000).Token));
    }

    [Fact]
    public async Task PerAddressCardLimit_AndHandshakeRateLimit()
    {
        await using var r = Start(maxPerIp: 1);
        await using var hold = await Relay(r, 1);
        var e = await Assert.ThrowsAsync<TunnelAuthException>(() => List(r, r.Cred(2)));
        Assert.Contains("one address", e.Message);
        // the same card listing LMs while its relay runs is still one card
        Assert.Contains(await List(r, r.Cred(1)), l => l.Id == "main");

        await using var r2 = Start(shakes: 2);
        await List(r2, r2.Cred(1));
        // burst = 1 with 2/min: the next one right away is refused.
        var e2 = await Assert.ThrowsAsync<TunnelAuthException>(() => List(r2, r2.Cred(1)));
        Assert.Contains("too many", e2.Message);
    }

    static async Task<RelayNode> Relay(Rig r, int owner, string id = "home", IPAddress? lan = null)
    {
        var relay = new RelayNode(new RelayOptions
        {
            LanIp = lan ?? IPAddress.Parse("127.0.0.2"), HubHost = "127.0.0.1", HubPort = r.Hub.Port, RelayId = id,
            CardAuth = _ => Task.FromResult(r.Cred(owner)), SessionPort = 0, Discovery = false,
            Info = s => { lock (r.Log) r.Log.Add(s); }, Warn = s => { lock (r.Log) r.Log.Add("W " + s); },
        });
        relay.Start();
        var sw = Stopwatch.StartNew();
        while (!relay.HubConnected && sw.ElapsedMilliseconds < 5000) await Task.Delay(10);
        string seen; lock (r.Log) seen = string.Join("\n", r.Log);
        Assert.True(relay.HubConnected, seen);
        return relay;
    }

    [Fact]
    public async Task CardRelay_GetsASeat_NamedAfterTheCard()
    {
        await using var r = Start();
        await using var relay = await Relay(r, 1);
        using var k = CardSignin.CardKey(Owner(1));
        Assert.Equal(CardSignin.RelayName("home", CardSignin.PassId(CardSignin.PublicKey(k))), relay.HubRelayName);
        await using var cab = new SimCab(new IPEndPoint(IPAddress.Parse("127.0.0.2"), relay.SessionPort));
        await cab.ConnectAsync();
        var sw = Stopwatch.StartNew();
        while (r.Hub.CabsOn("main") < 1 && sw.ElapsedMilliseconds < 3000) await Task.Delay(10);
        Assert.Equal(1, r.Hub.CabsOn("main"));
    }

    [Fact]
    public async Task SeatLimitPerCard_SecondCabRefused_EvenFromASecondPc()
    {
        await using var r = Start(maxCabsPerCard: 1);
        await using var relay = await Relay(r, 1);
        await using var cab1 = new SimCab(new IPEndPoint(IPAddress.Parse("127.0.0.2"), relay.SessionPort), new IPEndPoint(IPAddress.Loopback, 0));
        await cab1.ConnectAsync();
        var sw = Stopwatch.StartNew();
        while (r.Hub.CabsOn("main") < 1 && sw.ElapsedMilliseconds < 3000) await Task.Delay(10);
        await using var cab2 = new SimCab(new IPEndPoint(IPAddress.Parse("127.0.0.2"), relay.SessionPort), new IPEndPoint(IPAddress.Parse("127.0.0.3"), 0));
        await cab2.ConnectAsync();
        sw.Restart();
        bool Refused() { lock (r.Log) return r.Log.Any(l => l.Contains("card sign-in limit")); }
        while (!Refused() && sw.ElapsedMilliseconds < 3000) await Task.Delay(10);
        Assert.Equal(1, r.Hub.CabsOn("main"));
        lock (r.Log) Assert.Contains(r.Log, l => l.Contains("card sign-in limit"));
    }

    [Fact]
    public async Task SameCard_SecondConnection_ReplacesTheFirst()
    {
        await using var r = Start();
        await using var a = await Relay(r, 1, "pc-a");
        Assert.Equal(1, r.Hub.CardRelayCount);
        await using var b = await Relay(r, 1, "pc-b");
        var sw = Stopwatch.StartNew();
        while (r.Hub.CardRelayCount != 1 && sw.ElapsedMilliseconds < 3000) await Task.Delay(10);
        Assert.Equal(1, r.Hub.CardRelayCount);
        await using var c = await Relay(r, 2, "pc-c");
        Assert.Equal(2, r.Hub.CardRelayCount);
    }

    [Fact]
    public async Task ListingWithTheSameCard_DoesNotKickTheRunningRelay()
    {
        await using var r = Start();
        await using var relay = await Relay(r, 1);
        await using var cab = new SimCab(new IPEndPoint(IPAddress.Parse("127.0.0.2"), relay.SessionPort), new IPEndPoint(IPAddress.Loopback, 0));
        await cab.ConnectAsync();
        var sw = Stopwatch.StartNew();
        while (r.Hub.CabsOn("main") < 1 && sw.ElapsedMilliseconds < 3000) await Task.Delay(10);
        for (int i = 0; i < 3; i++) Assert.Contains(await List(r, r.Cred(1)), l => l.Id == "main");
        await Task.Delay(200);
        Assert.True(relay.HubConnected);
        Assert.Equal(1, r.Hub.CabsOn("main"));
        Assert.Equal(1, r.Hub.CardRelayCount);
    }
}
