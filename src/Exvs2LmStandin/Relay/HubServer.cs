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
    public int AuthTimeoutMs { get; init; } = 10_000;
    /// <summary>A relay that drops (crash, network blip, tunnel stall) keeps its cabs' seats this long,
    /// so the same relay coming back gets them again and nobody else takes them meanwhile.</summary>
    public int SeatHoldMs { get; init; } = 60_000;
    /// <summary>Test aid: extra round-trip time added on the hub (half each way).</summary>
    public int InjectRttMs { get; init; }
    public int InjectJitterMs { get; init; }
    public string? Serial { get; init; }
    public Func<DateTimeOffset>? Now { get; init; }
    public Action<string> Info { get; init; } = _ => { };
    public Action<string> Debug { get; init; } = _ => { };
}

public static class RelayDefaults
{
    public const int HubPort = 48100;
    public const int PingIntervalMs = 2000;
    public const int DeadAfterMs = 15_000;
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
    private readonly Dictionary<string, LmRuntime> _lms;
    private int _nextId;
    private Task? _accept;

    public HubServer(HubOptions options)
    {
        _o = options;
        _listener = new TcpListener(options.Listen);
        _lms = options.Catalog.Lms.ToDictionary(l => l.Id, l => new LmRuntime(l));
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public int RelayCount => _relays.Count;
    public int CabCount => _relays.Values.Sum(r => r.Cabs.Count);
    public int CabsOn(string lmId) { var lm = _lms[lmId]; lock (lm.Gate) return lm.Cabs.Count; }
    /// <summary>Seats held for relays that dropped and may come back (test aid).</summary>
    public int HeldOn(string lmId) { var lm = _lms[lmId]; lock (lm.Gate) { Prune(lm); return lm.Held.Count; } }
    private long NowMs => Environment.TickCount64;

    public void Start()
    {
        _listener.Start();
        _accept = Task.Run(AcceptLoop);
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

    private async Task HandleAsync(TcpClient tcp)
    {
        var remote = tcp.Client.RemoteEndPoint?.ToString() ?? "?";
        tcp.NoDelay = true;
        if (_relays.Count >= _o.MaxRelays) { _o.Info($"relay refused from {remote}: hub full ({_o.MaxRelays})"); tcp.Dispose(); return; }
        TunnelConnection conn;
        using (var auth = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
        {
            auth.CancelAfter(_o.AuthTimeoutMs);
            try { conn = await TunnelConnection.AcceptAsServerAsync(tcp.GetStream(), _o.TokenFor, auth.Token); }
            catch (Exception ex)
            {
                _o.Info($"relay from {remote} not accepted: {(ex is OperationCanceledException ? "handshake timed out" : ex.Message)}");
                tcp.Dispose();
                return;
            }
        }

        var id = Interlocked.Increment(ref _nextId);
        var name = TunnelConnection.Safe(conn.RelayId);
        await using var outLine = new DelayLine(_o.InjectRttMs / 2, _o.InjectJitterMs / 2);
        await using var inLine = new DelayLine(_o.InjectRttMs - _o.InjectRttMs / 2, _o.InjectJitterMs - _o.InjectJitterMs / 2);
        var session = new RelaySession(name, conn, outLine, _o.AllowedLmsFor(conn.RelayId), _cts.Token);
        _relays[id] = session;
        session.Remote = remote;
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
        /// <summary>The cab's own seat 1-16 (session port 48000 + seat), null for other ports.</summary>
        public int? Seat { get; } = Exvs2LmStandin.Session.SeatGuard.SeatOf(port);
        public DateTime SinceUtc { get; } = since ?? DateTime.UtcNow;
    }

    /// <summary>A seat kept for a cab whose relay dropped; only that relay (same name, same cab address) can take it back.</summary>
    private sealed record HeldSeat(string Relay, IPAddress Ip, ushort Port, int? Seat, DateTime SinceUtc, long UntilMs);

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
        /// <summary>"connected" was logged (on JOIN or relay info); list-only sessions log one line at the end.</summary>
        public bool Announced { get; set; }
        public bool Listed { get; set; }
        public ConcurrentDictionary<ushort, HubCab> Cabs { get; } = new();
        public volatile bool Closed;

        public void Send(TunnelMessage m) => outLine.Post(async () => { if (!Closed) await conn.SendAsync(m, ct); });
    }

    private bool MayUse(RelaySession s, LmDefinition lm) => s.Allowed is null || s.Allowed.Contains(lm.Id);

    private void Process(RelaySession s, TunnelMessage m)
    {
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
                    _o.Info($"relay '{s.Name}': cab {m.Key} down");
                }
                break;
            case TunnelType.App:
            {
                if (!s.Cabs.TryGetValue(m.Key, out var cab)) { _o.Debug($"relay '{s.Name}': message for unknown cab {m.Key}"); break; }
                var outs = cab.App.Handle(m.Kind, m.Payload!, out var ev, out var ulgId);
                if (ev is CabEvent.CardInserted) _o.Info($"relay '{s.Name}': cab {m.Key} card inserted");
                else if (ev is CabEvent.ExitSave) _o.Info($"relay '{s.Name}': cab {m.Key} test menu Exit & Save");
                else if (ev is CabEvent.Unanswered) _o.Debug($"relay '{s.Name}': cab {m.Key} ULG {ulgId} not answered");
                foreach (var o in outs) Deliver(s, cab, o);
                break;
            }
            case TunnelType.Resync:
            {
                // A cab this hub has not seen boot (hub restarted, or the cab booted while the hub was away):
                // its relay replays the last hello / terminal / status / card so the LM state matches. The cab
                // already had its answers, so nothing is sent back and nothing fans out.
                if (!s.Cabs.TryGetValue(m.Key, out var cab)) { _o.Debug($"relay '{s.Name}': resync for unknown cab {m.Key}"); break; }
                cab.App.Handle(m.Kind, m.Payload!, out var ev, out _);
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
                    .Concat(lm.Held.Select(h => new SeatInfo(h.Seat, h.Relay + " (reconnecting)", h.SinceUtc)))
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
        var wanted = string.IsNullOrEmpty(req.Lm) ? _o.Catalog.DefaultId : req.Lm;
        string? error = null;
        _lms.TryGetValue(wanted, out var lm);
        // Unknown, not allowed and private-without-the-right-code all read "no such LM" for private ones,
        // so codes can't be probed for LM names; public LMs say exactly what is wrong.
        if (lm is null) error = $"no LM called '{TunnelConnection.Safe(wanted)}' on this hub";
        else if (!MayUse(s, lm.Def)) error = lm.Def.Public ? $"this relay's token may not join '{lm.Def.Id}'" : $"no LM called '{TunnelConnection.Safe(wanted)}' on this hub (or wrong join code)";
        else if (!lm.Def.CodeMatches(req.Code)) error = $"no LM called '{TunnelConnection.Safe(wanted)}' on this hub (or wrong join code)";
        else
        {
            lock (lm.Gate)
            {
                Prune(lm);
                var others = lm.Cabs.Count + lm.Held.Count(h => h.Relay != s.Name); // its own held seats are waiting for it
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

        if (!ReferenceEquals(s.Lm, lm)) Leave(s);
        lock (lm!.Gate) lm.Relays.Add(s);
        s.Lm = lm;
        var shared = lm.Def.Sharing == LmSharing.SharedExperimental;
        _o.Info($"relay '{s.Name}' joined LM '{lm.Def.Id}' ({lm.Def.Name}){(shared ? " [shared, experimental]" : "")}");
        s.Send(TunnelMessage.Data(TunnelType.JoinResult, LmJson.Encode(new JoinResult(true, lm.Def.Id, lm.Def.Name, null, lm.Def.Group, shared))));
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
            if (holdSeats && lm is not null && _o.SeatHoldMs > 0)
                lock (lm.Gate) { lm.Held.Add(new HeldSeat(s.Name, c.Ip, c.Port, c.Seat, c.SinceUtc, NowMs + _o.SeatHoldMs)); held++; }
        }
        if (held > 0) _o.Info($"relay '{s.Name}' dropped: holding its {held} seat(s) on LM '{lm!.Def.Id}' for {_o.SeatHoldMs / 1000} s");
        if (lm is null) return;
        lock (lm.Gate) lm.Relays.Remove(s);
        s.Lm = null;
    }

    private static void FreeSeat(HubCab c)
    {
        var lm = c.Session.Lm;
        if (lm is null) return;
        lock (lm.Gate) lm.Cabs.Remove(c);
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
        if (s.Cabs.TryRemove(m.Key, out var old)) FreeSeat(old);
        if (s.Cabs.Count >= _o.MaxCabsPerRelay) { Refuse("too many cabs on this relay"); return; }

        var shared = lm.Def.Sharing == LmSharing.SharedExperimental;
        HeldSeat? mine;
        lock (lm.Gate)
        {
            Prune(lm);
            mine = lm.Held.FirstOrDefault(h => h.Relay == s.Name && h.Ip.Equals(m.Address) && h.Port == m.Port);
            if (mine is not null) lm.Held.Remove(mine); // back from a drop: same seat, same "since"
        }
        var cab = new HubCab(m.Key, m.Address!, m.Port, new LmApplication(s.LanIp, 48000, lm.Def.Serial ?? _o.Serial, _o.Now), s, mine?.SinceUtc);
        HubCab? evicted = null;
        lock (lm.Gate)
        {
            // The same relay reconnected before the hub noticed its old connection died (tunnel stall):
            // the old entry for this very cab is stale, so it gives way instead of blocking its own seat.
            var stale = lm.Cabs.FirstOrDefault(c => !ReferenceEquals(c.Session, s) && c.Session.Name == s.Name && c.Ip.Equals(cab.Ip) && c.Port == cab.Port);
            if (stale is not null)
            {
                lm.Cabs.Remove(stale);
                stale.Session.Cabs.TryRemove(stale.Key, out _);
                _o.Debug($"relay '{s.Name}': cab {m.Key} replaces its own stale entry from an older connection");
            }
            var heldBy = shared && cab.Seat is int hs ? lm.Held.FirstOrDefault(h => h.Seat == hs && h.Relay != s.Name) : null;
            if (heldBy is not null)
            {
                Refuse($"seat {cab.Seat} on shared LM '{lm.Def.Id}' is held for a cab on '{heldBy.Relay}' that dropped and may come back (up to {_o.SeatHoldMs / 1000} s)");
                if (mine is not null) lm.Held.Add(mine);
                return;
            }
            // One store across relays: a second cab with the same seat number would collide in every
            // cab's terminal table. Same relay = its own LAN, where the relay already guards the seat.
            var holder = shared && cab.Seat is int seat ? lm.Cabs.FirstOrDefault(c => c.Seat == seat && !ReferenceEquals(c.Session, s)) : null;
            if (holder is not null && lm.Def.SeatConflict == Exvs2LmStandin.Session.SeatConflictPolicy.Keep)
            {
                Refuse($"seat {cab.Seat} on shared LM '{lm.Def.Id}' is already used by a cab on '{holder.Session.Name}' (since {holder.SinceUtc:HH:mm} UTC); keeping that cab. Give this cab another seat number");
                return;
            }
            if (holder is not null) { lm.Cabs.Remove(holder); evicted = holder; }
            if (lm.Used >= lm.Def.MaxCabs) { Refuse($"LM '{lm.Def.Id}' is full ({lm.Def.MaxCabs} cabs)"); if (evicted is not null) lm.Cabs.Add(evicted); return; }
            lm.Cabs.Add(cab);
        }
        if (evicted is not null && evicted.Session.Cabs.TryRemove(evicted.Key, out _))
        {
            _o.Info($"LM '{lm.Def.Id}': seat {cab.Seat} taken over by relay '{s.Name}'; cab on '{evicted.Session.Name}' dropped (seatConflict = replace)");
            evicted.Session.Send(TunnelMessage.Data(TunnelType.CabRefused, Encoding.UTF8.GetBytes($"seat {cab.Seat} was taken over by a cab on '{s.Name}' (seatConflict = replace)"), evicted.Key));
        }
        s.Cabs[m.Key] = cab;
        _o.Info($"relay '{s.Name}': cab {m.Key} up ({m.Address}) on LM '{lm.Def.Id}'{(cab.Seat is int st ? $" seat {st}" : "")}");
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
                var p = ReferenceEquals(other.Session, s) ? o.Payload : RewriteLmId(o.Payload, from.App.LmId, other.App.LmId);
                other.Session.Send(TunnelMessage.App(other.Key, o.Kind, p));
            }
            return;
        }

        var msg = TunnelMessage.App(from.Key, o.Kind, o.Payload);
        if (o.DelayMs <= 0) { s.Send(msg); return; }
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(o.DelayMs, _cts.Token); } catch { return; }
            if (s.Cabs.TryGetValue(from.Key, out var still) && ReferenceEquals(still, from)) s.Send(msg);
        });
    }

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
        _cts.Cancel();
        _listener.Stop();
        if (_accept is not null) { try { await _accept; } catch { } }
    }
}
