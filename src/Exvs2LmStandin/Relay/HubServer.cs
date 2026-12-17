using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Exvs2LmStandin.Lm;

namespace Exvs2LmStandin.Relay;

public sealed class HubOptions
{
    public IPEndPoint Listen { get; init; } = new(IPAddress.Any, RelayDefaults.HubPort);
    /// <summary>Token for a relay id, or null to refuse it. Never logged.</summary>
    public required Func<string, byte[]?> TokenFor { get; init; }
    /// <summary>LM ids this relay id may join, or null for any. Checked on LIST and JOIN.</summary>
    public Func<string, IReadOnlySet<string>?> AllowedLmsFor { get; init; } = _ => null;
    /// <summary>The named LMs this hub hosts. Default: one public LM "main".</summary>
    public LmCatalog Catalog { get; init; } = LmCatalog.Single();
    public int MaxRelays { get; init; } = 64;
    public int MaxCabsPerRelay { get; init; } = 16;
    /// <summary>[2026-11-24 security audit H2] Was 10 s. A real handshake is two round trips plus a signature check.</summary>
    public int AuthTimeoutMs { get; init; } = 5_000;
    /// <summary>[2026-11-24 security audit H2] Handshakes in progress at once (all addresses). Extra connections are closed
    /// before anything is read from them.</summary>
    public int MaxPendingHandshakes { get; init; } = 128;
    /// <summary>[2026-11-24 security audit H2] Handshakes in progress at once from one address.</summary>
    public int MaxPendingPerIp { get; init; } = 8;
    /// <summary>[2026-11-24 security audit H2] New connections per address per minute (token and card sign-in alike; loopback
    /// is not limited). 0 = no limit.</summary>
    public int ConnectsPerIpPerMinute { get; init; } = 60;
    /// <summary>[2026-11-24 security audit L3] Log full remote addresses. Off: public IPv4 shows as a.b.x.x and IPv6 as
    /// its first 48 bits; private and loopback addresses stay whole (they identify a LAN machine, not a person).</summary>
    public bool LogFullAddresses { get; init; }
    /// <summary>A relay that drops (crash, network blip, tunnel stall) keeps its cabs' seats this long,
    /// so the same relay coming back gets them again and nobody else takes them meanwhile.</summary>
    public int SeatHoldMs { get; init; } = RelayDefaults.SeatHoldMs;
    /// <summary>Test aid: extra round-trip time added on the hub (half each way).</summary>
    public int InjectRttMs { get; init; }
    public int InjectJitterMs { get; init; }
    public string? Serial { get; init; }
    /// <summary>Where the hub keeps who sits where (every few seconds and on stop), so after a hub restart
    /// the seats of cabs that were playing are held for their relays for <see cref="SeatHoldMs"/> instead of
    /// going to whichever relay reconnects first. Null: not kept. Has relay names and cab LAN addresses:
    /// written user-only, never logged.</summary>
    public string? SeatStateFile { get; init; }
    public int SeatStateIntervalMs { get; init; } = 2000;
    /// <summary>Token for the card server's seat-control client (relay id <see cref="HubServer.ControlId"/>). Null: web seat
    /// changes are off. Must differ from every relay token, or any relay could ask for seat changes. Never logged.</summary>
    public byte[]? ControlToken { get; init; }
    /// <summary>After a web seat change, the new seat is kept for that relay this long so nobody takes it before the cab boots.</summary>
    public int SeatChangeHoldMs { get; init; } = 120_000;
    /// <summary>How long the hub waits for the relay to answer a seat command.</summary>
    public int SeatCommandTimeoutMs { get; init; } = 8000;
    public Func<DateTimeOffset>? Now { get; init; }
    /// <summary>[2026-11-20] Card sign-in (players join with their card instead of the relay token). Null = off.</summary>
    public CardSigninOptions? Card { get; init; }
    /// <summary>[2026-12-07, EXPERIMENTAL] For an LM with <c>"peerAddress": "public-experimental"</c>: the internet
    /// address another home reaches a relay's cabs at, from the address the relay connects from. Null: none (the cabs
    /// keep their LAN address). Default: that address when it is a public IPv4 one (not for a tunnel or private address).</summary>
    public Func<IPAddress?, IPAddress?> PublicAddressOf { get; init; } = Exvs2LmStandin.Lm.PeerAddressRewrite.PublicIPv4;
    public Action<string> Info { get; init; } = _ => { };
    public Action<string> Debug { get; init; } = _ => { };
}

public static class RelayDefaults
{
    public const int HubPort = 48100;
    public const int PingIntervalMs = 2000;
    public const int DeadAfterMs = 15_000;
    /// <summary>A cab with no packets for this long has left; the relay frees its link and tells the hub.</summary>
    public const int IdleSeconds = 15;
    /// <summary>After a cab or relay drops, the hub (and the relay's local seat guard) keep the seat this long for the same cab.</summary>
    public const int SeatHoldMs = 60_000;
}

/// <summary>
/// The remote half: accepts authenticated relays over TCP and hosts one or more named LMs.
/// A relay JOINs one LM (or gets the default); the hub runs the LM application for each of its
/// cabs and gives every cab a seat on that LM (at most MaxCabs, at most 16).
/// <para>Isolated LMs (default): in-store updates (another cab's card, state, new terminal)
/// go to the other cabs of the same relay only, exactly like one LM per LAN.</para>
/// <para>Shared LMs (experimental): those updates go to every cab on the LM, across relays,
/// with the LM-id fields rewritten to each receiving cab's own LM (its relay's LAN IP).</para>
/// The LM address used in replies is always the cab's own relay's LAN IP; cabs never see the hub.
/// </summary>
public sealed class HubServer : IAsyncDisposable
{
    private readonly HubOptions _o;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<int, RelaySession> _relays = new();
    /// <summary>Relay id of the card server's seat-control client. Relays can't use it: its token is the control token.</summary>
    public const string ControlId = "seat-control";
    private readonly ConcurrentDictionary<string, (RelaySession Target, TaskCompletionSource<Exvs2LmStandin.Seat.SeatReport> Done)> _seatWaits = new();
    private readonly Dictionary<string, LmRuntime> _lms;
    private int _nextId;
    private Task? _accept;
    private readonly KeyedRateLimiter? _cardShakes;
    private readonly KeyedRateLimiter? _connects;
    private readonly ConcurrentDictionary<string, int> _pendingByIp = new();
    private int _pending;

    public HubServer(HubOptions options)
    {
        _o = options;
        _listener = new TcpListener(options.Listen);
        _lms = options.Catalog.Lms.ToDictionary(l => l.Id, l => new LmRuntime(l));
        if (options.ConnectsPerIpPerMinute > 0) _connects = new KeyedRateLimiter(options.ConnectsPerIpPerMinute, Math.Max(1, options.ConnectsPerIpPerMinute / 2));
        if (options.Card is { } card) _cardShakes = new KeyedRateLimiter(Math.Max(1, card.HandshakesPerIpPerMinute), Math.Max(1, card.HandshakesPerIpPerMinute / 2));
    }

    /// <summary>[2026-11-20] Card sessions on the hub now (test aid).</summary>
    public int CardRelayCount => _relays.Values.Count(r => r.CardPassId is not null && !r.Closed);

    private CardServerSide? CardSide(IPAddress? ip)
    {
        if (_o.Card is not { } card) return null;
        var ipKey = ip?.ToString() ?? "?";
        return new CardServerSide
        {
            HubKey = card.HubKey,
            IssuerKey = card.IssuerKey,
            Now = _o.Now ?? (() => DateTimeOffset.UtcNow),
            PreCheck = () =>
            {
                if (!_cardShakes!.Take(ipKey)) return "too many card sign-ins from your address; wait a minute";
                return null;
            },
            Admit = (passId, name) =>
            {
                if (card.BannedCards.Contains(passId)) return "this card may not use this hub";
                // Limits count different cards (the same card listing LMs while its relay runs is one card).
                var live = _relays.Values.Where(r => r.CardPassId is not null && r.CardPassId != passId && !r.Closed).ToList();
                if (live.Select(r => r.CardPassId).Distinct().Count() >= card.MaxCardRelays) return "this hub has no room for more card sign-ins right now";
                if (live.Where(r => Equals(r.RemoteIp, ip)).Select(r => r.CardPassId).Distinct().Count() >= card.MaxCardsPerIp)
                    return $"at most {card.MaxCardsPerIp} cards can sign in from one address";
                return null;
            },
        };
    }

