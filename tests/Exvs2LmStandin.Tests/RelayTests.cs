using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Exvs2LmStandin.Relay;
using Exvs2LmStandin.Session;
using Xunit;

namespace Exvs2LmStandin.Tests;

public class TunnelMessageTests
{
    [Fact]
    public void AllTypes_RoundTrip()
    {
        var msgs = new[]
        {
            TunnelMessage.RelayInfo(IPAddress.Parse("192.168.1.50"), 16),
            TunnelMessage.CabUp(7, IPAddress.Parse("192.168.1.51"), 48004),
            TunnelMessage.CabDown(7),
            TunnelMessage.App(7, 2, new byte[] { 1, 2, 3 }),
            TunnelMessage.App(9, 0, Array.Empty<byte>()),
            TunnelMessage.Ping(123456789),
            TunnelMessage.Pong(-5),
        };
        foreach (var m in msgs)
        {
            Assert.True(TunnelMessage.TryDecode(m.Encode(), out var back));
            Assert.Equal(m.Type, back.Type);
            Assert.Equal(m.Key, back.Key);
            Assert.Equal(m.Address, back.Address);
            Assert.Equal(m.Port, back.Port);
            Assert.Equal(m.Kind, back.Kind);
            Assert.Equal(m.Time, back.Time);
            Assert.Equal(m.Payload ?? Array.Empty<byte>(), back.Payload ?? Array.Empty<byte>());
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("0400")]
    [InlineData("04070002ffffffff")]         // negative length
    [InlineData("040700020500000001")]       // length says 5, has 1
    [InlineData("63000000")]                 // unknown type
    [InlineData("0207000102030400")]         // cab up too short
    public void Malformed_IsRejected(string hex)
        => Assert.False(TunnelMessage.TryDecode(Convert.FromHexString(hex), out _));
}

public class TunnelCryptoTests
{
    private static readonly byte[] Token = TunnelCrypto.TokenBytes("test-token-0123456789abcdef");

    [Fact]
    public void NewToken_IsLongAndRandom()
    {
        var a = TunnelCrypto.NewToken(); var b = TunnelCrypto.NewToken();
        Assert.True(a.Length >= 40);
        Assert.NotEqual(a, b);
        Assert.DoesNotContain('=', a);
    }

    [Fact]
    public void ShortToken_IsRefused() => Assert.Throws<ArgumentException>(() => TunnelCrypto.TokenBytes("short"));