    /// <summary>[2026-11-20] One relay per card: when a card's connection joins an LM, an older connection of the same
    /// card that had joined one is closed (a PC that changed network gets back in at once). A connection that only lists
    /// LMs never replaces the running relay.</summary>
    private void ReplaceOlderCard(RelaySession s)
    {
        if (s.CardPassId is not { } passId) return;
        foreach (var (oldId, old) in _relays.Where(x => !ReferenceEquals(x.Value, s) && x.Value.CardPassId == passId && x.Value.Lm is not null).ToList())
        {
            var same = Equals(old.RemoteIp, s.RemoteIp);
            _o.Info($"relay '{old.Name}': same card joined again from {(same ? "the same address" : "another address")}; closing the older connection");
            old.Closed = true;
            _relays.TryRemove(oldId, out _);
            Leave(old, holdSeats: same);
            try { old.Tcp?.Dispose(); } catch { }
        }
    }

    /// <summary>[2026-11-20] Seats a card holds: live cabs on any of its connections plus seats held for it.</summary>
    private int CardSeats(string passId, RelaySession except)
    {
        var tag = "#" + passId[..6];
        var live = _relays.Values.Where(r => r.CardPassId == passId && !ReferenceEquals(r, except)).Sum(r => r.Cabs.Count);
        var held = 0;
        foreach (var lm in _lms.Values) lock (lm.Gate) { Prune(lm); held += lm.Held.Count(h => h.Relay.EndsWith(tag, StringComparison.Ordinal) && h.Relay != except.Name); }
        return live + held;
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public int RelayCount => _relays.Count;
    public int CabCount => _relays.Values.Sum(r => r.Cabs.Count);
    public int CabsOn(string lmId) { var lm = FindLm(lmId)!; lock (lm.Gate) return lm.Cabs.Count; }
    /// <summary>Seats held for relays that dropped and may come back (test aid).</summary>
    public int HeldOn(string lmId) { var lm = FindLm(lmId)!; lock (lm.Gate) { Prune(lm); return lm.Held.Count; } }

    /// <summary>[2026-12-16] Partner stores open right now (test aid and status).</summary>
    public int PairStoreCount => _pairs.Count;

    /// <summary>A catalog LM or a partner store by id, or null.</summary>
    private LmRuntime? FindLm(string id) => _lms.TryGetValue(id, out var lm) ? lm : _pairs.TryGetValue(id, out var p) ? p : null;

    /// <summary>[2026-12-16 partner store] Partner stores made on demand (never in the catalog, never listed or saved).</summary>
    private readonly ConcurrentDictionary<string, LmRuntime> _pairs = new(StringComparer.Ordinal);
    private long NowMs => Environment.TickCount64;

    public void Start()
    {
        LoadSeatState();
        _listener.Start();
        _accept = Task.Run(AcceptLoop);
        if (_o.SeatStateFile is not null) _saver = Task.Run(SaveLoop);
    }

    private Task? _saver;
    private string? _savedState;

    /// <summary>One seat in the seat-state file.</summary>
    public sealed record SavedSeat(string Lm, string Relay, string? RelayFrom, string Ip, ushort Port, DateTime SinceUtc, bool Reserved = false, int? Seat = null);
    public sealed record SavedSeats(int V, DateTime WrittenUtc, List<SavedSeat> Seats);

    private SavedSeats Snapshot()
    {
        var list = new List<SavedSeat>();
        foreach (var lm in _lms.Values)
            lock (lm.Gate)
            {
                Prune(lm);
                foreach (var c in lm.Cabs) list.Add(new SavedSeat(lm.Def.Id, c.Session.Name, c.Session.RemoteIp?.ToString(), c.Ip.ToString(), c.Port, c.SinceUtc, Seat: c.Seat));
                foreach (var h in lm.Held) list.Add(new SavedSeat(lm.Def.Id, h.Relay, h.RelayFrom?.ToString(), h.Ip.ToString(), h.Port, h.SinceUtc, h.Reserved, h.Seat));
            }
        return new SavedSeats(1, DateTime.UtcNow, list);
    }

    /// <summary>Writes the seat-state file if who-sits-where changed (or always, on stop).</summary>
    public void SaveSeatState(bool force = false)
    {
        if (_o.SeatStateFile is not { } path) return;
        try
        {
            var snap = Snapshot();
            var key = System.Text.Json.JsonSerializer.Serialize(snap.Seats);
            if (!force && key == _savedState) return;
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, LmJson.Encode(snap));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(tmp, path, overwrite: true);
            _savedState = key;
        }
        catch (Exception ex) { _o.Debug($"seat state not saved: {ex.GetType().Name}"); }
    }