    [Fact]
    public void Cipher_DetectsTamperReplayAndReorder()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var tx = new FrameCipher(key);
        using var rx = new FrameCipher(key);
        var f1 = tx.Seal(new byte[] { 1, 2, 3 });
        var f2 = tx.Seal(new byte[] { 4 });
        var f3 = tx.Seal(new byte[] { 5 });
        Assert.Equal(new byte[] { 1, 2, 3 }, rx.Open(f1));
        Assert.ThrowsAny<CryptographicException>(() => rx.Open(f1));          // replay
        Assert.ThrowsAny<CryptographicException>(() => rx.Open(f3));          // skipped one
        var bad = (byte[])f2.Clone(); bad[9] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => rx.Open(bad));         // modified
        Assert.Equal(new byte[] { 4 }, rx.Open(f2));
        Assert.DoesNotContain((byte)5, f3.AsSpan(8, 1).ToArray());            // payload is encrypted
    }

    [Fact]
    public void Proofs_DependOnRoleNoncesAndId()
    {
        var cn = new byte[32]; var sn = new byte[32]; sn[0] = 1;
        var c = TunnelCrypto.Proof(Token, 'c', cn, sn, "shop");
        Assert.NotEqual(c, TunnelCrypto.Proof(Token, 's', cn, sn, "shop"));
        Assert.NotEqual(c, TunnelCrypto.Proof(Token, 'c', sn, cn, "shop"));
        Assert.NotEqual(c, TunnelCrypto.Proof(Token, 'c', cn, sn, "shop2"));
        var (a, b) = TunnelCrypto.DeriveKeys(Token, cn, sn, "shop");
        Assert.NotEqual(a, b);
    }

    private static async Task<(Task<TunnelConnection> Server, Task<TunnelConnection> Client, TcpListener L)> Pair(Func<string, byte[]?> tokenFor, byte[] clientToken, string id = "shop")
    {
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
        var server = Task.Run(async () =>
        {
            var t = await l.AcceptTcpClientAsync();
            try { return await TunnelConnection.AcceptAsServerAsync(t.GetStream(), tokenFor, CancellationToken.None); }
            catch { t.Dispose(); throw; } // like the hub: close on failure
        });
        var tc = new TcpClient(); await tc.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)l.LocalEndpoint).Port);
        var client = TunnelConnection.ConnectAsClientAsync(tc.GetStream(), id, clientToken, new CancellationTokenSource(5000).Token);
        return (server, client, l);
    }

    [Fact]
    public async Task Handshake_GoodToken_CarriesMessagesBothWays()
    {
        var (st, ct, l) = await Pair(_ => Token, Token);
        await using var s = await st; await using var c = await ct; l.Stop();
        Assert.Equal("shop", s.RelayId);
        await c.SendAsync(TunnelMessage.App(3, 2, new byte[] { 9, 9 }), default);
        var got = await s.ReceiveAsync(default);
        Assert.Equal(new byte[] { 9, 9 }, got!.Payload);
        await s.SendAsync(TunnelMessage.Pong(42), default);
        Assert.Equal(42, (await c.ReceiveAsync(default))!.Time);
    }

    [Fact]
    public async Task Handshake_WrongToken_FailsBothSides()
    {
        var (st, ct, l) = await Pair(_ => Token, TunnelCrypto.TokenBytes("another-token-0123456789"));
        await Assert.ThrowsAsync<TunnelAuthException>(() => st);
        await Assert.ThrowsAnyAsync<Exception>(() => ct);
        l.Stop();
    }

    [Fact]
    public async Task Handshake_UnknownRelayId_Fails()
    {
        var (st, ct, l) = await Pair(id => id == "known" ? Token : null, Token, "stranger");
        var ex = await Assert.ThrowsAsync<TunnelAuthException>(() => st);
        Assert.Contains("stranger", ex.Message);
        await Assert.ThrowsAnyAsync<Exception>(() => ct);
        l.Stop();
    }

    [Fact]
    public async Task Server_RejectsGarbage()
    {
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
        var server = Task.Run(async () => { var t = await l.AcceptTcpClientAsync(); return await TunnelConnection.AcceptAsServerAsync(t.GetStream(), _ => Token, CancellationToken.None); });
        using var tc = new TcpClient(); await tc.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)l.LocalEndpoint).Port);
        await tc.GetStream().WriteAsync(new byte[] { 8, 0, 0, 0, (byte)'G', (byte)'E', (byte)'T', (byte)' ', 1, 2, 3, 4 });
        await Assert.ThrowsAsync<TunnelAuthException>(() => server);
        l.Stop();
    }
}

public class CabLinkTests
{
    private static readonly IPEndPoint Cab = new(IPAddress.Parse("192.168.1.69"), 48004);

    private static CabLink Up()
    {
        var l = new CabLink(Cab);
        l.OnDatagram(LinkFrames.EncodeConnect(), 0);
        Assert.True(l.OnDatagram(LinkFrames.EncodeTick(0, 1, null), 1).Established);
        return l;
    }

    [Fact]
    public void Connect_RepliesWithAcceptCarryingCabAddress_Tail1()
    {
        var l = new CabLink(Cab);
        var r = l.OnDatagram(LinkFrames.EncodeConnect(), 0);
        Assert.NotNull(r.Reply);
        var recs = SessionFraming.Decode(r.Reply);
        var accept = recs.Single(x => x.Kind == SessionRecordKind.Accept).Raw;
        Assert.Equal(new byte[] { 192, 168, 1, 69 }, accept[12..16]);
        Assert.Equal(48004, BinaryPrimitives.ReadUInt16LittleEndian(accept.AsSpan(28)));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(accept.AsSpan(32)));
        Assert.False(l.IsEstablished);
    }

    [Fact]
    public void Messages_DeliveredOnceInOrder_AckIsContiguous()
    {
        var l = Up();
        var m2 = SessionFraming.EncodeMessage(2, 1, new byte[] { 2 });
        var m1 = SessionFraming.EncodeMessage(1, 1, new byte[] { 1 }, kind: 0);
        Assert.Empty(l.OnDatagram(m2, 2).Messages);
        Assert.Equal(0u, l.HighestContiguous);
        var got = l.OnDatagram(m1, 3).Messages;
        Assert.Equal(new uint[] { 1, 2 }, got.Select(m => m.Sequence));
        Assert.Equal((byte)0, got[0].Kind);
        Assert.Equal(2u, l.HighestContiguous);
        Assert.Empty(l.OnDatagram(LinkFrames.Concat(m1, m2), 4).Messages); // retransmits
    }

    [Fact]
    public void Fragments_Reassembled()
    {
        var l = Up();
        var payload = Enumerable.Range(0, 1300).Select(i => (byte)i).ToArray();
        var parts = SessionFraming.EncodeFragments(1, 1, payload);
        Assert.Empty(l.OnDatagram(parts[2], 2).Messages);
        Assert.Empty(l.OnDatagram(parts[0], 3).Messages);
        var got = Assert.Single(l.OnDatagram(parts[1], 4).Messages);
        Assert.Equal(payload, got.Payload);
        Assert.Empty(l.OnDatagram(parts[1], 5).Messages);
    }

    [Fact]
    public void Enqueue_ResendsUntilAcked_TickCarriesAckAndPong()
    {
        var l = Up();
        l.OnDatagram(SessionFraming.EncodeMessage(1, 1, new byte[] { 7 }), 2);
        l.OnDatagram(LinkFrames.EncodeTick(0, 55, null), 3);
        var sent = l.Enqueue(2, new byte[40], 10);
        Assert.Single(sent);
        var tick = l.Tick(20);
        var recs = SessionFraming.Decode(Assert.Single(tick));
        Assert.Equal(1u, recs.First(r => r.Kind == SessionRecordKind.Ack).Sequence);
        Assert.Contains(55u, recs.Where(r => r.Kind == SessionRecordKind.Ping && r.Raw[16] == 0).Select(r => r.Sequence));
        Assert.DoesNotContain(recs, r => r.Raw[0] == SessionFraming.MessageTag);       // not due yet
        Assert.Contains(SessionFraming.Decode(l.Tick(300)[0]), r => r.Raw[0] == SessionFraming.MessageTag); // resent
        l.OnDatagram(SessionFraming.EncodeAck(1, 1), 301);
        Assert.Equal(0, l.UnackedCount);
        Assert.Single(l.Tick(700));
    }

    [Fact]
    public void Enqueue_Large_GoesAsFragments_ResentSeparately()
    {
        var l = Up();
        Assert.Equal(8, l.Enqueue(2, new byte[3688], 0).Count);
        Assert.Equal(8, l.Tick(1000).Count); // 7 full fragments on their own + the tick frame (last 104 B fragment packed in front)
    }

    [Fact]
    public void ConnectWhileEstablished_ResetsSession()
    {
        var l = Up();
        l.OnDatagram(SessionFraming.EncodeMessage(1, 1, new byte[] { 1 }), 2);
        l.Enqueue(2, new byte[8], 2);
        var r = l.OnDatagram(LinkFrames.EncodeConnect(), 3);
        Assert.True(r.Reset);
        Assert.NotNull(r.Reply);
        Assert.Equal(0u, l.HighestContiguous);
        Assert.Equal(0, l.UnackedCount);
        Assert.Single(l.OnDatagram(SessionFraming.EncodeMessage(1, 1, new byte[] { 1 }), 4).Messages); // seq 1 is new again
    }
}

public class DelayLineTests
{
    [Fact]
    public async Task KeepsOrder_AndDelays()
    {
        var got = new List<int>();
        var sw = Stopwatch.StartNew();
        long first = -1;
        await using (var d = new DelayLine(60, 40))
        {
            for (var i = 0; i < 20; i++) { var n = i; d.Post(() => { lock (got) { if (first < 0) first = sw.ElapsedMilliseconds; got.Add(n); } return Task.CompletedTask; }); }
            await Task.Delay(400);
        }
        Assert.Equal(Enumerable.Range(0, 20), got);
        Assert.True(first >= 55, $"first ran after {first} ms");
    }
}