    private async Task SaveLoop()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(_o.SeatStateIntervalMs, _cts.Token);
                SaveSeatState();
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Seats from the last run (if recent) become held seats: their relays get them back first.</summary>
    private void LoadSeatState()
    {
        if (_o.SeatStateFile is not { } path || !File.Exists(path) || _o.SeatHoldMs <= 0) return;
        SavedSeats? saved;
        try { saved = LmJson.Decode<SavedSeats>(File.ReadAllBytes(path)); } catch (IOException) { return; }
        if (saved is null || saved.V != 1 || saved.Seats is null) return;
        // Older than ten minutes: the cabs have long given up on this hub; don't keep seats for them.
        if (DateTime.UtcNow - saved.WrittenUtc > TimeSpan.FromMinutes(10)) { _o.Info("seat state from the last run is too old; not holding any seats"); return; }
        var n = 0;
        foreach (var x in saved.Seats)
        {
            if (!_lms.TryGetValue(x.Lm, out var lm) || !IPAddress.TryParse(x.Ip, out var ip)) continue;   // partner stores are never saved
            IPAddress? from = x.RelayFrom is not null && IPAddress.TryParse(x.RelayFrom, out var f) ? f : null;
            lock (lm.Gate)
            {
                if (lm.Held.Any(h => h.Relay == x.Relay && h.Ip.Equals(ip) && h.Port == x.Port)) continue;
                lm.Held.Add(new HeldSeat(TunnelConnection.Safe(x.Relay), from, ip, x.Port, x.Seat ?? Exvs2LmStandin.Session.SeatGuard.SeatOf(x.Port), x.SinceUtc, NowMs + _o.SeatHoldMs, x.Reserved));
                n++;
            }
        }
        if (n > 0) _o.Info($"holding {n} seat(s) from before the restart for {_o.SeatHoldMs / 1000} s, for the relays that had them");
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient tcp;
            try { tcp = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; }
            _ = Task.Run(() => HandleAsync(tcp));
        }
    }

    private void ReleasePending(string ipKey)
    {
        Interlocked.Decrement(ref _pending);
        while (_pendingByIp.TryGetValue(ipKey, out var v))
        {
            if (v <= 1 ? _pendingByIp.TryRemove(new KeyValuePair<string, int>(ipKey, v)) : _pendingByIp.TryUpdate(ipKey, v - 1, v)) break;
        }
    }

    /// <summary>[2026-11-24 security audit] Handshakes in progress now (test aid).</summary>
    public int PendingHandshakes => Volatile.Read(ref _pending);

    /// <summary>[2026-11-24 security audit L3] An address for the log: see <see cref="HubOptions.LogFullAddresses"/>.</summary>
    public static string MaskAddress(EndPoint? ep, bool full = false)
    {
        if (ep is not IPEndPoint ip) return ep?.ToString() ?? "?";
        var a = ip.Address.IsIPv4MappedToIPv6 ? ip.Address.MapToIPv4() : ip.Address;
        if (full || IsLocal(a)) return new IPEndPoint(a, ip.Port).ToString();
        if (a.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = a.GetAddressBytes();
            return $"{b[0]}.{b[1]}.x.x";
        }
        var w = a.GetAddressBytes();
        return $"{(w[0] << 8) | w[1]:x}:{(w[2] << 8) | w[3]:x}:{(w[4] << 8) | w[5]:x}:x";
    }

    private static bool IsLocal(IPAddress a)
    {
        if (IPAddress.IsLoopback(a)) return true;
        if (a.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = a.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && (b[1] & 0xF0) == 16) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
        }
        return a.IsIPv6LinkLocal || a.IsIPv6UniqueLocal || a.IsIPv6SiteLocal;
    }

    private async Task HandleAsync(TcpClient tcp)
    {
        var remote = MaskAddress(tcp.Client.RemoteEndPoint, _o.LogFullAddresses);
        tcp.NoDelay = true;
        var ip0 = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address is { } a0 ? (a0.IsIPv4MappedToIPv6 ? a0.MapToIPv4() : a0) : null;
        var ipKey = ip0?.ToString() ?? "?";
        // [2026-11-24 security audit H2] limits before a single byte is read: rate per address, handshakes in progress
        // (per address and overall), and pending handshakes count toward MaxRelays
        if (ip0 is not null && !IPAddress.IsLoopback(ip0) && _connects is not null && !_connects.Take(ipKey))
        { _o.Debug($"relay refused from {remote}: too many connections from that address"); tcp.Dispose(); return; }
        if (Interlocked.Increment(ref _pending) > _o.MaxPendingHandshakes || _relays.Count + Volatile.Read(ref _pending) - 1 >= _o.MaxRelays)
        {
            Interlocked.Decrement(ref _pending);
            _o.Info($"relay refused from {remote}: hub full ({_o.MaxRelays} relays, {_o.MaxPendingHandshakes} sign-ins in progress)");
            tcp.Dispose();
            return;
        }
        if (_pendingByIp.AddOrUpdate(ipKey, 1, (_, v) => v + 1) > _o.MaxPendingPerIp)
        {
            ReleasePending(ipKey);
            _o.Debug($"relay refused from {remote}: too many sign-ins in progress from that address");
            tcp.Dispose();
            return;
        }
        TunnelConnection conn;
        try
        {
            using var auth = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            auth.CancelAfter(_o.AuthTimeoutMs);
            try { conn = await TunnelConnection.AcceptAsServerAsync(tcp.GetStream(), id => id == ControlId ? _o.ControlToken : _o.TokenFor(id), auth.Token, CardSide(ip0)); }
            catch (Exception ex)
            {
                _o.Info($"relay from {remote} not accepted: {(ex is OperationCanceledException ? "handshake timed out" : ex.Message)}");
                tcp.Dispose();
                return;
            }
        }
        finally { ReleasePending(ipKey); }

        var id = Interlocked.Increment(ref _nextId);
        var name = TunnelConnection.Safe(conn.RelayId);
        await using var outLine = new DelayLine(_o.InjectRttMs / 2, _o.InjectJitterMs / 2);
        await using var inLine = new DelayLine(_o.InjectRttMs - _o.InjectRttMs / 2, _o.InjectJitterMs - _o.InjectJitterMs / 2);
        var session = new RelaySession(name, conn, outLine, conn.RelayId == ControlId ? null : _o.AllowedLmsFor(conn.RelayId), _cts.Token) { IsControl = conn.CardPassId is null && conn.RelayId == ControlId, CardPassId = conn.CardPassId, CardStore = conn.CardStore, Tcp = tcp };
        _relays[id] = session;
        session.Remote = remote;
        session.RemoteIp = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address is { } rip ? (rip.IsIPv4MappedToIPv6 ? rip.MapToIPv4() : rip) : null;
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                idle.CancelAfter(RelayDefaults.DeadAfterMs);
                var m = await conn.ReceiveAsync(idle.Token);
                if (m is null) break;
                if (_o.InjectRttMs > 0) inLine.Post(() => { Process(session, m); return Task.CompletedTask; });
                else Process(session, m);
            }
        }
        catch (OperationCanceledException) when (!_cts.IsCancellationRequested) { _o.Info($"relay '{name}' timed out"); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _o.Info($"relay '{name}' dropped: {ex.Message}"); }
        finally
        {
            _relays.TryRemove(id, out _);
            session.Closed = true;
            foreach (var w in _seatWaits.Values.Where(w => ReferenceEquals(w.Target, session)))
                w.Done.TrySetResult(new Exvs2LmStandin.Seat.SeatReport(null, Exvs2LmStandin.Seat.SeatStatus.RelayOffline, "the relay disconnected", false, false, null, false));
            Leave(session, holdSeats: !_cts.IsCancellationRequested);
            if (session.Announced) _o.Info($"relay '{name}' disconnected");
            else if (session.Listed) _o.Info($"relay '{name}' listed LMs from {remote}");
            else _o.Info($"relay '{name}' connected from {remote} and left without joining");
            await conn.DisposeAsync();
            tcp.Dispose();
        }
    }

    private sealed class HubCab(ushort key, IPAddress ip, ushort port, LmApplication app, RelaySession session, DateTime? since = null)
    {
        public ushort Key { get; } = key;
        public IPAddress Ip { get; } = ip;
        public ushort Port { get; } = port;
        public LmApplication App { get; } = app;
        public RelaySession Session { get; } = session;
        /// <summary>The cab's seat 1-16: what the cab itself says (cab id, ULG 9 terminal index) once it has said it;
        /// until then its session port (48000 + seat), which is only the seat the game started with. Under lm.Gate.</summary>
        public int? Seat { get; set; } = Exvs2LmStandin.Session.SeatGuard.SeatOf(port);
        public DateTime SinceUtc { get; } = since ?? DateTime.UtcNow;
    }

    /// <summary>A seat kept for a cab whose relay dropped; only that relay (same name, same cab address) can take it back.</summary>
    /// <para>Reserved: kept after a web seat change for whichever cab of that relay boots on the seat (Ip = 0.0.0.0).</para>
    private sealed record HeldSeat(string Relay, IPAddress? RelayFrom, IPAddress Ip, ushort Port, int? Seat, DateTime SinceUtc, long UntilMs, bool Reserved = false)
    {
        public bool Matches(IPAddress addr, ushort port) =>
            (Ip.Equals(addr) || Ip.Equals(IPAddress.Any))
            && (Port == port || (Seat is int hs && Exvs2LmStandin.Session.SeatGuard.SeatOf(port) == hs));
    }

    /// <summary>Same relay = same name and the same address the relay connects from. A name alone is
    /// chosen by the relay (shared tokens), so two homes could pick the same one.</summary>
    private static bool SameRelay(HeldSeat h, RelaySession s) => h.Relay == s.Name && SameFrom(h.RelayFrom, s.RemoteIp);
    private static bool SameRelay(RelaySession a, RelaySession b) => a.Name == b.Name && SameFrom(a.RemoteIp, b.RemoteIp);
    private static bool SameFrom(IPAddress? a, IPAddress? b) => a is null || b is null || a.Equals(b);

    private sealed class LmRuntime(LmDefinition def)
    {
        public LmDefinition Def { get; } = def;
        public object Gate { get; } = new();
        /// <summary>Every cab on this LM (all relays). Count = seats used.</summary>
        public List<HubCab> Cabs { get; } = new();
        public HashSet<RelaySession> Relays { get; } = new();
        public List<HeldSeat> Held { get; } = new();
        /// <summary>Seats in use: live cabs plus seats held for dropped relays.</summary>
        public int Used => Cabs.Count + Held.Count;
        /// <summary>[2026-11-24] Shared LM: one terminal list for every relay's cabs (id 3 snapshots always; live 9r / clock mesh only with peerSync).</summary>
        public Exvs2LmStandin.Lm.LmTerminalHub Terminals { get; } = LmApplication.NewTrackingHub();
        /// <summary>[2026-12-16] When a partner store was made (hub clock, ms).</summary>
        public long MadeMs { get; init; }
    }

    private void Prune(LmRuntime lm) => lm.Held.RemoveAll(h => h.UntilMs <= NowMs); // under lm.Gate

    private sealed class RelaySession(string name, TunnelConnection conn, DelayLine outLine, IReadOnlySet<string>? allowed, CancellationToken ct)
    {
        public string Name { get; } = name;
        public IReadOnlySet<string>? Allowed { get; } = allowed;
        public IPAddress? LanIp { get; set; }
        public LmRuntime? Lm { get; set; }
        public bool JoinAttempted { get; set; }
        public string Remote { get; set; } = "?";
        /// <summary>The address the relay connects from (its home's public IP, or the tunnel end).</summary>
        public IPAddress? RemoteIp { get; set; }
        /// <summary>"connected" was logged (on JOIN or relay info); list-only sessions log one line at the end.</summary>
        public bool Announced { get; set; }
        public bool Listed { get; set; }
        /// <summary>The card server's seat-control client: may only list and send seat control.</summary>
        public bool IsControl { get; init; }
        /// <summary>[2026-11-20] Signed in with a card (pass id), not a relay token.</summary>
        public string? CardPassId { get; init; }
        /// <summary>[2026-12-16] The partner store the card's pass names (null = none).</summary>
        public string? CardStore { get; init; }
        public TcpClient? Tcp { get; init; }
        /// <summary>Joined with caps "seat1": answers seat commands.</summary>
        public bool SeatCapable { get; set; }
        public ConcurrentDictionary<ushort, HubCab> Cabs { get; } = new();
        /// <summary>[2026-11-24] Own (not shared) LM: this relay's cabs' terminal list (peer sync), made on first cab.</summary>
        public Exvs2LmStandin.Lm.LmTerminalHub? Terminals { get; set; }
        public volatile bool Closed;
        /// <summary>Test aid: stay connected but send no replies, including pongs.</summary>
        public volatile bool Muted;

        public void Send(TunnelMessage m) => outLine.Post(async () => { if (!Closed && !Muted) await conn.SendAsync(m, ct); });
    }

    private bool MayUse(RelaySession s, LmDefinition lm) => s.Allowed is null || s.Allowed.Contains(lm.Id);

    /// <summary>Test aid: keep current relay connections open but stop answering them (no pongs). New connections are not muted.</summary>
    public void MuteConnectedRelays()
    {
        foreach (var s in _relays.Values) s.Muted = true;
    }

    private void Process(RelaySession s, TunnelMessage m)
    {
        if (s.Muted) return;
        if (s.IsControl && m.Type is not (TunnelType.Ping or TunnelType.Pong or TunnelType.List or TunnelType.SeatControl))
        {
            _o.Debug($"seat-control client sent {m.Type}; ignored");
            if (m.Type == TunnelType.Join) s.Send(TunnelMessage.Data(TunnelType.JoinResult, LmJson.Encode(new JoinResult(false, null, null, "the seat-control client can't join an LM", null, false))));
            return;
        }
        if (!s.Announced && m.Type is TunnelType.Join or TunnelType.RelayInfo or TunnelType.CabUp)
        {
            s.Announced = true;
            _o.Info($"relay '{s.Name}' connected from {s.Remote}");
        }
        switch (m.Type)
        {
            case TunnelType.Ping:
                s.Send(TunnelMessage.Pong(m.Time));
                break;
            case TunnelType.List:
                s.Listed = true;
                s.Send(TunnelMessage.Data(TunnelType.ListReply, LmJson.Encode(Listing(s, LmJson.Decode<JoinRequest>(m.Payload)))));
                break;
            case TunnelType.Join:
                Join(s, LmJson.Decode<JoinRequest>(m.Payload) ?? new JoinRequest(null, null));
                break;
            case TunnelType.RelayInfo:
                s.LanIp = m.Address;
                if (!s.JoinAttempted) Join(s, new JoinRequest(null, null)); // 0.3.0 relays never JOIN: default LM
                _o.Info($"relay '{s.Name}': LM address on its LAN is {m.Address}, {m.Port} seats{(s.Lm is null ? "" : $", on LM '{s.Lm.Def.Id}'")}");
                break;
            case TunnelType.CabUp:
                CabUp(s, m);
                break;
            case TunnelType.CabDown:
                if (s.Cabs.TryRemove(m.Key, out var gone))
                {
                    FreeSeat(gone);
                    TellOtherRelaysLeft(s, gone);
                    _o.Info($"relay '{s.Name}': cab {m.Key} down");
                }
                break;
            case TunnelType.App:
            {
                if (!s.Cabs.TryGetValue(m.Key, out var cab)) { _o.Debug($"relay '{s.Name}': message for unknown cab {m.Key}"); break; }
                if (!SeatSaid(s, cab, m.Kind, m.Payload!)) break;
                var outs = cab.App.Handle(m.Kind, m.Payload!, out var ev, out var ulgId);
                if (ev is CabEvent.CardInserted) _o.Info($"relay '{s.Name}': cab {m.Key} card inserted");
                else if (ev is CabEvent.ExitSave) _o.Info($"relay '{s.Name}': cab {m.Key} test menu Exit & Save");
                else if (ev is CabEvent.Unanswered) _o.Debug($"relay '{s.Name}': cab {m.Key} ULG {ulgId} not answered");
                foreach (var o in outs) Deliver(s, cab, o);
                break;
            }
            case TunnelType.SeatControl:
            {
                var req = LmJson.Decode<SeatControlRequest>(m.Payload);
                if (!s.IsControl)
                {
                    _o.Info($"relay '{s.Name}' asked for a seat change; refused (only the seat-control client may)");
                    s.Send(TunnelMessage.Data(TunnelType.SeatControlResult, LmJson.Encode(new SeatControlResult(false, Exvs2LmStandin.Seat.SeatStatus.NotAllowed, "only the card server's seat-control client may change seats"))));
                    break;
                }
                _ = Task.Run(async () =>
                {
                    SeatControlResult r;
                    try { r = await SeatControlAsync(req); }
                    catch (Exception ex) { r = new SeatControlResult(false, "Error", ex.GetType().Name); }
                    s.Send(TunnelMessage.Data(TunnelType.SeatControlResult, LmJson.Encode(r)));
                });
                break;
            }
            case TunnelType.SeatReport:
            {
                var rep = LmJson.Decode<Exvs2LmStandin.Seat.SeatReport>(m.Payload);
                if (rep?.Id is { } rid && _seatWaits.TryGetValue(rid, out var w) && ReferenceEquals(w.Target, s)) w.Done.TrySetResult(rep);
                break;
            }
            case TunnelType.Resync:
            {
                // A cab this hub has not seen boot (hub restarted, or the cab booted while the hub was away):
                // its relay replays the last hello / terminal / status / card so the LM state matches. The cab
                // already had its answers, so nothing is sent back and nothing fans out.
                if (!s.Cabs.TryGetValue(m.Key, out var cab)) { _o.Debug($"relay '{s.Name}': resync for unknown cab {m.Key}"); break; }
                if (!SeatSaid(s, cab, m.Kind, m.Payload!)) break;
                var resynced = cab.App.Handle(m.Kind, m.Payload!, out var ev, out _);
                if (ev is CabEvent.ExitSave && s.Lm is { } lm && lm.Def.Sharing == LmSharing.SharedExperimental)
                {
                    // Relay idle drop: presence leaves immediately, seat stays held until CabDown. The originating
                    // relay told its local cabs already. Resync never sends a reply back to the departed cab.
                    List<HubCab> targets;
                    lock (lm.Gate) targets = lm.Cabs.Where(c => !ReferenceEquals(c.Session, s)).ToList();
                    foreach (var o in resynced.Where(o => o.ToOthers))
                        foreach (var other in targets)
                            other.Session.Send(TunnelMessage.App(other.Key, o.Kind, ForCab(other, o.Kind, RewriteLmId(o.Payload, cab.App.LmId, other.App.LmId))));
                }
                if (ev is CabEvent.CardInserted) _o.Info($"relay '{s.Name}': cab {m.Key} resynced (card already in)");
                break;
            }
        }
    }

    /// <summary>Public LMs this relay may join; or, when <paramref name="only"/> names one, just that LM
    /// (private ones too, with the right code). Seats list who is on which seat: relay name, never an IP.</summary>
    private List<LmListing> Listing(RelaySession s, JoinRequest? only)
    {
        var list = new List<LmListing>();
        foreach (var lm in _lms.Values)
        {
            if (!MayUse(s, lm.Def)) continue;
            if (only?.Lm is { Length: > 0 } want) { if (lm.Def.Id != want || !lm.Def.CodeMatches(only.Code)) continue; }
            else if (!lm.Def.Public) continue;
            lock (lm.Gate)
            {
                Prune(lm);
                var seats = lm.Cabs.Select(c => new SeatInfo(c.Seat, c.Session.Name, c.SinceUtc))
                    .Concat(lm.Held.Select(h => new SeatInfo(h.Seat, h.Relay + (h.Reserved ? " (reserved)" : " (reconnecting)"), h.SinceUtc)))
                    .OrderBy(x => x.Seat ?? 99).ThenBy(x => x.Relay).ToList();
                list.Add(new LmListing(lm.Def.Id, lm.Def.Name, lm.Def.Description, lm.Used, Math.Max(0, lm.Def.MaxCabs - lm.Used),
                    lm.Def.MaxCabs, lm.Relays.Count, lm.Def.Sharing == LmSharing.SharedExperimental, lm.Def.Id == _o.Catalog.DefaultId, seats));
            }
        }
        return list;
    }

    private void Join(RelaySession s, JoinRequest req)
    {
        s.JoinAttempted = true;
        if (req.Caps is { } caps && caps.Split(',').Contains("seat1")) s.SeatCapable = true;
        var wanted = string.IsNullOrEmpty(req.Lm) ? _o.Catalog.DefaultId : req.Lm;
        string? error = null;
        _lms.TryGetValue(wanted, out var lm);
        // [2026-12-16 partner store] "pair-" + the store id the card's pass names: made on first join.
        var pairStore = PairStoreOptions.StoreOf(wanted);
        if (pairStore is not null) lm = PairStoreFor(s, pairStore, out error);
        // Unknown, not allowed and private-without-the-right-code all read "no such LM" for private ones,
        // so codes can't be probed for LM names; public LMs say exactly what is wrong.
        if (error is not null) { }
        else if (lm is null) error = $"no LM called '{TunnelConnection.Safe(wanted)}' on this hub";
        else if (pairStore is null && !MayUse(s, lm.Def)) error = lm.Def.Public ? $"this relay's token may not join '{lm.Def.Id}'" : $"no LM called '{TunnelConnection.Safe(wanted)}' on this hub (or wrong join code)";
        else if (!lm.Def.CodeMatches(req.Code)) error = $"no LM called '{TunnelConnection.Safe(wanted)}' on this hub (or wrong join code)";
        // Relay names are how seats are told apart (and how a dropped relay gets its seats back), so two
        // live relays from different places may not share one. The same relay reconnecting from the same
        // address replaces its stale connection as before.
        else if (_relays.Values.FirstOrDefault(o => !ReferenceEquals(o, s) && !o.Closed && o.Lm is not null
                     && string.Equals(o.Name, s.Name, StringComparison.OrdinalIgnoreCase) && !SameRelay(o, s)
                     && !(s.CardPassId is not null && o.CardPassId == s.CardPassId)) is not null)   // same card: replaced below
            error = $"another relay called '{s.Name}' is already connected from somewhere else; give this relay its own name (--relay-id)";
        else
        {
            lock (lm.Gate)
            {
                Prune(lm);
                var others = lm.Cabs.Count(c => !ReferenceEquals(c.Session, s) && !SameRelay(c.Session, s)) + lm.Held.Count(h => !SameRelay(h, s)); // its own seats are waiting for it
                if (others >= lm.Def.MaxCabs && !lm.Relays.Contains(s)) error = $"LM '{lm.Def.Id}' is full ({lm.Def.MaxCabs} cabs)";
            }
        }

        if (error is not null)
        {
            Leave(s);
            _o.Info($"relay '{s.Name}': join '{TunnelConnection.Safe(wanted)}' refused: {error}");
            s.Send(TunnelMessage.Data(TunnelType.JoinResult, LmJson.Encode(new JoinResult(false, null, null, error, null, false))));
            return;
        }

        ReplaceOlderCard(s);
        if (!ReferenceEquals(s.Lm, lm)) Leave(s);
        lock (lm!.Gate) lm.Relays.Add(s);
        s.Lm = lm;
        var shared = lm.Def.Sharing == LmSharing.SharedExperimental;
        _o.Info($"relay '{s.Name}' joined LM '{lm.Def.Id}' ({lm.Def.Name}){(shared ? " [shared, experimental]" : "")}");
        s.Send(TunnelMessage.Data(TunnelType.JoinResult, LmJson.Encode(new JoinResult(true, lm.Def.Id, lm.Def.Name, null, lm.Def.Group, shared, SeatControl: true))));
    }

    /// <summary>Drops the relay's cabs from its LM (seats freed) and the relay from the LM.</summary>
    private void Leave(RelaySession s, bool holdSeats = false)
    {
        var lm = s.Lm;
        var held = 0;
        foreach (var key in s.Cabs.Keys.ToList())
        {
            if (!s.Cabs.TryRemove(key, out var c)) continue;
            FreeSeat(c);
            TellOtherRelaysLeft(s, c);
            if (holdSeats && HoldCabSeat(s, c)) held++;
        }
        if (held > 0) _o.Info($"relay '{s.Name}' dropped: holding its {held} seat(s) on LM '{lm!.Def.Id}' for {_o.SeatHoldMs / 1000} s");
        if (lm is null) return;
        lock (lm.Gate) lm.Relays.Remove(s);
        s.Lm = null;
        s.Terminals = null;
        DropIfEmpty(lm);
    }

    /// <summary>[2026-12-16 partner store] The store the card's pass names, made when its first card joins. Null + why when
    /// partner stores are off, the pass names no store or another one, or the hub has too many.</summary>
    private LmRuntime? PairStoreFor(RelaySession s, string store, out string? error)
    {
        error = null;
        var opts = _o.Catalog.PairStores;
        var id = PairStoreOptions.Prefix + store;
        // Same answer for every refusal, so store ids can't be probed.
        var none = $"no LM called '{TunnelConnection.Safe(id)}' on this hub";
        if (!opts.Enabled || s.CardPassId is null || s.CardStore != store) { error = none; return null; }
        if (_pairs.TryGetValue(id, out var have)) return have;
        foreach (var (k, v) in _pairs) DropIfEmpty(v);
        if (_pairs.Count >= opts.MaxStores) { error = "this hub has no room for another partner store right now; try again in a minute"; return null; }
        var fresh = false;
        var made = _pairs.GetOrAdd(id, _ => { fresh = true; return new LmRuntime(opts.Definition(store)) { MadeMs = NowMs }; });
        if (fresh) _o.Info($"partner store {store[..6]} opened");
        return made;
    }

    /// <summary>[2026-12-16 partner store] A store nobody is on (no relay, no cab, no held seat) is removed; a new one is made
    /// when its cards come back. Catalog LMs are never removed. A store is kept for its first minute so the second card
    /// can still join it after the first one reconnects.</summary>
    private void DropIfEmpty(LmRuntime lm)
    {
        if (PairStoreOptions.StoreOf(lm.Def.Id) is null) return;
        lock (lm.Gate)
        {
            Prune(lm);
            if (lm.Relays.Count > 0 || lm.Cabs.Count > 0 || lm.Held.Count > 0 || NowMs - lm.MadeMs < 60_000) return;
        }
        if (_pairs.TryRemove(new KeyValuePair<string, LmRuntime>(lm.Def.Id, lm))) _o.Info($"partner store {lm.Def.Id[PairStoreOptions.Prefix.Length..][..6]} closed (nobody on it)");
    }

    /// <summary>
    /// [2026-11-24, GAPS G4] A cab is gone from the hub (CabDown, relay dropped): it leaves the terminal list, and on a
    /// shared LM the cabs on the other relays get the cab-left notice (ctl 0 +16 0x20e340). The cab's own relay tells
    /// its local cabs itself at its idle drop, before this CabDown (which waits for the idle hold); not repeated here.
    /// Nothing when peer sync is off, or the cab already left (Exit &amp; Save) or came back under a new key.
    /// </summary>
    private void TellOtherRelaysLeft(RelaySession s, HubCab gone)
    {
        if (gone.App.LinkLost() is not { } o) return;
        var lm = s.Lm;
        if (lm is null || lm.Def.Sharing != LmSharing.SharedExperimental) return;
        List<HubCab> targets;
        lock (lm.Gate) targets = lm.Cabs.Where(c => !ReferenceEquals(c.Session, s)).ToList();
        foreach (var other in targets)
            other.Session.Send(TunnelMessage.App(other.Key, o.Kind, ForCab(other, o.Kind, RewriteLmId(o.Payload, gone.App.LmId, other.App.LmId))));
    }

    /// <summary>"cab K refused: seat N is taken by cab J (since ...)" for the hub journal.</summary>
    private static string TakenBy(HubCab holder, RelaySession asking, int seat) =>
        $"seat {seat} is taken by cab {holder.Key}{(SameRelay(holder.Session, asking) ? $" ({holder.Ip})" : $" on '{holder.Session.Name}'")} (since {holder.SinceUtc:HH:mm:ss} UTC)";

    /// <summary>
    /// The cab said which seat it is on (ULG 9 terminal index). That is its real seat: after a test-menu
    /// Exit &amp; Save to another TERMINAL No. the cab keeps its old session port, so the port-derived seat is stale.
    /// A seat a live cab already holds (same home on any LM; any home on a shared LM) is refused under Keep, like a
    /// second cab at boot. False: the cab was refused (drop the message).
    /// </summary>
    private bool SeatSaid(RelaySession s, HubCab cab, byte kind, byte[] payload)
    {
        if (Exvs2LmStandin.Session.CabSeat.FromTerminalIndex(kind, payload) is not int said) return true;
        var lm = s.Lm;
        if (lm is null) return true;
        var shared = lm.Def.Sharing == LmSharing.SharedExperimental;
        HubCab? holder, evicted = null;
        int? was;
        lock (lm.Gate)
        {
            was = cab.Seat;
            if (was == said) return true;
            if (!lm.Cabs.Contains(cab)) return false; // refused or replaced meanwhile
            holder = lm.Cabs.FirstOrDefault(c => !ReferenceEquals(c, cab) && c.Seat == said && (shared || SameRelay(c.Session, s)));
            if (holder is not null && lm.Def.SeatConflict == Exvs2LmStandin.Session.SeatConflictPolicy.Keep)
            {
                lm.Cabs.Remove(cab);
                s.Cabs.TryRemove(cab.Key, out _);
            }
            else
            {
                if (holder is not null) { lm.Cabs.Remove(holder); evicted = holder; }
                cab.Seat = said;
                // Seats this home was holding with that number (reconnecting / reserved) are this cab's now.
                lm.Held.RemoveAll(h => h.Seat == said && SameRelay(h, s));
                holder = null;
            }
        }
        if (holder is not null)
        {
            var why = TakenBy(holder, s, said);
            _o.Info($"relay '{s.Name}': cab {cab.Key} ({cab.Ip}) refused: {why}; keeping that cab");
            s.Send(TunnelMessage.Data(TunnelType.CabRefused, Encoding.UTF8.GetBytes($"{why}; keeping that cab. Give this cab another TERMINAL No."), cab.Key));
            return false;
        }
        if (evicted is not null && evicted.Session.Cabs.TryRemove(evicted.Key, out _))
        {
            _o.Info($"LM '{lm.Def.Id}': seat {said} taken over by cab {cab.Key} on '{s.Name}'; cab {evicted.Key} on '{evicted.Session.Name}' dropped (seatConflict = replace)");
            evicted.Session.Send(TunnelMessage.Data(TunnelType.CabRefused, Encoding.UTF8.GetBytes($"seat {said} was taken over by a cab on '{s.Name}' (seatConflict = replace)"), evicted.Key));
        }
        _o.Info($"relay '{s.Name}': cab {cab.Key} is on seat {said}{(was is int w ? $" (its session port says {w}: TERMINAL No. changed since the game started)" : "")}");
        return true;
    }

    private static void FreeSeat(HubCab c)
    {
        var lm = c.Session.Lm;
        if (lm is null) return;
        lock (lm.Gate) lm.Cabs.Remove(c);
    }

    /// <summary>Keep this cab's seat for <see cref="HubOptions.SeatHoldMs"/> so the same cab (same home, same address, same terminal) can take it back after a hiccup. False if there is nothing to hold.</summary>
    private bool HoldCabSeat(RelaySession s, HubCab c)
    {
        var lm = s.Lm;
        if (lm is null || _o.SeatHoldMs <= 0) return false;
        lock (lm.Gate)
        {
            Prune(lm);
            lm.Held.Add(new HeldSeat(s.Name, s.RemoteIp, c.Ip, c.Port, c.Seat, c.SinceUtc, NowMs + _o.SeatHoldMs));
        }
        return true;
    }

    private void CabUp(RelaySession s, TunnelMessage m)
    {
        void Refuse(string why)
        {
            _o.Info($"relay '{s.Name}': cab {m.Key} ({m.Address}) refused: {why}");
            s.Send(TunnelMessage.Data(TunnelType.CabRefused, Encoding.UTF8.GetBytes(why), m.Key));
        }

        if (s.LanIp is null) { _o.Debug($"relay '{s.Name}': cab before relay info; ignored"); return; }
        var lm = s.Lm;
        if (lm is null) { Refuse("relay has not joined an LM"); return; }

        var shared = lm.Def.Sharing == LmSharing.SharedExperimental;
        var addr = m.Address!;
        HubCab? evicted = null;
        HubCab cab;
        ushort? sameAs = null;
        // [2026-11-20] Card sign-in: seats this card has elsewhere (its other connections, seats held for it). Counted
        // before taking lm.Gate, so no two LM locks are ever held at once.
        var cardOthers = s.CardPassId is { } cardId ? CardSeats(cardId, s) : 0;
        // One decision under one lock: whether this cab may have the seat, and taking it. (Two separate
        // locks let another relay's cab slip into the seat between "take back my held seat" and "check
        // the seat", and the held seat was then lost.)
        lock (lm.Gate)
        {
            Prune(lm);
            // The same cab under an older key on this relay (the relay re-announces it after a reconnect
            // of the cab's link): it gives way, so it doesn't count twice or block its own seat.
            // Same IP and port = same cab: after Exit & Save the relay announces it under a new key. The old entry is
            // retired here (its CabDown comes after), never counted twice. A restart on a new port: the relay sends CabDown.
            var replaced = s.Cabs.Values.Where(c => c.Key == m.Key || (c.Ip.Equals(addr) && c.Port == m.Port)).ToList();
            if (s.Cabs.Count - replaced.Count >= _o.MaxCabsPerRelay) { Refuse("too many cabs on this relay"); return; }
            if (s.CardPassId is { } pid && _o.Card is { } cardOpts && s.Cabs.Count - replaced.Count + cardOthers >= cardOpts.MaxCabsPerCard)
            { Refuse($"this card already has {cardOpts.MaxCabsPerCard} seat(s) on this hub (card sign-in limit)"); return; }
            var mine = lm.Held.FirstOrDefault(h => SameRelay(h, s) && h.Matches(addr, m.Port));
            var prev = replaced.FirstOrDefault(c => c.Ip.Equals(addr) && c.Port == m.Port);
            var since = mine?.SinceUtc ?? prev?.SinceUtc;
            var terminals = shared ? lm.Terminals : (s.Terminals ??= LmApplication.NewTrackingHub());
            cab = new HubCab(m.Key, addr, m.Port, new LmApplication(s.LanIp, 48000, lm.Def.Serial ?? _o.Serial, _o.Now, lm.Def.LmSettings ?? new Exvs2LmStandin.Lm.LmBootSettings(), terminals), s, since);
            if (prev is not null) cab.Seat = prev.Seat; // keeps the seat it said, until it says another
            sameAs = prev?.Key;

            // The same relay reconnected before the hub noticed its old connection died (tunnel stall):
            // the old entry for this very cab is stale, so it gives way instead of blocking its own seat.
            // Same name AND same remote address: another home that happens to use the same relay name
            // can't push a playing cab out this way.
            var stale = lm.Cabs.FirstOrDefault(c => !ReferenceEquals(c.Session, s) && SameRelay(c.Session, s) && c.Ip.Equals(addr) && c.Port == m.Port);

            var heldBy = shared && cab.Seat is int hs ? lm.Held.FirstOrDefault(h => h.Seat == hs && !ReferenceEquals(h, mine) && !SameRelay(h, s)) : null;
            if (heldBy is not null)
            {
                Refuse($"seat {cab.Seat} on shared LM '{lm.Def.Id}' is held for a cab on '{heldBy.Relay}' that dropped and may come back (up to {_o.SeatHoldMs / 1000} s)");
                return;
            }
            // One store across relays: a second cab with the same seat number would collide in every
            // cab's terminal table. Same relay = its own LAN, where the relay already guards the seat.
            var holder = shared && cab.Seat is int seat
                ? lm.Cabs.FirstOrDefault(c => c.Seat == seat && !ReferenceEquals(c.Session, s) && !ReferenceEquals(c, stale))
                : null;
            if (holder is not null && lm.Def.SeatConflict == Exvs2LmStandin.Session.SeatConflictPolicy.Keep)
            {
                Refuse($"{TakenBy(holder, s, cab.Seat!.Value)} on shared LM '{lm.Def.Id}'; keeping that cab. Give this cab another TERMINAL No.");
                return;
            }
            var freed = replaced.Count(c => lm.Cabs.Contains(c)) + (stale is not null ? 1 : 0) + (mine is not null ? 1 : 0) + (holder is not null ? 1 : 0);
            if (lm.Used - freed >= lm.Def.MaxCabs) { Refuse($"LM '{lm.Def.Id}' is full ({lm.Def.MaxCabs} cabs)"); return; }

            // Accepted: only now change anything.
            foreach (var c in replaced) { lm.Cabs.Remove(c); s.Cabs.TryRemove(c.Key, out _); }
            if (mine is not null) lm.Held.Remove(mine); // back from a drop: same seat, same "since"
            // This relay's LAN has one cab per seat (its seat guard): any other seat it was holding with this
            // number was for a cab that is not coming back. Without this, churn left "x (reconnecting)"
            // duplicates on the seat that counted as used for a minute.
            if (cab.Seat is int own) lm.Held.RemoveAll(h => h.Seat == own && SameRelay(h, s));
            if (stale is not null)
            {
                lm.Cabs.Remove(stale);
                stale.Session.Cabs.TryRemove(stale.Key, out _);
                _o.Debug($"relay '{s.Name}': cab {m.Key} replaces its own stale entry from an older connection");
            }
            if (holder is not null) { lm.Cabs.Remove(holder); evicted = holder; }
            lm.Cabs.Add(cab);
            s.Cabs[m.Key] = cab;
        }
        if (evicted is not null && evicted.Session.Cabs.TryRemove(evicted.Key, out _))
        {
            _o.Info($"LM '{lm.Def.Id}': seat {cab.Seat} taken over by relay '{s.Name}'; cab on '{evicted.Session.Name}' dropped (seatConflict = replace)");
            evicted.Session.Send(TunnelMessage.Data(TunnelType.CabRefused, Encoding.UTF8.GetBytes($"seat {cab.Seat} was taken over by a cab on '{s.Name}' (seatConflict = replace)"), evicted.Key));
        }
        _o.Info($"relay '{s.Name}': cab {m.Key} up ({m.Address}) on LM '{lm.Def.Id}'{(cab.Seat is int st ? $" seat {st}" : "")}{(sameAs is ushort was && was != m.Key ? $" (same cab as cab {was}, re-registered; cab {was} retired)" : "")}");
    }

    /// <summary>
    /// A web seat change (op "set") or status (op "status") for one relay, from the card server's seat-control client.
    /// The card server has already checked the card and that this relay is the card's paired relay. Here: the relay
    /// is online, answers seat commands, is on the LM the web showed, and the seat is free on that LM. Then the relay
    /// itself decides (setting on, file configured, cab closed) and changes its local file. On success the seat is
    /// held for that relay for <see cref="HubOptions.SeatChangeHoldMs"/> so nobody takes it before the cab boots.
    /// </summary>
    private async Task<SeatControlResult> SeatControlAsync(SeatControlRequest? req)
    {
        if (req is null || req.Op is not ("set" or "status") || string.IsNullOrWhiteSpace(req.Relay) || req.Relay.Length > 32)
            return new(false, Exvs2LmStandin.Seat.SeatStatus.Invalid, "bad seat control request");
        var name = TunnelConnection.Safe(req.Relay, 32);
        var target = _relays.Values.FirstOrDefault(o => !o.Closed && !o.IsControl && o.Lm is not null && string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase));
        if (target is null) return new(false, Exvs2LmStandin.Seat.SeatStatus.RelayOffline, "your relay is not connected to this hub (or has not joined an LM)");
        var lm = target.Lm!;
        if (!target.SeatCapable) return new(false, Exvs2LmStandin.Seat.SeatStatus.Unsupported, "your relay is too old for web seat changes; update it", lm.Def.Id);

        int? seat = null;
        if (req.Op == "set")
        {
            if (req.Seat is not int sn || sn is < 1 or > LmDefinition.MaxSeats) return new(false, Exvs2LmStandin.Seat.SeatStatus.Invalid, "seat must be 1-16", lm.Def.Id);
            seat = sn;
            if (!string.Equals(req.Lm, lm.Def.Id, StringComparison.Ordinal))
                return new(false, Exvs2LmStandin.Seat.SeatStatus.WrongLm, $"your relay is on LM '{lm.Def.Id}', not '{TunnelConnection.Safe(req.Lm ?? "", 32)}'", lm.Def.Id);
            lock (lm.Gate) { if (SeatBlocked(lm, target, sn) is { } blocked) return blocked with { RelayLm = lm.Def.Id }; }
        }

        var id = Guid.NewGuid().ToString("n");
        var done = new TaskCompletionSource<Exvs2LmStandin.Seat.SeatReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        _seatWaits[id] = (target, done);
        Exvs2LmStandin.Seat.SeatReport rep;
        try
        {
            target.Send(TunnelMessage.Data(TunnelType.SeatCommand, LmJson.Encode(new Exvs2LmStandin.Seat.SeatCommand(id, req.Op, seat, req.Code))));
            var first = await Task.WhenAny(done.Task, Task.Delay(_o.SeatCommandTimeoutMs, _cts.Token));
            if (first != done.Task) return new(false, Exvs2LmStandin.Seat.SeatStatus.Timeout, "your relay did not answer", lm.Def.Id);
            rep = await done.Task;
        }
        finally { _seatWaits.TryRemove(id, out _); }

        SeatControlResult From(bool ok, string status, string? msg, int? hold = null) =>
            new(ok, status, msg, lm.Def.Id, rep.Allow, rep.Configured, rep.CabSeat, rep.CabRunning, hold);

        if (req.Op == "status") return rep.Status == Exvs2LmStandin.Seat.SeatStatus.Status ? From(true, rep.Status, rep.Message) : From(false, rep.Status, rep.Message);
        if (rep.Status != Exvs2LmStandin.Seat.SeatStatus.Ok)
        {
            _o.Info($"relay '{target.Name}': web seat change to {seat} not made: {rep.Status}");
            return From(false, rep.Status, rep.Message);
        }
        lock (lm.Gate)
        {
            if (target.Lm != lm) return From(false, Exvs2LmStandin.Seat.SeatStatus.WrongLm, "your relay moved to another LM meanwhile; the cab's terminal number was set, pick the seat again there");
            if (SeatBlocked(lm, target, seat!.Value) is { } late)
                return From(false, late.Status, $"the cab's terminal number was set to {seat}, but the seat was taken meanwhile; pick another");
            lm.Held.RemoveAll(h => h.Reserved && SameRelay(h, target));
            if (_o.SeatChangeHoldMs > 0)
                lm.Held.Add(new HeldSeat(target.Name, target.RemoteIp, IPAddress.Any, (ushort)(48000 + seat.Value), seat, DateTime.UtcNow, NowMs + _o.SeatChangeHoldMs, Reserved: true));
        }
        _o.Info($"relay '{target.Name}': web seat change on LM '{lm.Def.Id}': cab set to seat {seat}; seat held for {_o.SeatChangeHoldMs / 1000} s");
        return From(true, Exvs2LmStandin.Seat.SeatStatus.Ok, rep.Message, _o.SeatChangeHoldMs / 1000);
    }

    /// <summary>Why <paramref name="seat"/> can't be given to <paramref name="target"/>'s cab, or null (under lm.Gate).
    /// Stricter than CabUp on isolated LMs, like the web and the launcher: a seat number used by any home is not offered.</summary>
    private SeatControlResult? SeatBlocked(LmRuntime lm, RelaySession target, int seat)
    {
        Prune(lm);
        if (lm.Cabs.FirstOrDefault(c => c.Seat == seat) is { } c)
            return new(false, Exvs2LmStandin.Seat.SeatStatus.SeatTaken, SameRelay(c.Session, target) ? $"one of your cabs is already on seat {seat}" : $"seat {seat} is taken");
        if (lm.Held.FirstOrDefault(h => h.Seat == seat && !SameRelay(h, target)) is not null)
            return new(false, Exvs2LmStandin.Seat.SeatStatus.SeatHeld, $"seat {seat} is held for a cab that may come back");
        var mineReserved = lm.Held.Count(h => h.Reserved && SameRelay(h, target));
        var ownOnSeat = lm.Held.Any(h => h.Seat == seat && SameRelay(h, target)) ? 1 : 0;
        if (lm.Used - Math.Max(mineReserved, ownOnSeat) >= lm.Def.MaxCabs) return new(false, Exvs2LmStandin.Seat.SeatStatus.LmFull, $"LM '{lm.Def.Id}' is full ({lm.Def.MaxCabs} cabs)");
        return null;
    }

    private void Deliver(RelaySession s, HubCab from, LmOutbound o)
    {
        if (o.ToOthers)
        {
            var lm = s.Lm;
            List<HubCab> targets;
            if (lm is not null && lm.Def.Sharing == LmSharing.SharedExperimental)
                lock (lm.Gate) targets = lm.Cabs.Where(c => !ReferenceEquals(c, from)).ToList();
            else
                targets = s.Cabs.Values.Where(c => c.Key != from.Key).ToList();
            foreach (var other in targets)
            {
                // [2026-12-16] A cab's clock list comes from its relay, which already gave it to that relay's own cabs.
                if (o.Kind == 4 && ReferenceEquals(other.Session, s)) continue;
                var p = ReferenceEquals(other.Session, s) ? o.Payload : RewriteLmId(o.Payload, from.App.LmId, other.App.LmId);
                other.Session.Send(TunnelMessage.App(other.Key, o.Kind, ForCab(other, o.Kind, p)));
            }
            return;
        }

        var msg = TunnelMessage.App(from.Key, o.Kind, ForCab(from, o.Kind, o.Payload));
        if (o.DelayMs <= 0) { s.Send(msg); return; }
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(o.DelayMs, _cts.Token); } catch { return; }
            if (s.Cabs.TryGetValue(from.Key, out var still) && ReferenceEquals(still, from)) s.Send(msg);
        });
    }

    /// <summary>
    /// [2026-12-07, EXPERIMENTAL] On a shared LM with <c>"peerAddress": "public-experimental"</c>, a cab is told where
    /// the other homes' cabs are at their home's internet address (<see cref="HubOptions.PublicAddressOf"/> of the
    /// address their relay connects from) and their game port, instead of their LAN address (ULG 3 and the 9r terminal
    /// table, see <see cref="Exvs2LmStandin.Lm.PeerAddressRewrite"/>). Cabs of the same home, and every other LM, are
    /// unchanged. The game port is assumed open on that home's router at the same number (Client router port mapping).
    /// </summary>
    private byte[] ForCab(HubCab to, byte kind, byte[] payload)
    {
        if (to.Session.Lm is not { } lm || lm.Def.Sharing != LmSharing.SharedExperimental || lm.Def.PeerAddress == PeerAddressMode.Lan)
            return payload;
        if (lm.Def.PeerAddress == PeerAddressMode.Virtual)
        {
            List<HubCab> all;
            lock (lm.Gate) all = lm.Cabs.ToList();
            return Exvs2LmStandin.Lm.PeerAddressRewrite.Apply(kind, payload, (ip, port) =>
            {
                var c = all.FirstOrDefault(c => c.Port == port && c.Ip.Equals(ip));
                if (c is null || SameRelay(c.Session, to.Session)) return null;
                return Exvs2LmStandin.Lm.PeerAddressRewrite.VirtualAddress(c.Seat ?? Exvs2LmStandin.Session.SeatGuard.SeatOf(port) ?? 0, c.Ip) is { } v ? new IPEndPoint(v, port) : null;
            });
        }
        List<HubCab> cabs;
        lock (lm.Gate) cabs = lm.Cabs.ToList();
        return Exvs2LmStandin.Lm.PeerAddressRewrite.Apply(kind, payload, (ip, port) =>
        {
            // The address the cab gave in its ULG 9 is the one its relay sees it at; seats (ports) are unique on a shared LM.
            var c = cabs.FirstOrDefault(c => c.Port == port && c.Ip.Equals(ip));
            if (c is null || SameRelay(c.Session, to.Session)) return null;
            if (_o.PublicAddressOf(c.Session.RemoteIp) is not { } pub)
            {
                if (_noPublic.TryAdd(c.Session.Name, 0)) _o.Info($"relay '{c.Session.Name}': no internet address to show its cabs at (tunnel or private address); other homes get its LAN address");
                return null;
            }
            return new IPEndPoint(pub, c.Port);
        });
    }

    private readonly ConcurrentDictionary<string, byte> _noPublic = new();

    /// <summary>
    /// A relayed update names the sender's LM (derived from the sender relay's LAN IP). A cab on
    /// another relay knows its LM by its own relay's IP, so every 4-byte-aligned copy of the
    /// sender's LM id (after the 8-byte header) becomes the receiver's.
    /// </summary>
    public static byte[] RewriteLmId(byte[] payload, uint fromLmId, uint toLmId)
    {
        if (fromLmId == toLmId) return payload;
        var r = (byte[])payload.Clone();
        for (var off = 8; off + 4 <= r.Length; off += 4)
            if (BinaryPrimitives.ReadUInt32LittleEndian(r.AsSpan(off)) == fromLmId) BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(off), toLmId);
        return r;
    }

    public async ValueTask DisposeAsync()
    {
        // Before the cancel: live cabs are still seated, and that is what the next run should hold.
        SaveSeatState(force: true);
        _cts.Cancel();
        if (_saver is not null) { try { await _saver; } catch { } }
        _listener.Stop();
        if (_accept is not null) { try { await _accept; } catch { } }
    }
}