/// <summary>Relay + hub on loopback with a simulated cab replaying the cab side of the real-LM fresh boot.</summary>
public partial class RelayEndToEndTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const string TokenText = "e2e-test-token-0123456789";
    private static readonly IPAddress RelayLan = IPAddress.Parse("127.0.0.2"); // what the cabs see as the LM
    internal sealed record Ev(string Dir, int Seq, int Kind, byte[] Bytes);

    internal static List<Ev> Fixture()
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
        return doc.RootElement.GetProperty("events").EnumerateArray()
            .Select(e => new Ev(e.GetProperty("dir").GetString()!, e.GetProperty("seq").GetInt32(), e.GetProperty("kind").GetInt32(), Convert.FromHexString(e.GetProperty("hex").GetString()!)))
            .ToList();
    }

    /// <summary>A cab: connects, keeps the 60 Hz link up, sends reliable messages, collects the LM's.</summary>
    internal sealed class SimCab : IAsyncDisposable
    {
        private readonly UdpClient _udp;
        private readonly IPEndPoint _lm;
        private CabLink _rx;  // reuses the link engine as the cab's receiver (dedup, reassembly, ack state)
        private readonly CancellationTokenSource _cts = new();
        private readonly List<(long At, CabMessage M)> _got = new();
        private readonly Stopwatch _sw = Stopwatch.StartNew();
        private uint _seq;
        private uint _ctr;
        private Task? _rxLoop, _txLoop;
        public byte[]? Accept;

        public SimCab(IPEndPoint lm, IPEndPoint? local = null)
        {
            _lm = lm; _rx = new CabLink(lm);
            _udp = new UdpClient(AddressFamily.InterNetwork);
            _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, false);
            _udp.Client.Bind(local ?? new IPEndPoint(IPAddress.Loopback, 0));
        }
        public long Now => _sw.ElapsedMilliseconds;

        public async Task ConnectAsync(bool expectAccept = true, int timeoutMs = 3000)
        {
            _rxLoop = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    UdpReceiveResult r;
                    try { r = await _udp.ReceiveAsync(_cts.Token); } catch { return; }
                    var recs = SessionFraming.Decode(r.Buffer);
                    var acc = recs.FirstOrDefault(x => x.Kind == SessionRecordKind.Accept);
                    lock (_got)
                    {
                        if (acc is not null) { Accept ??= acc.Raw; Accepts++; }
                        foreach (var m in _rx.OnDatagram(r.Buffer, Now).Messages) _got.Add((Now, m));
                    }
                }
            });
            var deadline = Now + timeoutMs;
            while (Accept is null && Now < deadline) { await _udp.SendAsync(LinkFrames.EncodeConnect(), _lm); await Task.Delay(16); }
            if (!expectAccept) { Assert.Null(Accept); return; }
            Assert.NotNull(Accept);
            _txLoop = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    uint ack; lock (_got) ack = _rx.HighestContiguous;
                    try { await _udp.SendAsync(LinkFrames.EncodeTick(ack, ++_ctr, null), _lm); } catch { return; }
                    try { await Task.Delay(16, _cts.Token); } catch { return; }
                }
            });
        }

        public int Accepts;

        /// <summary>A real link reset (what the cab does after test-menu Exit &amp; Save): connect again on the same
        /// port, wait for the new accept, start the new link's sequence numbers again.</summary>
        public async Task ResetLinkAsync(int timeoutMs = 3000)
        {
            int had; lock (_got) { had = Accepts; _rx = new CabLink(_lm); _got.Clear(); }
            _seq = 0;
            var deadline = Now + timeoutMs;
            while (Now < deadline) { lock (_got) if (Accepts > had) break; await _udp.SendAsync(LinkFrames.EncodeConnect(), _lm); await Task.Delay(16); }
            lock (_got) Assert.True(Accepts > had, "no accept after the link reset");
        }

        public async Task SendAsync(byte kind, byte[] payload)
        {
            foreach (var p in SessionFraming.EncodeReliable(++_seq, 1, payload, kind)) await _udp.SendAsync(p, _lm);
        }

        public async Task<List<(long At, CabMessage M)>> WaitFor(int count, int timeoutMs = 5000)
        {
            var end = Now + timeoutMs;
            while (Now < end)
            {
                lock (_got) if (_got.Count >= count) return _got.ToList();
                await Task.Delay(5);
            }
            lock (_got) return _got.ToList();
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _udp.Dispose();
            foreach (var t in new[] { _rxLoop, _txLoop }) if (t is not null) { try { await t; } catch { } }
        }
    }

    /// <summary>Sends the cab's ULG 9 (the fixture's unless given) and waits for the terminal table. Like the real LM,
    /// the stand-in ignores status and card messages from a cab that never registered. Returns the message count after.</summary>
    internal static async Task<int> RegisterAsync(SimCab c, byte[]? ulg9 = null)
    {
        var had = (await c.WaitFor(0, 0)).Count;
        await c.SendAsync(2, ulg9 ?? Fixture().Single(e => e.Dir == "cab" && e.Seq == 6).Bytes);
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 5000)
        {
            if ((await c.WaitFor(0, 0)).Skip(had).Any(g => Id(g.M) == (9, 1))) { await Task.Delay(150); return (await c.WaitFor(0, 0)).Count; }
            await Task.Delay(10);
        }
        Assert.Fail("ULG 9 not answered");
        return 0;
    }

    internal static (int Id, int Flag) Id(CabMessage m) =>
        m.Payload.Length >= 8 ? (BinaryPrimitives.ReadUInt16LittleEndian(m.Payload.AsSpan(4)), BinaryPrimitives.ReadUInt16LittleEndian(m.Payload.AsSpan(6))) : (-1, -1);

    private static async Task<(HubServer Hub, RelayNode Relay, List<string> Log)> Start(int injectRtt, string? relayToken = null, bool fallback = true, int? hubPort = null, bool peerSync = true)
    {
        var lmSet = peerSync ? null : new Exvs2LmStandin.Lm.LmBootSettings { PeerSync = false };
        var log = new List<string>();
        void L(string s) { lock (log) log.Add(s); }
        var token = TunnelCrypto.TokenBytes(TokenText);
        var hub = new HubServer(new HubOptions { Listen = new IPEndPoint(IPAddress.Loopback, 0), TokenFor = id => id == "test-shop" ? token : null, Info = L, Debug = L,
            Catalog = lmSet is null ? LmCatalog.Single() : new LmCatalog(new[] { new LmDefinition { Id = "main", Name = "Main", LmSettings = lmSet } }) });
        hub.Start();
        var relay = new RelayNode(new RelayOptions
        {
            LanIp = RelayLan, HubHost = "127.0.0.1", HubPort = hubPort ?? hub.Port, RelayId = "test-shop",
            Token = TunnelCrypto.TokenBytes(relayToken ?? TokenText), SessionPort = 0, Discovery = false,
            InjectRttMs = injectRtt, LocalFallback = fallback, LmSettings = lmSet, Info = L, Warn = L, Debug = L,
        });
        relay.Start();
        if (hubPort is null && relayToken is null)
        {
            var sw = Stopwatch.StartNew();
            while (!relay.HubConnected && sw.ElapsedMilliseconds < 5000) await Task.Delay(10);
            Assert.True(relay.HubConnected, string.Join("\n", log));
        }
        return (hub, relay, log);
    }

    private static byte[] PatchLmId(byte[] p, uint fixtureLmId, uint relayLmId)
    {
        var r = (byte[])p.Clone();
        if (r.Length >= 16 && BinaryPrimitives.ReadUInt32LittleEndian(r.AsSpan(12)) == fixtureLmId) BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(12), relayLmId);
        return r;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(120)]
    [InlineData(250)]
    public async Task FreshBoot_ThroughRelayAndHub_MatchesRealLmSequence(int rtt)
    {
        var ev = Fixture();
        Ev Cab(int s) => ev.Single(e => e.Dir == "cab" && e.Seq == s);
        var (hub, relay, log) = await Start(rtt, peerSync: false); // the captured sequence is the one-cab template (mesh off)
        await using var _h = hub; await using var _r = relay;
        await using var cab = new SimCab(new IPEndPoint(RelayLan, relay.SessionPort));
        await cab.ConnectAsync();

        // The accept tells the cab its own address as the relay saw it (LAN), with the LM tail 1.
        Assert.Equal(new byte[] { 127, 0, 0, 1 }, cab.Accept![12..16]);

        var relayLmId = 0x00026440u | (2u << 24); // LM id from the relay's LAN IP 127.0.0.2
        const uint fixtureLmId = 0xF5026440u;

        var t0 = cab.Now;
        await cab.SendAsync(0, Cab(1).Bytes);                             // ctl 2 hello
        var got = await cab.WaitFor(1);
        var helloMs = got[0].At - t0;
        Assert.Equal((2, 1), Id(got[0].M));

        await cab.SendAsync(0, Cab(2).Bytes);                             // ctl 13
        got = await cab.WaitFor(4);
        foreach (var s in new[] { 3, 4, 5, 6, 7, 8 }) await cab.SendAsync((byte)Cab(s).Kind, Cab(s).Bytes); // ULG 10 16 17 9 + ctl 0 answers
        got = await cab.WaitFor(9);
        Assert.Equal(new[] { (2, 1), (0, 0), (0, 0), (13, 1), (10, 1), (16, 1), (17, 1), (3, 0), (9, 1) }, got.Select(g => Id(g.M)));
        Assert.Equal(3688, got[8].M.Payload.Length);                       // terminal table came through as fragments
        Assert.Equal(relayLmId, BinaryPrimitives.ReadUInt32LittleEndian(got[2].M.Payload.AsSpan(24))); // LM id is the relay's

        var t1 = cab.Now;
        await cab.SendAsync(4, PatchLmId(Cab(9).Bytes, fixtureLmId, relayLmId));   // clock sync, answered by the relay
        await cab.SendAsync(4, PatchLmId(Cab(10).Bytes, fixtureLmId, relayLmId));
        got = await cab.WaitFor(11);
        var clockMs = got[10].At - t1;
        Assert.Equal(4, got[9].M.Kind);
        Assert.Equal(new[] { 40, 128 }, got.Skip(9).Select(g => g.M.Payload.Length).OrderBy(x => x));

        await cab.SendAsync(2, Cab(11).Bytes);                              // 31 app-ack: no reply
        await cab.SendAsync(4, Cab(12).Bytes);                              // cab's clock list: no reply
        await cab.SendAsync(2, Cab(13).Bytes);                              // ULG 22
        got = await cab.WaitFor(12);
        var sw22 = got[11].M.Payload;
        Assert.Equal((22, 1), Id(got[11].M));
        Assert.Equal(RelayLan.GetAddressBytes(), sw22[16..20]);            // LM address in the reply is the relay's LAN IP

        await cab.SendAsync(2, Cab(15).Bytes);                              // ULG 8 state
        got = await cab.WaitFor(14);
        Assert.Contains((4, 0), got.Skip(12).Select(g => Id(g.M)));

        // Card insert (synthetic, no real card data): id 5 + id 11 flag 1.
        var card = new byte[80];
        BinaryPrimitives.WriteUInt32LittleEndian(card, 80); BinaryPrimitives.WriteUInt16LittleEndian(card.AsSpan(4), 11);
        "TESTCARD00000000000000000000000"u8.ToArray().CopyTo(card, 28);
        var t2 = cab.Now;
        await cab.SendAsync(2, card);
        got = await cab.WaitFor(16);
        var cardIds = got.Skip(14).Select(g => Id(g.M)).ToList();
        Assert.Contains((5, 0), cardIds); Assert.Contains((11, 1), cardIds);
        var cardMs = got.Skip(14).Max(g => g.At) - t2;

        Assert.Equal(1, hub.CabCount);
        Assert.Equal(14, relay.HubAnswers); // 1 + 3 + 5 + 1 + 2 + 2 replies came from the hub
        Assert.Equal(0, relay.LocalAnswers);
        output.WriteLine($"injected RTT {rtt} ms: hello reply {helloMs} ms, clock reply {clockMs} ms, card reply {cardMs} ms");
        if (rtt > 0)
        {
            Assert.True(helloMs >= rtt - 10, $"hello reply after {helloMs} ms");
            Assert.True(cardMs >= rtt - 10, $"card reply after {cardMs} ms");
            Assert.True(clockMs < rtt / 2, $"clock reply after {clockMs} ms (should be local)");
        }
    }

    [Fact]
    public async Task TwoCabs_SameRelay_GetEachOthersState()
    {
        var ev = Fixture();
        var (hub, relay, _) = await Start(0);
        await using var _h = hub; await using var _r = relay;
        await using var a = new SimCab(new IPEndPoint(RelayLan, relay.SessionPort));
        await using var b = new SimCab(new IPEndPoint(RelayLan, relay.SessionPort));
        await a.ConnectAsync(); await b.ConnectAsync();
        await a.SendAsync(0, ev.Single(e => e.Dir == "cab" && e.Seq == 1).Bytes);
        await b.SendAsync(0, ev.Single(e => e.Dir == "cab" && e.Seq == 1).Bytes);
        await a.WaitFor(1); await b.WaitFor(1);
        Assert.Equal(2, hub.CabCount);
        await RegisterAsync(a); await RegisterAsync(b, MultiLmEndToEndTests.Ulg9(1, IPAddress.Parse("10.9.9.2"))); // another terminal No.
        await Task.Delay(150);
        var before = (await b.WaitFor(0, 0)).Count;
        await a.SendAsync(2, ev.Single(e => e.Dir == "cab" && e.Seq == 15).Bytes); // a's state
        var gotB = await b.WaitFor(before + 1);
        Assert.Equal((4, 0), Id(gotB[before].M));                               // relayed to b by the hub
    }

    private static RelayNode LocalOnly(List<string> log, bool peerSync = true) => new(new RelayOptions
    {
        LanIp = RelayLan, HubHost = "", RelayId = "local-test", SessionPort = 0, Discovery = false,
        LmSettings = peerSync ? null : new Exvs2LmStandin.Lm.LmBootSettings { PeerSync = false },
        Info = s => { lock (log) log.Add(s); }, Warn = s => { lock (log) log.Add(s); }, Debug = _ => { },
    });

    /// <summary>[2026-11-24] Built-in LM in Local mode (no hub): like the real LM, it relays a cab's state (id 4) and
    /// entry card (id 5) to the other cabs. Before, only the hub did, so local cabs never heard each other.</summary>
    [Fact]
    public async Task TwoCabs_LocalOnly_GetEachOthersStateAndCard()
    {
        var ev = Fixture();
        var log = new List<string>();
        await using var relay = LocalOnly(log, peerSync: false);
        relay.Start();
        await using var a = new SimCab(new IPEndPoint(RelayLan, relay.SessionPort));
        await using var b = new SimCab(new IPEndPoint(RelayLan, relay.SessionPort));
        await a.ConnectAsync(); await b.ConnectAsync();
        await a.SendAsync(0, ev.Single(e => e.Dir == "cab" && e.Seq == 1).Bytes);
        await b.SendAsync(0, ev.Single(e => e.Dir == "cab" && e.Seq == 1).Bytes);
        await a.WaitFor(1); await b.WaitFor(1);
        await RegisterAsync(a); await RegisterAsync(b, MultiLmEndToEndTests.Ulg9(1, IPAddress.Parse("10.9.9.2"))); // another terminal No.
        await Task.Delay(150);
        var before = (await b.WaitFor(0, 0)).Count;
        var relaysBefore = relay.LocalRelays;                                         // each one's registration (id 3) went to the other
        Assert.False(relay.HubConnected);

        await a.SendAsync(2, ev.Single(e => e.Dir == "cab" && e.Seq == 15).Bytes); // a's state (id 8)
        var gotB = await b.WaitFor(before + 1);
        Assert.Equal((4, 0), Id(gotB[before].M));                                   // relayed to b locally

        var card = new byte[80];                                                      // synthetic card insert
        BinaryPrimitives.WriteUInt32LittleEndian(card, 80); BinaryPrimitives.WriteUInt16LittleEndian(card.AsSpan(4), 11);
        "TESTCARD00000000000000000000000"u8.ToArray().CopyTo(card, 28);
        await a.SendAsync(2, card);
        gotB = await b.WaitFor(before + 2);
        Assert.Equal((5, 0), Id(gotB[before + 1].M));
        Assert.DoesNotContain(gotB.Skip(before), g => Id(g.M) == (11, 1));          // a's own reply stays with a
        Assert.Equal(relaysBefore + 2, relay.LocalRelays);
    }

    [Fact]
    public async Task OneCab_LocalOnly_RelaysNothing()
    {
        var ev = Fixture();
        var log = new List<string>();
        await using var relay = LocalOnly(log);
        relay.Start();
        await using var a = new SimCab(new IPEndPoint(RelayLan, relay.SessionPort));
        await a.ConnectAsync();
        await a.SendAsync(0, ev.Single(e => e.Dir == "cab" && e.Seq == 1).Bytes);
        await a.WaitFor(1);
        var n = await RegisterAsync(a);
        await a.SendAsync(2, ev.Single(e => e.Dir == "cab" && e.Seq == 15).Bytes);
        var got = await a.WaitFor(n + 2);
        Assert.Equal(new[] { (4, 0), (31, 1) }, got.Skip(n).Take(2).Select(g => Id(g.M)));  // reply + ack, no echo of its own relay
        await Task.Delay(200);
        Assert.Equal(n + 2, (await a.WaitFor(99, 50)).Count);
        Assert.Equal(0, relay.LocalRelays);
    }

    /// <summary>[2026-11-24] EXV-22: the traffic journal lists what each cab asks the built-in LM, flags what it can't
    /// answer, and never writes message bytes (no card ids or names).</summary>
    [Fact]
    public async Task LocalOnly_TrafficJournal_ListsMessages_FlagsUnanswered_NoPayloadBytes()
    {
        var ev = Fixture();
        var dir = Path.Combine(Path.GetTempPath(), "standin-journal-" + Guid.NewGuid().ToString("N"));
        var log = new List<string>();
        try
        {
            await using (var relay = new RelayNode(new RelayOptions
            {
                LanIp = RelayLan, HubHost = "", RelayId = "journal-test", SessionPort = 0, Discovery = false, TrafficLogDir = dir,
                Info = s => { lock (log) log.Add(s); }, Warn = s => { lock (log) log.Add("WARN " + s); }, Debug = _ => { },
            }))
            {
                relay.Start();
                await using var a = new SimCab(new IPEndPoint(RelayLan, relay.SessionPort));
                await a.ConnectAsync();
                await a.SendAsync(0, ev.Single(e => e.Dir == "cab" && e.Seq == 1).Bytes);
                await a.WaitFor(1);
                await RegisterAsync(a);
                var state = ev.Single(e => e.Dir == "cab" && e.Seq == 15).Bytes;
                await a.SendAsync(2, state);
                await a.SendAsync(2, state);                                      // same state again: trimmed
                var card = new byte[80];
                BinaryPrimitives.WriteUInt32LittleEndian(card, 80); BinaryPrimitives.WriteUInt16LittleEndian(card.AsSpan(4), 11);
                "TESTCARD00000000000000000000000"u8.ToArray().CopyTo(card, 28);
                await a.SendAsync(2, card);
                var report = new byte[48];                                         // ULG 18: the stand-in has no answer for it
                BinaryPrimitives.WriteUInt32LittleEndian(report, 48); BinaryPrimitives.WriteUInt16LittleEndian(report.AsSpan(4), 18);
                await a.SendAsync(2, report);
                await a.SendAsync(2, report);
                var sw = Stopwatch.StartNew();
                while (relay.JournalLines < 10 && sw.ElapsedMilliseconds < 5000) await Task.Delay(10);
                await Task.Delay(200);
            }
            var file = Directory.GetFiles(dir, "lm-traffic-*.jsonl").Single();
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("TESTCARD", text);
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement).ToList();
            string Key(JsonElement e) => $"{e.GetProperty("dir").GetString()} {e.GetProperty("id").GetInt32()}/{e.GetProperty("flag").GetInt32()}";
            var keys = lines.Select(Key).ToList();
            Assert.Equal(1, keys.Count(k => k == "cab>lm 8/0"));                     // the repeated state is trimmed
            Assert.Contains("lm>cab 4/0", keys);
            Assert.Contains("cab>lm 11/0", keys);
            Assert.Contains("lm>cab 5/0", keys);
            Assert.Contains("lm>cab 11/1", keys);
            var reports = lines.Where(e => Key(e) == "cab>lm 18/0").ToList();
            Assert.Equal(2, reports.Count);
            Assert.All(reports, e => Assert.Equal("unanswered", e.GetProperty("note").GetString()));
            Assert.StartsWith("LGReportBlackList", reports[0].GetProperty("rpc").GetString());
            lock (log) Assert.Single(log, l => l.StartsWith("WARN") && l.Contains("ULG 18 LGReportBlackList"));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task HubDown_RelayAnswersLocally_SoTheCabStillBoots()
    {
        var ev = Fixture();
        var unused = new TcpListener(IPAddress.Loopback, 0); unused.Start(); var deadPort = ((IPEndPoint)unused.LocalEndpoint).Port; unused.Stop();
        var (hub, relay, log) = await Start(0, hubPort: deadPort);
        await using var _h = hub; await using var _r = relay;
        await using var cab = new SimCab(new IPEndPoint(RelayLan, relay.SessionPort));
        await cab.ConnectAsync();
        await cab.SendAsync(0, ev.Single(e => e.Dir == "cab" && e.Seq == 1).Bytes);
        var got = await cab.WaitFor(1);
        Assert.Equal((2, 1), Id(got[0].M));
        Assert.False(relay.HubConnected);
        Assert.True(relay.LocalAnswers > 0);
        lock (log) Assert.Contains(log, l => l.Contains("unavailable"));
    }

    [Fact]
    public async Task WrongToken_NeverConnects_NoLocalAnswersWhenFallbackOff()
    {
        var ev = Fixture();
        var (hub, relay, log) = await Start(0, relayToken: "wrong-token-0123456789", fallback: false);
        await using var _h = hub; await using var _r = relay;
        await using var cab = new SimCab(new IPEndPoint(RelayLan, relay.SessionPort));
        await cab.ConnectAsync();
        await cab.SendAsync(0, ev.Single(e => e.Dir == "cab" && e.Seq == 1).Bytes);
        var got = await cab.WaitFor(1, 1500);
        Assert.Empty(got);
        Assert.False(relay.HubConnected);
        Assert.Equal(0, hub.RelayCount);
        lock (log)
        {
            Assert.Contains(log, l => l.Contains("failed authentication"));
            Assert.DoesNotContain(log, l => l.Contains(TokenText) || l.Contains("wrong-token"));
        }
    }

    [Fact]
    public async Task CabReboot_HubGetsFreshCab()
    {
        var ev = Fixture();
        var (hub, relay, _) = await Start(0);
        await using var _h = hub; await using var _r = relay;
        await using var cab = new SimCab(new IPEndPoint(RelayLan, relay.SessionPort));
        await cab.ConnectAsync();
        await cab.SendAsync(0, ev.Single(e => e.Dir == "cab" && e.Seq == 1).Bytes);
        await cab.WaitFor(1);
        Assert.Equal(1, hub.CabCount);
        await using var again = new SimCab(new IPEndPoint(RelayLan, relay.SessionPort)); // new port = new cab session
        await again.ConnectAsync();
        await again.SendAsync(0, ev.Single(e => e.Dir == "cab" && e.Seq == 1).Bytes);
        Assert.Single(await again.WaitFor(1));
        Assert.Equal(2, hub.CabCount);
    }
}
