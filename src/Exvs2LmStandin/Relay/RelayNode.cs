using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Exvs2LmStandin.Discovery;
using Exvs2LmStandin.Lm;

namespace Exvs2LmStandin.Relay;

public sealed class RelayOptions
{
    /// <summary>This PC's LAN IP: the LM address the cabs see.</summary>
    public required IPAddress LanIp { get; init; }
    public required string HubHost { get; init; }
    public int HubPort { get; init; } = RelayDefaults.HubPort;
    public required string RelayId { get; init; }
    /// <summary>Shared secret for this relay. Never logged.</summary>
    public byte[] Token { get; init; } = Array.Empty<byte>();
    /// <summary>[2026-11-20] Card sign-in instead of <see cref="Token"/>: called before every connection to the hub
    /// (so each reconnect gets a fresh pass). Null = token sign-in.</summary>
    public Func<CancellationToken, Task<CardCredential>>? CardAuth { get; init; }
    public ushort DiscoveryPort { get; init; } = 49000;
    /// <summary>Single IP: one cab on this PC uses <see cref="LanIp"/> too and holds LanIp:DiscoveryPort itself.
    /// Windows: discovery listens on 0.0.0.0 (SO_REUSEADDR, like the official LM), so the cab keeps its own bind.
    /// Replies and announces go out from LanIp on a free port. No extra address, no admin.</summary>
    public bool SharedHost { get; init; }
    /// <summary>Single IP on Linux (Wine/Proton): never bind DiscoveryPort; listen here instead. The cab's hook
    /// (xinput-hook.ini LmDiscoveryAltPort) sends a copy of its discovery broadcast to this port. 0 = off.</summary>
    public ushort DiscoveryAltPort { get; init; }
    public int Seats { get; init; } = 16;
    /// <summary>0 = any free port (tests only; real cabs need 48000).</summary>
    public ushort SessionPort { get; init; } = 48000;
    /// <summary>Answer discovery and broadcast announces. Off in loopback tests.</summary>
    public bool Discovery { get; init; } = true;
    public int AnnounceIntervalMs { get; init; } = 5000;
    /// <summary>[2026-11-25 one LM per cab] Send the periodic LM announce straight to the <see cref="AllowedCabs"/>
    /// (unicast, same ports) instead of broadcasting it. Several stand-in LMs on one PC/LAN each serve one cab this way:
    /// a cab never hears another LM's announce (two LMs heard = error 21-11). Ignored while <see cref="AllowedCabs"/> is
    /// empty (then the announce is broadcast as before). Default off.</summary>
    public bool AnnounceToAllowedCabsOnly { get; init; }
    public uint Group { get; init; } = 3;
    /// <summary>Local/fallback LM serial (12 ASCII letters/digits). Null keeps the existing blank serial.</summary>
    public string? Serial { get; init; }
    /// <summary>Operator settings the built-in (local/fallback) LM sends at cab boot. Null = captured template.
    /// While the hub is up, the hub's LM answers boot info with its own settings.</summary>
    public Exvs2LmStandin.Lm.LmBootSettings? LmSettings { get; init; }
    /// <summary>Answer from the built-in LM while the hub is unreachable, so cabs still boot.</summary>
    public bool LocalFallback { get; init; } = true;
    /// <summary>Answer clock-sync (kind 4) here: it carries timestamps, so it must not wait for the internet.</summary>
    public bool LocalClock { get; init; } = true;
    /// <summary>[2026-11-25 22:10 PT] With peer sync on, the built-in LM tells the local cabs about each other only after
    /// each one finished registering (ULG 22), see LmBootResponder.AnnounceAfterBoot. False = the official LM's mesh during
    /// boot, which black-screened cabs 2-4 live (16:43, 21:53, 22:06 PT).</summary>
    public bool PeerSyncAfterBoot { get; init; } = true;
    /// <summary>Save the replays cabs send after each match (ULG 24/25/26) into this game folder's 29/replay_store,
    /// like the real LM does in its own folder. Answered here even while relaying (a hub can't write this PC's files).
    /// Null/blank = off: the offers go unanswered as before and the cab keeps going.</summary>
    /// <summary>[2026-11-24] Folder for the payload-free LM traffic journal (lm-traffic-YYYYMMDD.jsonl, see
    /// <see cref="LmTrafficJournal"/>). Null = off.</summary>
    public string? TrafficLogDir { get; init; }
    public string? ReplayFolder { get; init; }
    /// <summary>Where the previous replay_list.json is copied before each change (null = no copies).</summary>
    public string? ReplayBackupDir { get; init; }
    /// <summary>[2026-11-24] Where a received body that isn't recognised as a replay is kept (at most 20; null = not kept).</summary>
    public string? ReplayRejectDir { get; init; }
    /// <summary>Told after each received replay is written (or not), off the network thread.</summary>
    public Action<Exvs2LmStandin.Replays.ReplaySaveResult>? ReplaySaved { get; init; }
    /// <summary>[EXV-51] If set, after a cab's session comes up the node offers this stored replay
    /// (ULG 24 role 2) and, if the cab asks (ULG 25), sends it in ULG 26 chunks. Bytes are the svd1
    /// body (a saved .bin after unwrap). Null = don't offer. The 25/26 send path is inferred; see
    /// <see cref="Exvs2LmStandin.Replays.ReplayWatch"/>.</summary>
    public byte[]? WatchReplayBody { get; init; }
    /// <summary>Wait after the cab is up before sending the watch offer (default 5 s, like the official LM's post-upload offer).</summary>
    public int WatchOfferAfterMs { get; init; } = Exvs2LmStandin.Replays.ReplayWatch.DefaultOfferAfterMs;
    /// <summary>Test aid: extra round-trip time to the hub (half each way).</summary>
    public int InjectRttMs { get; init; }
    public int InjectJitterMs { get; init; }
    public double TickMs { get; init; } = 1000.0 / 60;
    public int IdleSeconds { get; init; } = RelayDefaults.IdleSeconds;
    /// <summary>After a quiet cab is dropped, keep its seat this long for the same cab (matches the hub hold).</summary>
    public int IdleHoldMs { get; init; } = RelayDefaults.SeatHoldMs;
    /// <summary>Local address for the hub connection (multi-homed hosts; tests). Null: any.</summary>
    public IPAddress? HubLocalAddress { get; init; }
    /// <summary>Named LM to join on the hub (null = the hub's default).</summary>
    public string? Lm { get; init; }
    /// <summary>Join code for a private LM. Never logged.</summary>
    public string? LmCode { get; init; }
    /// <summary>Wait before retrying after the hub refused the join (missing, full, wrong code).</summary>
    public int JoinRetryMs { get; init; } = 30_000;
    /// <summary>Second cab on a seat a live cab holds (on this LAN): keep the first (default) or let the newcomer take over.</summary>
    public Exvs2LmStandin.Session.SeatConflictPolicy SeatConflict { get; init; } = Exvs2LmStandin.Session.SeatConflictPolicy.Keep;
    public CabAllowList AllowedCabs { get; init; } = new();
    /// <summary>Web seat change: allowed (default off) and which testmode_pcb.json. The relay always answers status.</summary>
    public Exvs2LmStandin.Seat.SeatChangeOptions SeatChange { get; init; } = new();
    /// <summary>Test aid: replaces the "is the cab running" check.</summary>
    public Exvs2LmStandin.Seat.ICabRunningCheck? CabRunningCheck { get; init; }
    /// <summary>[2026-11-18] JSON file of connection + quality badges for the card server player list. Empty = off.</summary>
    public string? LinkStatusFile { get; init; }
    /// <summary>Give up on a quiet hub connection after this long (no messages in either direction we can see).</summary>
    public int DeadAfterMs { get; init; } = RelayDefaults.DeadAfterMs;
    /// <summary>First wait after the hub drops, in ms. Doubles each try up to <see cref="HubRetryMaxMs"/>.</summary>
    public int HubRetryMinMs { get; init; } = 10_000;
    /// <summary>Ceiling for the reconnect wait (~5 min by default).</summary>
    public int HubRetryMaxMs { get; init; } = 300_000;
    /// <summary>While the hub is down, log one summary at most this often (~5 min by default).</summary>
    public int HubRetrySummaryMs { get; init; } = 300_000;
    /// <summary>Jitter fraction on the reconnect wait (0.2 = ±20%). 0 = no jitter (tests).</summary>
    public double HubRetryJitter { get; init; } = 0.2;
    public Action<string> Info { get; init; } = _ => { };
    public Action<string> Warn { get; init; } = _ => { };
    public Action<string> Debug { get; init; } = _ => { };
}

/// <summary>
/// The local half of the LM relay, on the player's LAN. It answers discovery with its own LAN
/// IP, runs each cab's session link here (accept, acks, 60 Hz ping/pong, resends,
/// fragments), answers clock sync locally, and sends whole LM application messages through one
/// authenticated, encrypted TCP connection to the hub. The hub's replies are sent to the cab
/// reliably. While the hub is down it can answer from its built-in LM (LocalFallback).
/// </summary>
public sealed class LmJoinException(string message) : Exception(message);

public sealed class RelayNode : IAsyncDisposable
{
    private sealed class RelayCab
    {
        public required CabLink Link { get; init; }
        public ushort Key { get; set; }
        public bool Up { get; set; }
        public required LmApplication Local { get; set; }
        /// <summary>The hub gave this cab no seat: answer it locally.</summary>
        public bool Refused { get; set; }
        /// <summary>Sent to the hub but not answered yet; replayed locally if the hub refuses the cab.</summary>
        public List<(byte Kind, byte[] Payload)> Unanswered { get; } = new();
        /// <summary>Last state-bearing message per resync slot (see LmApplication.ResyncSlot), replayed to a new hub.</summary>
        public SortedDictionary<int, (byte Kind, byte[] Payload)> Last { get; } = new();
        /// <summary>Why the hub last refused this cab (warn once per reason).</summary>
        public string? RefusedWhy { get; set; }
        /// <summary>Asked the hub for a seat again after a refusal; log when it answers.</summary>
        public bool Retrying { get; set; }
        /// <summary>The key this cab had before its link reset: told to the hub as down only after the cab
        /// is up again under its new key, so its seat is never free in between.</summary>
        public ushort? StaleKey { get; set; }
        /// <summary>The cab said Exit &amp; Save (ctl 3) since its last hello: the LM already told the others it left.</summary>
        public bool ExitSaid { get; set; }
        /// <summary>Its terminal id from the last hello (+28); 0 before.</summary>
        public uint TerminalId { get; set; }
    }

    /// <summary>CabUp plus the cab's remembered state, for a hub that has not seen it (call under _lock).</summary>
    private static List<TunnelMessage> Announce(RelayCab cab)
    {
        var l = new List<TunnelMessage> { TunnelMessage.CabUp(cab.Key, cab.Link.Peer.Address, (ushort)cab.Link.Peer.Port) };
        foreach (var (kind, p) in cab.Last.Values) l.Add(new TunnelMessage(TunnelType.Resync, cab.Key, Kind: kind, Payload: p));
        return l;
    }

    /// <summary>Asks the hub again for a seat for every refused cab (a seat may have freed up).</summary>
    private void RetryRefused()
    {
        var msgs = new List<TunnelMessage>();
        lock (_lock)
        {
            if (_tunnel is null) return;
            foreach (var cab in _byKey.Values.Where(c => c.Refused))
            {
                cab.Refused = false; cab.Retrying = true; cab.Unanswered.Clear();
                msgs.AddRange(Announce(cab));
            }
        }
        foreach (var m in msgs) SendToHub(m);
    }

    private readonly RelayOptions _o;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _lock = new();
    private readonly Dictionary<string, RelayCab> _cabs = new();
    private readonly Dictionary<ushort, RelayCab> _byKey = new();
    private readonly List<(ushort Key, byte Kind, byte[] Payload)> _pending = new();
    private readonly List<(ushort Port, UdpClient Socket)> _sockets = new();
    private readonly List<Task> _tasks = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DiscoveryService _discovery;
    private UdpClient? _session;
    private UdpClient? _discoverySocket;
    private TunnelConnection? _tunnel;
    /// <summary>Canceled when the current hub connection is dropped, so in-flight sends do not hang the next reconnect.</summary>
    private CancellationTokenSource? _tunnelCts;
    private DelayLine? _toHub;
    private DelayLine? _fromHub;
    private ushort _nextKey;
    private readonly Dictionary<IPAddress, long> _otherLmWarned = new();
    private readonly Dictionary<string, long> _seatWarned = new();
    private Exvs2LmStandin.Session.SeatGuard _seats = null!;
    /// <summary>The seat each cab (by session endpoint) last said it has, and how sure: 2 = a terminal index (discovery
    /// announce, ULG 9), 1 = its cab id. Wins over the session port, which only shows the seat the game started with.</summary>
    private readonly Dictionary<string, (int Seat, int Rank)> _announcedSeat = new();
    /// <summary>CabDown messages delayed after an idle drop so the hub keeps the seat for the same cab (IdleHoldMs).</summary>
    private readonly List<(ushort Key, IPAddress Ip, ushort Port, long DueMs)> _idleDowns = new();

    public RelayNode(RelayOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.TrafficLogDir)) _journal = new LmTrafficJournal(options.TrafficLogDir!);
        _o = options;
        // Always track local cabs so a joining cab can be sent id 3 for the ones already here, even if peerSync is off.
        _localTerminals = LmApplication.NewTrackingHub();
        _discovery = new DiscoveryService(options.LanIp, options.DiscoveryPort, 48000, options.Group) { AllowedCabs = options.AllowedCabs };
        _seats = new Exvs2LmStandin.Session.SeatGuard(options.SeatConflict);
        SeatChanger = new Exvs2LmStandin.Seat.SeatChanger(options.SeatChange,
            options.CabRunningCheck ?? new Exvs2LmStandin.Seat.DefaultCabRunningCheck(LiveLinksOnSeat));
        if (!string.IsNullOrWhiteSpace(options.ReplayFolder))
        {
            var writer = new Exvs2LmStandin.Replays.ReplayStoreWriter(options.ReplayFolder) { BackupDir = options.ReplayBackupDir, RejectDir = options.ReplayRejectDir };
            _replays = new Exvs2LmStandin.Replays.ReplayReceiver
            {
                Info = options.Info,
                Warn = options.Warn,
                Completed = up => _ = Task.Run(() => SaveReplay(writer, up)),
            };
        }
        if (options.WatchReplayBody is { Length: > 0 } watchBody)
        {
            _watch = new Exvs2LmStandin.Replays.ReplayWatch(watchBody, options.WatchOfferAfterMs)
            {
                Info = options.Info,
                Warn = options.Warn,
            };
        }
    }

    private readonly Exvs2LmStandin.Replays.ReplayReceiver? _replays;
    private readonly Exvs2LmStandin.Replays.ReplayWatch? _watch;
    private readonly LmTrafficJournal? _journal;
    private readonly HashSet<string> _unansweredSaid = new();
    /// <summary>Lines written to the traffic journal (tests).</summary>
    public long JournalLines => _journal?.Lines ?? 0;
    /// <summary>Replays received and written since start (tests, status).</summary>
    public int ReplaysSaved => Volatile.Read(ref _replaysSaved);
    private int _replaysSaved;

    private void SaveReplay(Exvs2LmStandin.Replays.ReplayStoreWriter writer, Exvs2LmStandin.Replays.ReplayUpload up)
    {
        Exvs2LmStandin.Replays.ReplaySaveResult r;
        try { r = writer.Save(up.Body); }
        catch (Exception ex) { r = new Exvs2LmStandin.Replays.ReplaySaveResult(false, null, false, "replay not saved: " + ex.Message); }
        if (r.Saved) { Interlocked.Increment(ref _replaysSaved); _o.Info($"terminal {up.Terminal}: {r.Message}"); }
        else _o.Warn($"terminal {up.Terminal}: {r.Message}");
        try { _o.ReplaySaved?.Invoke(r); } catch { }
    }

    /// <summary>The web seat change handler (setting, file, cab-running check).</summary>
    public Exvs2LmStandin.Seat.SeatChanger SeatChanger { get; }
    /// <summary>The hub said it takes seat reports (JoinResult.seatControl).</summary>
    public bool HubSeatControl { get; private set; }

    private IReadOnlyList<IPAddress> LiveLinksOnSeat(int seat)
    {
        lock (_lock)
            return _cabs.Values.Where(c => c.Link.IsEstablished && SeatFor(c.Link.Peer) == seat)
                .Select(c => c.Link.Peer.Address.IsIPv4MappedToIPv6 ? c.Link.Peer.Address.MapToIPv4() : c.Link.Peer.Address).ToList();
    }

    /// <summary>Seats taken on this LAN right now (1-16), with the cab holding each.</summary>
    public IReadOnlyList<Exvs2LmStandin.Session.SeatHolder> TakenSeats => _seats.Snapshot();

    private static IPAddress Norm(IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;

    private static string EpKey(IPEndPoint ep) => new IPEndPoint(Norm(ep.Address), ep.Port).ToString();

    /// <summary>The cab's seat: what it last announced (terminal index, else cab id), else its session port.</summary>
    private int? SeatFor(IPEndPoint cab)
    {
        lock (_announcedSeat) if (_announcedSeat.TryGetValue(EpKey(cab), out var s)) return s.Seat;
        return Exvs2LmStandin.Session.SeatGuard.SeatOf(cab);
    }

    /// <summary>Remembers the seat a cab announced (a terminal index always counts; a cab id only while no index is
    /// known). True when the cab's seat changed.</summary>
    private bool LearnSeat(IPEndPoint cab, int seat, int rank)
    {
        lock (_announcedSeat)
        {
            var key = EpKey(cab);
            if (_announcedSeat.TryGetValue(key, out var was) && (was.Rank > rank || was.Seat == seat))
            {
                if (was.Seat == seat && rank > was.Rank) _announcedSeat[key] = (seat, rank);
                return false;
            }
            var before = was.Rank > 0 ? was.Seat : Exvs2LmStandin.Session.SeatGuard.SeatOf(cab);
            _announcedSeat[key] = (seat, rank);
            return before != seat;
        }
    }

    /// <summary>Seat check for a cab endpoint. False = ignore it (another live cab holds the seat). Logs once a minute per seat and cab.</summary>
    private bool SeatAllows(IPEndPoint cab, bool claim) => SeatAllows(cab, SeatFor(cab), claim);

    private bool SeatAllows(IPEndPoint cab, int? seat, bool claim)
    {
        var d = claim ? _seats.Claim(cab, seat, Now) : _seats.Peek(cab, seat, Now);
        if (d.Verdict == Exvs2LmStandin.Session.SeatVerdict.Allow || d.Holder is null) return true;
        if (d.Verdict == Exvs2LmStandin.Session.SeatVerdict.Refuse)
        {
            var key = $"{d.Seat}:{cab.Address}";
            lock (_seatWarned)
            {
                if (_seatWarned.TryGetValue(key, out var at) && Now - at < 60_000) return false;
                _seatWarned[key] = Now;
            }
            _o.Warn(SeatRefusedText(cab, d));
            return false;
        }
        if (!claim) return true;
        TunnelMessage? down = null;
        lock (_lock)
        {
            if (_cabs.Remove(d.Holder.ToString(), out var old))
            {
                if (old.Up) { _byKey.Remove(old.Key); down = TunnelMessage.CabDown(old.Key); }
                else if (old.StaleKey is ushort sk) down = TunnelMessage.CabDown(sk);
            }
        }
        if (down is not null) SendToHub(down);
        _o.Warn($"seat {d.Seat} taken over by the cab at {cab.Address}; dropped the cab at {d.Holder.Address} (seat conflict = replace)");
        return true;
    }

    /// <summary>"cab X refused: seat N is taken by cab Y (since ...)", for the relay console.</summary>
    public static string SeatRefusedText(IPEndPoint cab, Exvs2LmStandin.Session.SeatDecision d) =>
        $"cab {Norm(cab.Address)} refused: seat {d.Seat} is taken by cab {Norm(d.Holder!.Address)} (since {d.HolderSince?.ToLocalTime():HH:mm:ss}); keeping that cab, ignoring this one. Give one of them another TERMINAL No. in its test menu.";

    public ushort SessionPort { get; private set; }
    public bool HubConnected => _tunnel is not null;
    /// <summary>The LM joined on the hub (id), or null while not joined.</summary>
    public string? JoinedLm { get; private set; }
    public string? JoinedLmName { get; private set; }

    /// <summary>[2026-12-16] The LM this relay joined is shared (cabs on other relays are in the same store).</summary>
    public bool JoinedShared { get; private set; }

    /// <summary>[2026-12-16] Cabs at other homes whose clock list this relay keeps (tests and status).</summary>
    public IReadOnlyList<uint> RemoteClockIds => _localTerminals.RemoteClockIds;
    public string? LastJoinError { get; private set; }
    public double? LastRttMs { get; private set; }
    public LinkQuality Link { get; } = new();
    public int CabCount { get { lock (_lock) return _cabs.Values.Count(c => c.Link.IsEstablished); } }
    /// <summary>[2026-11-20] Connected cabs with how long each has been quiet and when the idle sweep drops it
    /// (IdleSeconds after its last packet). A closed cab stays in <see cref="CabCount"/> until then.</summary>
    public IReadOnlyList<CabLinkInfo> CabLinks()
    {
        lock (_lock)
            return _cabs.Values.Where(c => c.Link.IsEstablished).Select(c =>
            {
                var quiet = Math.Max(0, Now - c.Link.LastActivityMs);
                return new CabLinkInfo(Norm(c.Link.Peer.Address).ToString(), SeatFor(c.Link.Peer), quiet, Math.Max(0, _o.IdleSeconds * 1000L - quiet));
            }).ToList();
    }
    /// <summary>[2026-11-20] The cab on <paramref name="seat"/> has closed (its game process exited): free the seat now
    /// instead of after the idle timeout and the idle hold, drop its link and tell the hub at once (no delayed CabDown).
    /// <paramref name="ip"/>, when given, must be the holder's IP, so a seat that another PC's cab took over is left alone.
    /// Returns the number of seats freed (0 when nothing held it).</summary>
    public int ReleaseSeat(int seat, IPAddress? ip = null)
    {
        var gone = new List<TunnelMessage>();
        var freed = 0;
        lock (_lock)
        {
            foreach (var h in _seats.Snapshot().Where(x => x.Seat == seat && (ip is null || Norm(x.Cab.Address).Equals(Norm(ip)))).ToList())
            {
                _seats.Release(h.Cab);
                freed++;
                lock (_announcedSeat) _announcedSeat.Remove(EpKey(h.Cab));
                foreach (var (key, cab) in _cabs.Where(kv => kv.Value.Link.Peer.Equals(h.Cab)).ToList())
                {
                    _cabs.Remove(key);
                    if (cab.Up) { _byKey.Remove(cab.Key); gone.Add(TunnelMessage.CabDown(cab.Key)); cab.Up = false; }
                    if (cab.StaleKey is ushort sk) { gone.Add(TunnelMessage.CabDown(sk)); cab.StaleKey = null; }
                }
                foreach (var d in _idleDowns.Where(x => Norm(x.Ip).Equals(Norm(h.Cab.Address)) && x.Port == h.Cab.Port).ToList())
                {
                    _idleDowns.Remove(d);
                    gone.Add(TunnelMessage.CabDown(d.Key));
                }
            }
        }
        foreach (var t in gone) SendToHub(t);
        if (freed > 0) _o.Info($"seat {seat} freed: its cab closed");
        return freed;
    }

    /// <summary>[2026-11-20] True when a live (counted) link holds <paramref name="seat"/>; false for a seat only kept by
    /// the idle hold after its cab went quiet.</summary>
    public bool SeatLinked(int seat)
    {
        lock (_lock)
        {
            var holders = _seats.Snapshot().Where(x => x.Seat == seat).Select(x => x.Cab).ToList();
            return _cabs.Values.Any(c => holders.Any(h => h.Equals(c.Link.Peer)));
        }
    }

    public long LocalAnswers;
    public long HubAnswers;

    private long Now => _clock.ElapsedMilliseconds;

    public void Start()
    {
        var ports = new List<ushort>();
        if (_o.Discovery) ports.AddRange(Enumerable.Range(_o.DiscoveryPort, _o.Seats).Select(p => (ushort)p));
        var shared = _o.SharedHost && _o.Discovery;
        var alt = shared ? _o.DiscoveryAltPort : (ushort)0;
        if (alt != 0)
        {
            ports.Remove(_o.DiscoveryPort);
            if (!ports.Contains(alt)) ports.Insert(0, alt);
        }
        _session = Bind(_o.LanIp, _o.SessionPort);
        SessionPort = (ushort)((IPEndPoint)_session.Client.LocalEndPoint!).Port;
        _sockets.Add((SessionPort, _session));
        // Single IP on Windows: wildcard binds share the discovery ports with the cab's own LanIp bind.
        var listenOn = shared && alt == 0 ? IPAddress.Any : _o.LanIp;
        foreach (var p in ports.Where(p => p != SessionPort)) _sockets.Add((p, Bind(listenOn, p)));
        if (shared)
        {
            // The cab holds LanIp:DiscoveryPort, so we send from LanIp on a free port (the cab reads the LM address
            // from the packet, not from the sender).
            var send = Bind(_o.LanIp, 0);
            SendPort = (ushort)((IPEndPoint)send.Client.LocalEndPoint!).Port;
            _sockets.Add((SendPort, send));
            _discoverySocket = send;
            _o.Info(alt != 0
                ? $"single IP: discovery on port {alt} (the cab hook sends a copy there); this PC keeps one address"
                : $"single IP: discovery shared with the cab on {_o.LanIp}:{_o.DiscoveryPort}; this PC keeps one address");
        }
        else _discoverySocket = _sockets.FirstOrDefault(s => s.Port == _o.DiscoveryPort).Socket;
        if (_o.Discovery && !listenOn.Equals(IPAddress.Any))
        {
            foreach (var b in BroadcastBinding.ExtraReceiveAddresses(_o.LanIp, OperatingSystem.IsWindows(), BroadcastBinding.LocalMask(_o.LanIp)))
                foreach (var p in ports.Append(SessionPort))
                {
                    try { _sockets.Add((p, Bind(b, p))); }
                    catch (Exception ex) { _o.Warn($"cannot listen for broadcasts on {b}:{p}: {ex.Message}"); }
                }
        }

        foreach (var (port, s) in _sockets) _tasks.Add(Task.Run(() => ReceiveLoop(port, s)));
        _toHub = new DelayLine(_o.InjectRttMs / 2, _o.InjectJitterMs / 2, ex => _o.Debug($"send to hub failed: {ex.Message}"));
        _fromHub = new DelayLine(_o.InjectRttMs - _o.InjectRttMs / 2, _o.InjectJitterMs - _o.InjectJitterMs / 2);
        _tasks.Add(Task.Run(TickLoop));
        _tasks.Add(Task.Run(TunnelLoop));
        if (_o.Discovery && _o.AnnounceIntervalMs > 0) _tasks.Add(Task.Run(AnnounceLoop));
    }

    private static UdpClient Bind(IPAddress ip, ushort port)
    {
        var s = new UdpClient(AddressFamily.InterNetwork);
        s.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        s.Client.Bind(new IPEndPoint(ip, port));
        s.EnableBroadcast = true;
        if (OperatingSystem.IsWindows())
        {
            try { s.Client.IOControl(-1744830452 /* SIO_UDP_CONNRESET off */, new byte[] { 0 }, null); } catch { }
        }
        return s;
    }

    // ---------------- LAN side ----------------

    private async Task ReceiveLoop(ushort port, UdpClient s)
    {
        while (!_cts.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await s.ReceiveAsync(_cts.Token); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; }
            if (IsOwnEcho(r.RemoteEndPoint)) continue; // own sends (our own announces are also dropped in OnDiscovery as role 2)
            if (!_o.AllowedCabs.Allows(r.RemoteEndPoint.Address)) continue;
            try
            {
                if (DiscoveryPacket.TryParse(r.Buffer, out var announce)) { await OnDiscovery(announce, r.Buffer); continue; }
                if (port == SessionPort) await OnSession(r.RemoteEndPoint, r.Buffer);
            }
            catch (Exception ex) { _o.Debug($"packet from {r.RemoteEndPoint} not handled: {ex.Message}"); }
        }
    }

    /// <summary>True for a packet we sent ourselves: from LanIp on our session port or our single-IP send port.
    /// A cab sharing LanIp (single IP) sends from 49000 / 48001+, so it is never dropped here.</summary>
    public bool IsOwnEcho(IPEndPoint from) =>
        from.Address.Equals(_o.LanIp) && (from.Port == SessionPort || (SendPort != 0 && from.Port == SendPort));

    /// <summary>Single IP: the local port discovery replies and announces go out from (0 = not single IP).</summary>
    public ushort SendPort { get; private set; }

    private async Task OnDiscovery(DiscoveryPacket announce, byte[] data)
    {
        if (!_o.Discovery) return;
        if (announce.IsLm)
        {
            if (announce.Address.Equals(_o.LanIp)) return;
            // The other LM's announce arrives on every seat port: warn once per LM per minute, not 16 times.
            lock (_otherLmWarned)
            {
                if (_otherLmWarned.TryGetValue(announce.Address, out var at) && Now - at < 60_000) return;
                _otherLmWarned[announce.Address] = Now;
            }
            _o.Warn($"another LM is announcing from {announce.Address}; cabs will show error 21-11");
            return;
        }

        var cabSession = new IPEndPoint(announce.Address, announce.SessionPort != 0 ? announce.SessionPort : (ushort)(48001 + announce.TerminalIndex));
        // The announce carries the cab's current terminal index (its session port may still be the one it started with).
        if (Exvs2LmStandin.Session.CabSeat.FromIndex(announce.TerminalIndex) is int announced) LearnSeat(cabSession, announced, 2);
        if (!SeatAllows(cabSession, claim: false)) return; // seat held by another live cab: stay silent
        var reply = _discovery.TryBuildReply(data, out var cab);
        if (reply is null || cab is null || _discoverySocket is null) return;
        await _discoverySocket.SendAsync(reply, new IPEndPoint(cab.Address, _o.DiscoveryPort));
        _o.Debug($"discovery reply to {cab.Address} (index {cab.TerminalIndex})");
    }

    private async Task OnSession(IPEndPoint from, byte[] data)
    {
        if (!SeatAllows(from, claim: true))
        {
            // A cab that was linked and has now moved onto a taken seat: retire its link right away.
            var gone = new List<TunnelMessage>();
            lock (_lock) if (_cabs.TryGetValue(from.ToString(), out var linked)) DropRefused(linked, from, gone);
            foreach (var g in gone) SendToHub(g);
            return;
        }
        var refusedNow = false;
        var sends = new List<byte[]>();
        var toHub = new List<TunnelMessage>();
        lock (_lock)
        {
            if (!_cabs.TryGetValue(from.ToString(), out var cab))
            {
                if (_cabs.Count >= 64) return;
                // A link from the same IP on another port while the old one has gone quiet: that cab's game restarted
                // on a new session port. Its old link is gone now, not when it times out, so it doesn't count twice on
                // the hub (seat counts, "cabs" in the web UI). Two live links on one IP are two cabs and both stay.
                foreach (var (oldKey, old) in _cabs.Where(kv => Norm(kv.Value.Link.Peer.Address).Equals(Norm(from.Address))
                             && Now - kv.Value.Link.LastActivityMs >= _seats.RestartQuietMs).ToList())
                {
                    _cabs.Remove(oldKey);
                    _seats.Release(old.Link.Peer);
                    lock (_announcedSeat) _announcedSeat.Remove(EpKey(old.Link.Peer));
                    if (old.Up) { _byKey.Remove(old.Key); toHub.Add(TunnelMessage.CabDown(old.Key)); }
                    if (old.StaleKey is ushort osk) toHub.Add(TunnelMessage.CabDown(osk));
                    _o.Info($"cab {from.Address} restarted on a new session port; its old link is gone");
                }
                cab = new RelayCab { Link = new CabLink(from), Local = NewLocalApp() };
                AttachDeferredSink(cab);
                _cabs[from.ToString()] = cab;
            }

            var input = cab.Link.OnDatagram(data, Now);
            if (input.Reply is not null) sends.Add(input.Reply);
            if (input.Reset && cab.Up)
            {
                cab.StaleKey ??= cab.Key; // CabDown after the new CabUp (or when the cab goes quiet)
                _byKey.Remove(cab.Key);
                cab.Up = false;
                cab.Local = NewLocalApp();
                AttachDeferredSink(cab);
                cab.Last.Clear();
                cab.Refused = false; cab.RefusedWhy = null; cab.Retrying = false;
                _o.Info($"{from.Address} is reconnecting");
            }

            if (input.Established && !cab.Up)
            {
                cab.Key = ++_nextKey == 0 ? ++_nextKey : _nextKey;
                cab.Up = true;
                _byKey[cab.Key] = cab;
                // A cab coming back after an idle drop: same IP and port replaces the old hub entry, so
                // cancel the delayed CabDown; a new port needs the old key dropped first.
                foreach (var d in _idleDowns.Where(x => Norm(x.Ip).Equals(Norm(from.Address))).ToList())
                {
                    _idleDowns.Remove(d);
                    if (d.Port != (ushort)from.Port) toHub.Add(TunnelMessage.CabDown(d.Key));
                }
                toHub.Add(TunnelMessage.CabUp(cab.Key, from.Address, (ushort)from.Port));
                if (cab.StaleKey is ushort sk) { toHub.Add(TunnelMessage.CabDown(sk)); cab.StaleKey = null; }
                var seat = SeatFor(from);
                _o.Info($"cab {from.Address} joined{(seat is int st ? $" (seat {st})" : "")}");
                _watch?.CabUp(EpKey(from), Now);
            }

            foreach (var m in input.Messages)
            {
                // The cab says which seat it is on (cab id, ULG 9 index). After a test-menu Exit & Save to another
                // TERMINAL No. that is the new seat, while the session port stays the old one: check it again.
                var byIndex = Exvs2LmStandin.Session.CabSeat.FromTerminalIndex(m.Kind, m.Payload);
                var said = byIndex ?? Exvs2LmStandin.Session.CabSeat.FromCabIdIn(m.Kind, m.Payload, from.Address);
                if (said is int seatSaid && LearnSeat(from, seatSaid, byIndex is null ? 1 : 2))
                {
                    if (!SeatAllows(from, seatSaid, claim: true))
                    {
                        DropRefused(cab, from, toHub);
                        refusedNow = true;
                        break;
                    }
                    _o.Info($"cab {from.Address} is on seat {seatSaid}");
                }
                var slot = LmApplication.ResyncSlot(m.Kind, m.Payload, includePrepare: LmBootSettings.PeerSyncFor(_o.LmSettings));
                if (slot >= 0) cab.Last[slot] = (m.Kind, m.Payload);
                NoteControl(cab, m.Kind, m.Payload);
                if (_watch is not null && !cab.Refused && Exvs2LmStandin.Replays.ReplayOffer.IsPullMessage(m.Kind, m.Payload))
                {
                    _journal?.FromCab(CabTag(cab), SeatFor(cab.Link.Peer), m.Kind, m.Payload, "replay-watch");
                    foreach (var o in _watch.Handle(EpKey(from), m.Payload)) sends.AddRange(cab.Link.Enqueue(o.Kind, o.Payload, Now));
                    continue;
                }
                if (_replays is not null && !cab.Refused && Exvs2LmStandin.Replays.ReplayReceiver.IsReplayMessage(m.Kind, m.Payload))
                {
                    _journal?.FromCab(CabTag(cab), SeatFor(cab.Link.Peer), m.Kind, m.Payload, "replay");
                    foreach (var o in _replays.Handle(EpKey(from), m.Payload)) sends.AddRange(cab.Link.Enqueue(o.Kind, o.Payload, Now));
                    continue;
                }
                if (m.Kind == 4 && _o.LocalClock)
                {
                    var clockOuts = cab.Local.Handle(m.Kind, m.Payload, out _, out _);
                    NoteMesh(cab, m.Kind, m.Payload, clockOuts);
                    foreach (var o in clockOuts)
                    {
                        // Clock is answered here for every local cab (hub up or not), so its relays go to all of them.
                        if (o.ToOthers) { RelayToLocalCabs(cab, o, all: true); continue; }
                        sends.AddRange(cab.Link.Enqueue(o.Kind, o.Payload, Now));
                    }
                    // [2026-12-16 partner store] On a shared LM the cabs at other homes need this cab's own list too (they
                    // probe it before they list it in team select): it goes to the hub, which hands it to the other relays.
                    if (JoinedShared && _tunnel is not null && !cab.Refused && cab.Up && LmTerminalHub.OwnClockListId(m.Payload) is not null)
                        toHub.Add(TunnelMessage.App(cab.Key, m.Kind, m.Payload));
                    continue;
                }

                if (_tunnel is not null && !cab.Refused)
                {
                    // The hub answers; the local list still follows joins and exits for the local clock answers.
                    cab.Local.Observe(m.Kind, m.Payload);
                    if (cab.Unanswered.Count < 64) cab.Unanswered.Add((m.Kind, m.Payload));
                    _journal?.FromCab(CabTag(cab), SeatFor(cab.Link.Peer), m.Kind, m.Payload, "to hub");
                    // [2026-12-05] The hub's LM wipes the name on a leave (a2 = 0); with the setting on it is told to keep it.
                    toHub.Add(TunnelMessage.App(cab.Key, m.Kind, m.Kind == 2 && LmBootSettings.KeepNamesOnLeaveFor(_o.LmSettings) ? LmBootResponder.KeepNameOnLeave(m.Payload) : m.Payload));
                    continue;
                }
                if (_o.LocalFallback || cab.Refused)
                {
                    sends.AddRange(AnswerLocally(cab, m.Kind, m.Payload));
                    continue;
                }

                if (_pending.Count < 512) _pending.Add((cab.Key, m.Kind, m.Payload));
            }
        }

        if (!refusedNow) foreach (var d in sends) await SendUdp(d, from);
        foreach (var t in toHub) SendToHub(t);
    }

    /// <summary>A linked cab moved onto a seat another live cab holds (Keep): forget its link and tell the hub it is
    /// down. Its next packets are ignored by the seat check, like a cab refused at discovery (call under _lock).</summary>
    private void DropRefused(RelayCab cab, IPEndPoint from, List<TunnelMessage> toHub)
    {
        _cabs.Remove(from.ToString());
        _seats.Release(from);
        if (cab.Up) { _byKey.Remove(cab.Key); toHub.Add(TunnelMessage.CabDown(cab.Key)); cab.Up = false; }
        if (cab.StaleKey is ushort sk) { toHub.Add(TunnelMessage.CabDown(sk)); cab.StaleKey = null; }
        toHub.RemoveAll(t => t.Type == TunnelType.App && t.Key == cab.Key);
    }

    private LmApplication NewLocalApp() => new(_o.LanIp, 48000, serial: _o.Serial,
        // Null settings would otherwise turn the mesh on just because a tracking hub is attached (test convention).
        bootSettings: _o.LmSettings ?? new LmBootSettings(), terminals: _localTerminals)
    {
        AnnounceAfterBoot = _o.PeerSyncAfterBoot && LmBootSettings.PeerSyncFor(_o.LmSettings),
    };

    /// <summary>[2026-11-24] The local cabs' terminal list for the built-in LM (peer sync; null = off).</summary>
    private readonly LmTerminalHub _localTerminals;

    /// <summary>Built-in LM answer for one message (call under _lock). Delayed replies are sent later.</summary>
    private List<byte[]> AnswerLocally(RelayCab cab, byte kind, byte[] payload)
    {
        var sends = new List<byte[]>();
        Interlocked.Increment(ref LocalAnswers);
        var outs = cab.Local.Handle(kind, payload, out _, out var ulgId);
        if (kind == 2) NoteLocal(cab, payload, ulgId, outs, cab.Local.LastDeferred);
        else if (kind == 0) NoteMesh(cab, kind, payload, outs);
        foreach (var o in outs)
        {
            if (o.ToOthers) { RelayToLocalCabs(cab, o); continue; }
            if (o.DelayMs > 0) { var c = cab; var oo = o; _ = Task.Run(async () => { await Task.Delay(oo.DelayMs); await EnqueueAndSend(c, oo.Kind, oo.Payload); }); }
            else sends.AddRange(cab.Link.Enqueue(o.Kind, o.Payload, Now));
        }
        return sends;
    }

    /// <summary>[2026-12-02] ULG 13 from several cabs inside one short window is decided in seat order (the official LM's
    /// tick: the lower seat opens the team). The built-in LM holds each request for the window and hands the answers here
    /// when it is decided: to this cab, and the ToOthers ones to the other local cabs, as <see cref="AnswerLocally"/> does.</summary>
    private void AttachDeferredSink(RelayCab cab)
    {
        var app = cab.Local;
        app.DeferredSink = outs => DeliverDeferred(cab, app, outs);
    }

    private void DeliverDeferred(RelayCab cab, LmApplication app, IReadOnlyList<LmOutbound> outs)
    {
        var sends = new List<byte[]>();
        lock (_lock)
        {
            if (!ReferenceEquals(cab.Local, app) || !cab.Link.IsEstablished) return; // the cab reconnected or left meanwhile
            var tag = CabTag(cab); var seat = SeatFor(cab.Link.Peer);
            foreach (var o in outs) _journal?.ToCab(tag, seat, o.Kind, o.Payload, o.ToOthers);
            foreach (var o in outs)
            {
                if (o.ToOthers) { RelayToLocalCabs(cab, o); continue; }
                if (o.DelayMs > 0) { var c = cab; var oo = o; _ = Task.Run(async () => { await Task.Delay(oo.DelayMs); await EnqueueAndSend(c, oo.Kind, oo.Payload); }); }
                else sends.AddRange(cab.Link.Enqueue(o.Kind, o.Payload, Now));
            }
        }
        var peer = cab.Link.Peer;
        _ = Task.Run(async () => { foreach (var d in sends) await SendUdp(d, peer); });
    }

    private static string CabTag(RelayCab cab) => "port " + cab.Link.Peer.Port;

    /// <summary>[2026-11-25] Journal a cab's session-control / clock message and the built-in LM's answers (call under _lock).</summary>
    private void NoteMesh(RelayCab cab, byte kind, byte[] payload, IReadOnlyList<LmOutbound> outs)
    {
        if (_journal is null) return;
        var tag = CabTag(cab); var seat = SeatFor(cab.Link.Peer);
        _journal.FromCab(tag, seat, kind, payload, outs.Count == 0 && kind == 4 && payload.Length == 24 ? "unanswered" : null);
        foreach (var o in outs) _journal.ToCab(tag, seat, o.Kind, o.Payload, o.ToOthers);
    }

    /// <summary>Journal one locally answered cab message and its answers; warn once per cab and id when there was none
    /// (call under _lock).</summary>
    private void NoteLocal(RelayCab cab, byte[] payload, ushort ulgId, IReadOnlyList<LmOutbound> outs, bool deferred = false)
    {
        if (!LmTrafficJournal.TryUlg(payload, out var id, out var flag)) return;
        var answered = outs.Count > 0 || deferred || id == Exvs2LmStandin.Ulg.UlgIds.NoticeTournamentState;
        var tag = CabTag(cab); var seat = SeatFor(cab.Link.Peer);
        var written = _journal?.FromCab(tag, seat, 2, payload, answered ? null : "unanswered") ?? false;
        if (written || id != Exvs2LmStandin.Ulg.UlgIds.Keepalive)
            foreach (var o in outs) _journal?.ToCab(tag, seat, o.Kind, o.Payload, o.ToOthers);
        if (!answered && _unansweredSaid.Add($"{tag}/{id}/{flag}"))
            _o.Warn($"cab {cab.Link.Peer.Address} (seat {seat?.ToString() ?? "?"}) sent ULG {id} {LmTrafficJournal.NameOf(id)} flag {flag} ({payload.Length} B); the built-in LM has no answer for it");
    }

    /// <summary>[2026-11-24] The real LM is the store's terminal hub: it relays each cab's new-terminal (id 3), state (id 4)
    /// and entry card (id 5) to every other linked cab. The hub does this for relay mode; a built-in LM answering
    /// locally (Local mode, or the hub is down) used to drop them, so in-store cabs never heard each other's card
    /// session or card. Only cabs answered here get them: while the hub is up it relays for the cabs it serves.
    /// Call under _lock.</summary>
    private void RelayToLocalCabs(RelayCab from, LmOutbound o, bool all = false)
    {
        foreach (var other in _cabs.Values)
        {
            if (ReferenceEquals(other, from) || !other.Link.IsEstablished || !other.Up) continue;
            if (o.BootedOnly && !other.Local.Booted) continue; // [2026-11-25 22:10 PT] deferred peer sync: not to a cab mid-boot
            if (!all && _tunnel is not null && !other.Refused) continue;
            Interlocked.Increment(ref _localRelays);
            var peer = other.Link.Peer;
            var parts = other.Link.Enqueue(o.Kind, (byte[])o.Payload.Clone(), Now);
            _ = Task.Run(async () => { foreach (var d in parts) await SendUdp(d, peer); });
        }
    }

    private long _localRelays;

    /// <summary>Hello / Exit &amp; Save bookkeeping for the cab-left notice (call under _lock).</summary>
    private static void NoteControl(RelayCab cab, byte kind, byte[] payload)
    {
        if (kind != Exvs2LmStandin.Session.ControlMessages.Kind || !Exvs2LmStandin.Session.ControlMessages.TryParse(payload, out var ctl) || ctl.Flag != 0) return;
        if (ctl.Type == Exvs2LmStandin.Session.ControlMessages.TypeHello) { cab.ExitSaid = false; if (ctl.U32(28) != 0) cab.TerminalId = ctl.U32(28); }
        else if (ctl.Type == 3) cab.ExitSaid = true;
    }

    /// <summary>
    /// [2026-11-24, GAPS G4] A cab's link went quiet (idle drop): like the official LM, tell every other local cab
    /// that terminal is gone (ctl 0 +16 0x20e340), hub up or not (the hub's CabDown comes only after the idle hold).
    /// Not after an Exit &amp; Save (the LM already sent it). Off with lmSettings.peerSync false (call under _lock).
    /// </summary>
    private void NotifyLinkLost(RelayCab cab, List<TunnelMessage> toHub)
    {
        // [2026-11-25 fix] Mesh only (peerSync on): with it off there is no shared list and no cab-left notice.
        if (!LmBootSettings.PeerSyncFor(_o.LmSettings)) return;
        var lost = cab.Local.LinkLost(); // the local list, when the built-in LM had it
        var id = cab.Local.CabId != 0 ? cab.Local.CabId : cab.TerminalId;
        if (cab.ExitSaid || id == 0) return;
        var o = lost ?? new LmOutbound(0, LmBootResponder.LeaveNotice(id, withContext: true), "control-relay type=0 (cab left: link lost)", ToOthers: true);
        RelayToLocalCabs(cab, o, all: true);
        if (_tunnel is not null && cab.Up && !cab.Refused)
        {
            // Separate presence from the held seat without a new tunnel opcode: resync an Exit & Save control into
            // the hub's application (no reply to the dead cab). Older hubs already understand Resync and discard
            // its answers. Updated hubs also notify only the OTHER relays (local cabs were told above).
            var exit = new byte[48];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(exit, 48);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(exit.AsSpan(4), 3);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(exit.AsSpan(24), id);
            toHub.Add(new TunnelMessage(TunnelType.Resync, cab.Key, Kind: 0, Payload: exit));
        }
        _o.Info($"cab {cab.Link.Peer.Address}: told the other cabs it left");
    }
    /// <summary>In-store relays (ids 3/4/5) the built-in LM sent to other local cabs.</summary>
    public long LocalRelays => Interlocked.Read(ref _localRelays);

    private async Task EnqueueAndSend(RelayCab cab, byte kind, byte[] payload)
    {
        List<byte[]> parts;
        lock (_lock)
        {
            if (!cab.Link.IsEstablished) return;
            parts = cab.Link.Enqueue(kind, payload, Now);
        }
        foreach (var p in parts) await SendUdp(p, cab.Link.Peer);
    }

    private async Task SendUdp(byte[] d, IPEndPoint to)
    {
        try { await _session!.SendAsync(d, to); }
        catch (Exception ex) { _o.Debug($"send to {to} failed: {ex.Message}"); }
    }

    private async Task TickLoop()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_o.TickMs));
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token))
            {
                var batch = new List<(byte[] Data, IPEndPoint To)>();
                var gone = new List<TunnelMessage>();
                lock (_lock)
                {
                    foreach (var (key, cab) in _cabs.ToList())
                    {
                        if (Now - cab.Link.LastActivityMs > _o.IdleSeconds * 1000L)
                        {
                            _watch?.CabDown(EpKey(cab.Link.Peer));
                            _cabs.Remove(key);
                            NotifyLinkLost(cab, gone);
                            if (_o.IdleHoldMs > 0) _seats.Park(cab.Link.Peer, Now, _o.IdleHoldMs);
                            else
                            {
                                _seats.Release(cab.Link.Peer);
                                lock (_announcedSeat) _announcedSeat.Remove(EpKey(cab.Link.Peer));
                            }
                            if (cab.Up)
                            {
                                _byKey.Remove(cab.Key);
                                // Keep the cab listed on the hub for IdleHoldMs so the same cab can reclaim
                                // the seat (works with a hub that has not been updated: no new CabDown flag).
                                if (_o.IdleHoldMs > 0) _idleDowns.Add((cab.Key, cab.Link.Peer.Address, (ushort)cab.Link.Peer.Port, Now + _o.IdleHoldMs));
                                else gone.Add(TunnelMessage.CabDown(cab.Key));
                            }
                            if (cab.StaleKey is ushort sk) gone.Add(TunnelMessage.CabDown(sk));
                            _o.Info($"cab {cab.Link.Peer.Address} left (no packets for {_o.IdleSeconds} s)");
                            continue;
                        }

                        if (!cab.Link.IsEstablished) continue;
                        foreach (var d in cab.Link.Tick(Now)) batch.Add((d, cab.Link.Peer));
                    }
                    _replays?.Sweep();
                    if (_watch is not null)
                    {
                        foreach (var (id, o) in _watch.Tick(Now))
                        {
                            var wc = _cabs.Values.FirstOrDefault(c => EpKey(c.Link.Peer) == id);
                            if (wc is not null)
                                foreach (var d in wc.Link.Enqueue(o.Kind, o.Payload, Now)) batch.Add((d, wc.Link.Peer));
                        }
                    }
                    foreach (var d in _idleDowns.Where(x => Now >= x.DueMs).ToList())
                    {
                        _idleDowns.Remove(d);
                        gone.Add(TunnelMessage.CabDown(d.Key));
                    }
                }

                foreach (var (d, to) in batch) await SendUdp(d, to);
                foreach (var g in gone) SendToHub(g);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Where the periodic announce goes: the broadcast address, or (one LM per cab) only the allowed cabs.</summary>
    public static IReadOnlyList<IPAddress> AnnounceTargets(RelayOptions o) =>
        o.AnnounceToAllowedCabsOnly && !o.AllowedCabs.IsEmpty ? o.AllowedCabs.Addresses.ToList() : new[] { IPAddress.Broadcast };

    private async Task AnnounceLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            var payload = _discovery.LocalAnnounce.ToBytes();
            List<ushort> cabPorts;
            lock (_lock) cabPorts = _cabs.Values.Select(c => (ushort)c.Link.Peer.Port).Distinct().ToList();
            var targets = AnnounceTargets(_o);
            foreach (var p in Enumerable.Range(_o.DiscoveryPort, _o.Seats).Select(p => (ushort)p).Concat(cabPorts).Distinct())
                foreach (var to in targets)
                {
                    try { await _discoverySocket!.SendAsync(payload, new IPEndPoint(to, p)); }
                    catch (Exception ex) { _o.Debug($"announce to :{p} failed: {ex.Message}"); }
                }
            try { await Task.Delay(_o.AnnounceIntervalMs, _cts.Token); } catch (OperationCanceledException) { return; }
        }
    }

    // ---------------- hub side ----------------

    private void SendToHub(TunnelMessage m)
    {
        var t = _tunnel;
        var ct = _tunnelCts;
        if (t is null || ct is null || ct.IsCancellationRequested) return;
        _toHub!.Post(() => t.SendAsync(m, ct.Token));
    }

    /// <summary>RST the socket so a half-open TCP write or canceled read cannot stall reconnect.</summary>
    private static void AbortTcp(TcpClient? tcp)
    {
        if (tcp is null) return;
        try { if (tcp.Client is { } sock) { sock.LingerState = new LingerOption(true, 0); sock.Close(); } } catch { }
        try { tcp.Dispose(); } catch { }
    }

    /// <summary>Reconnect wait: <paramref name="minMs"/>, then 2×, 4×, … up to <paramref name="maxMs"/>, with optional jitter.</summary>
    public static int HubRetryDelayMs(int minMs, int maxMs, int attempt, double jitter, Random? rng = null)
    {
        if (minMs < 1) minMs = 1;
        if (maxMs < minMs) maxMs = minMs;
        var wait = (double)minMs * Math.Pow(2, Math.Max(0, attempt));
        if (wait > maxMs) wait = maxMs;
        if (jitter > 0)
        {
            rng ??= Random.Shared;
            var span = Math.Clamp(jitter, 0, 0.5);
            wait *= 1.0 - span + rng.NextDouble() * 2 * span;
        }
        var n = (int)Math.Round(wait);
        if (n < 1) n = 1;
        if (n > maxMs) n = maxMs;
        return n;
    }

    private async Task TunnelLoop()
    {
        // Local mode (and any stand-in with no hub address) must not try to connect:
        // ConnectAsync("") throws and used to warn about reconnecting every 10 seconds.
        if (string.IsNullOrWhiteSpace(_o.HubHost)) return;

        var attempt = 0;
        var fails = 0;
        var announcedDown = false;
        string? lastDownReason = null;
        var lastSummaryAt = DateTime.MinValue;
        var minMs = _o.HubRetryMinMs > 0 ? _o.HubRetryMinMs : 10_000;
        var maxMs = _o.HubRetryMaxMs > 0 ? _o.HubRetryMaxMs : 300_000;
        var summaryMs = _o.HubRetrySummaryMs > 0 ? _o.HubRetrySummaryMs : 300_000;
        while (!_cts.IsCancellationRequested)
        {
            TcpClient? tcp = null;
            TunnelConnection? conn = null;
            CancellationTokenSource? tunnelCts = null;
            try
            {
                tcp = new TcpClient { NoDelay = true };
                if (_o.HubLocalAddress is { } bindTo) tcp.Client.Bind(new IPEndPoint(bindTo, 0));
                using (var c = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
                {
                    c.CancelAfter(10_000);
                    await tcp.ConnectAsync(_o.HubHost, _o.HubPort, c.Token);
                    conn = _o.CardAuth is { } cardAuth
                        ? await TunnelConnection.ConnectWithCardAsync(tcp.GetStream(), _o.RelayId, await cardAuth(c.Token), c.Token)
                        : await TunnelConnection.ConnectAsClientAsync(tcp.GetStream(), _o.RelayId, _o.Token, c.Token);
                    HubRelayName = conn.RelayId;
                    var joined = await JoinAsync(conn, _o.Lm, _o.LmCode, c.Token);
                    if (!joined.Ok) throw new LmJoinException(TunnelConnection.Safe(joined.Error ?? "refused", 240));
                    JoinedLm = joined.Lm;
                    HubSeatControl = joined.SeatControl;
                    JoinedLmName = joined.Name;
                    if (JoinedShared != joined.Shared || !joined.Shared) _localTerminals.ClearRemoteClockLists();
                    JoinedShared = joined.Shared;
                    LastJoinError = null;
                    if (joined.Group is uint g) _discovery.FallbackGroup = g;
                    _o.Info($"joined LM '{joined.Lm}' ({joined.Name}) on the hub{(joined.Shared ? " - shared LM (experimental): cabs on other relays are in the same store" : "")}");
                }

                await conn.SendAsync(TunnelMessage.RelayInfo(_o.LanIp, (ushort)_o.Seats), _cts.Token);
                List<(ushort, byte, byte[])> flush;
                lock (_lock)
                {
                    var resynced = 0;
                    // Cabs the hub had refused stay local for now and ask again on the retry timer, so after a
                    // hub restart the cabs that were seated get their seats back first (no race for a seat).
                    foreach (var cab in _byKey.Values) { cab.Retrying = false; cab.Unanswered.Clear(); }
                    foreach (var cab in _byKey.Values.Where(c => !c.Refused))
                    {
                        // The hub may be new (restart) or may have dropped us: tell it who each cab is and
                        // what it last said (boot, terminal, status, card), so its state matches the cab's.
                        foreach (var m in Announce(cab)) conn.SendAsync(m, _cts.Token).GetAwaiter().GetResult();
                        if (cab.Last.Count > 0) resynced++;
                    }
                    if (resynced > 0) _o.Info($"sent the hub the current state of {resynced} cab(s)");
                    flush = _pending.ToList();
                    _pending.Clear();
                    tunnelCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    _tunnelCts = tunnelCts;
                    _tunnel = conn;
                }
                foreach (var (k, kind, p) in flush) SendToHub(TunnelMessage.App(k, kind, p));
                _o.Info(announcedDown ? $"reconnected to the hub (port {_o.HubPort})" : $"connected to the hub (port {_o.HubPort})");
                attempt = 0;
                fails = 0;
                announcedDown = false;
                lastDownReason = null;
                lastSummaryAt = DateTime.MinValue;
                await RunTunnel(conn);
                _o.Warn("hub connection closed");
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { break; }
            catch (LmJoinException jx)
            {
                fails++;
                lastDownReason = jx.Message;
                if (LastJoinError != jx.Message)
                    _o.Warn($"hub refused LM '{_o.Lm ?? "(hub default)"}': {jx.Message}{(_o.LocalFallback ? "; answering cabs locally" : "; cabs get no answers")}. Retrying every {_o.JoinRetryMs / 1000} s.");
                LastJoinError = jx.Message;
                announcedDown = true;
                attempt = int.MaxValue / 2;
                if (lastSummaryAt == DateTime.MinValue) lastSummaryAt = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                fails++;
                var what = Describe(ex);
                if (!announcedDown || (ex is TunnelAuthException && what != lastDownReason))
                    _o.Warn($"hub (port {_o.HubPort}) unavailable: {Describe(ex)}{(_o.LocalFallback ? "; answering cabs locally until it is back" : "")}");
                announcedDown = true;
                lastDownReason = what;
                if (lastSummaryAt == DateTime.MinValue) lastSummaryAt = DateTime.UtcNow;
            }
            finally
            {
                JoinedLm = null; JoinedLmName = null;
                try { tunnelCts?.Cancel(); } catch { }
                var orphans = new List<(RelayCab Cab, List<byte[]> Sends)>();
                lock (_lock)
                {
                    if (ReferenceEquals(_tunnel, conn)) _tunnel = null;
                    if (ReferenceEquals(_tunnelCts, tunnelCts)) _tunnelCts = null;
                    // Messages the dead hub never answered: answer them here instead of letting each cab
                    // wait for its own retry timeout.
                    foreach (var cab in _byKey.Values.Where(c => c.Unanswered.Count > 0))
                    {
                        var sends = new List<byte[]>();
                        if (_o.LocalFallback) foreach (var (k, p) in cab.Unanswered) sends.AddRange(AnswerLocally(cab, k, p));
                        else foreach (var (k, p) in cab.Unanswered) if (_pending.Count < 512) _pending.Add((cab.Key, k, p));
                        cab.Unanswered.Clear();
                        if (sends.Count > 0) orphans.Add((cab, sends));
                    }
                }
                if (orphans.Count > 0) _o.Info($"answered {orphans.Count} cab(s)' unanswered messages locally after the hub connection dropped");
                foreach (var (cab, sends) in orphans) foreach (var d in sends) { try { await SendUdp(d, cab.Link.Peer); } catch { } }
                LastRttMs = null;
                Link.Reset();
                // Do not DetectTo here: a DNS or route lookup after the hub went quiet can stall
                // the reconnect loop (the hang seen when the last cab left and the hub went silent).
                WriteLinkStatus(detect: false);
                // Abort the socket first so a stuck WriteAsync/ReadAsync cannot block Dispose or retry.
                AbortTcp(tcp);
                tcp = null;
                if (conn is not null)
                {
                    try { await conn.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1)); }
                    catch { }
                    conn = null;
                }
                try { tunnelCts?.Dispose(); } catch { }
            }

            if (_cts.IsCancellationRequested) break;
            var wait = attempt >= int.MaxValue / 2 ? _o.JoinRetryMs : HubRetryDelayMs(minMs, maxMs, attempt, _o.HubRetryJitter);
            attempt = attempt >= int.MaxValue / 2 ? 0 : attempt + 1;
            if (fails > 0 && lastDownReason is not null)
            {
                var now = DateTime.UtcNow;
                if (lastSummaryAt != DateTime.MinValue && (now - lastSummaryAt).TotalMilliseconds >= summaryMs)
                {
                    _o.Warn($"still can't reach the hub ({fails} tries, last error {lastDownReason})");
                    lastSummaryAt = now;
                }
            }
            try { await Task.Delay(wait, _cts.Token); } catch (OperationCanceledException) { break; }
        }
    }

    private void WriteLinkStatus(bool detect = true)
    {
        if (string.IsNullOrWhiteSpace(_o.LinkStatusFile)) return;
        try
        {
            var connection = detect ? ConnectionKind.DetectTo(_o.HubHost, _o.HubPort) : "unknown";
            LinkQuality.WriteFile(_o.LinkStatusFile, connection, detect ? Link.Badge() : "unknown");
        }
        catch (Exception ex) { _o.Debug($"link status file not written: {ex.Message}"); }
    }

    private static string Describe(Exception ex) => ex switch
    {
        TunnelAuthException a => a.Message,
        SocketException s => s.SocketErrorCode.ToString(),
        OperationCanceledException => "timed out",
        _ => ex.Message,
    };

    private async Task RunTunnel(TunnelConnection conn)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        var pings = 0;
        var pinger = Task.Run(async () =>
        {
            try
            {
                // Keep pinging even with no cabs: a quiet LAN must not stop the hub keepalive.
                while (!stop.IsCancellationRequested)
                {
                    Link.Sent();
                    SendToHub(TunnelMessage.Ping(Now));
                    await Task.Delay(RelayDefaults.PingIntervalMs, stop.Token);
                    if (++pings % Math.Max(1, _o.JoinRetryMs / RelayDefaults.PingIntervalMs) == 0) RetryRefused();
                }
            }
            catch (OperationCanceledException) { }
        });

        try
        {
            while (true)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                idle.CancelAfter(_o.DeadAfterMs > 0 ? _o.DeadAfterMs : RelayDefaults.DeadAfterMs);
                TunnelMessage? m;
                try { m = await conn.ReceiveAsync(idle.Token); }
                catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
                {
                    _o.Warn("hub stopped answering");
                    return;
                }
                if (m is null) return;
                _fromHub!.Post(() => FromHub(m));
            }
        }
        finally
        {
            stop.Cancel();
            // Do not wait forever: a stuck pinger used to prevent TunnelLoop from reconnecting.
            try { await pinger.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
        }
    }

    private async Task FromHub(TunnelMessage m)
    {
        switch (m.Type)
        {
            case TunnelType.Pong:
                LastRttMs = Now - m.Time;
                Link.Pong(LastRttMs ?? 0);
                WriteLinkStatus();
                _o.Debug($"hub round trip {LastRttMs:F0} ms");
                break;
            case TunnelType.Ping:
                SendToHub(TunnelMessage.Pong(m.Time));
                break;
            case TunnelType.CabRefused:
            {
                var why = System.Text.Encoding.UTF8.GetString(m.Payload ?? Array.Empty<byte>());
                RelayCab? cab;
                var sends = new List<byte[]>();
                lock (_lock)
                {
                    _byKey.TryGetValue(m.Key, out cab);
                    if (cab is null) return;
                    cab.Refused = true;
                    cab.Retrying = false;
                    foreach (var (k, p) in cab.Unanswered) sends.AddRange(AnswerLocally(cab, k, p));
                    cab.Unanswered.Clear();
                    if (cab.RefusedWhy == why) why = null; // asked again, same answer: already said
                    else cab.RefusedWhy = why;
                }
                if (why is not null)
                    _o.Warn($"hub gave cab {cab.Link.Peer.Address} no seat ({TunnelConnection.Safe(why, 240)}); answering it locally and asking again every {_o.JoinRetryMs / 1000} s");
                foreach (var d in sends) await SendUdp(d, cab.Link.Peer);
                break;
            }
            case TunnelType.SeatCommand:
            {
                var cmd = LmJson.Decode<Exvs2LmStandin.Seat.SeatCommand>(m.Payload);
                if (cmd is null || !HubSeatControl) break;
                // File and process checks: off the hub-message line so cab traffic isn't held up.
                _ = Task.Run(() =>
                {
                    Exvs2LmStandin.Seat.SeatReport rep;
                    try { rep = SeatChanger.Handle(cmd); }
                    catch (Exception ex) { rep = new(cmd.Id, Exvs2LmStandin.Seat.SeatStatus.WriteFailed, ex.GetType().Name, _o.SeatChange.AllowSeatChange, false, null, false); }
                    if (cmd.Op == "set")
                    {
                        if (rep.Status == Exvs2LmStandin.Seat.SeatStatus.Ok) _o.Info($"web seat change: {rep.Message} (next cab boot takes seat {cmd.Seat})");
                        else _o.Warn($"web seat change to seat {cmd.Seat} refused: {rep.Status}{(rep.Message is null ? "" : $" ({rep.Message})")}");
                    }
                    SendToHub(TunnelMessage.Data(TunnelType.SeatReport, LmJson.Encode(rep)));
                });
                break;
            }
            case TunnelType.App:
            {
                RelayCab? cab;
                var gotSeat = false;
                lock (_lock)
                {
                    _byKey.TryGetValue(m.Key, out cab);
                    if (cab is not null)
                    {
                        cab.Unanswered.Clear();
                        if (cab.Retrying) { cab.Retrying = false; cab.RefusedWhy = null; gotSeat = true; }
                    }
                }
                if (cab is null) return; // cab rebooted meanwhile
                if (gotSeat) _o.Info($"cab {cab.Link.Peer.Address} got a seat on the hub; the hub answers it again");
                // [2026-12-16 partner store] A cab at another home's own list: kept to answer this home's probes for it.
                if (m.Kind == 4 && JoinedShared && LmTerminalHub.OwnClockListId(m.Payload!) is uint rid)
                {
                    bool local;
                    lock (_lock) local = _cabs.Values.Any(c => c.Local.CabId == rid);
                    if (!local) _localTerminals.SetRemoteClockList(rid, m.Payload!);
                }
                Interlocked.Increment(ref HubAnswers);
                await EnqueueAndSend(cab, m.Kind, m.Payload!);
                break;
            }
        }
    }

    /// <summary>Waits for the hub's answer to a JOIN (other messages before it are ignored).</summary>
    private static async Task<JoinResult> JoinAsync(TunnelConnection conn, string? lm, string? code, CancellationToken ct)
    {
        await conn.SendAsync(TunnelMessage.Data(TunnelType.Join, LmJson.Encode(new JoinRequest(lm, code, "seat1"))), ct);
        while (true)
        {
            var m = await conn.ReceiveAsync(ct) ?? throw new TunnelAuthException("hub closed the connection");
            if (m.Type != TunnelType.JoinResult) continue;
            return LmJson.Decode<JoinResult>(m.Payload) ?? new JoinResult(false, null, null, "unreadable answer from the hub", null, false);
        }
    }

    /// <summary>[2026-11-20] This relay's name on the hub: <see cref="RelayOptions.RelayId"/>, or with card sign-in the
    /// name the hub gave it (relay id + "#" + 6 chars of the card's pass id). Null before the first connection.</summary>
    public string? HubRelayName { get; private set; }

    /// <summary>[2026-11-20] The LM browser with card sign-in.</summary>
    public static async Task<List<LmListing>> ListLmsAsync(string host, int port, string relayId, CardCredential card, CancellationToken ct, JoinRequest? only = null)
    {
        using var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(host, port, ct);
        await using var conn = await TunnelConnection.ConnectWithCardAsync(tcp.GetStream(), relayId, card, ct);
        return await ListOn(conn, only, ct);
    }

    private static async Task<List<LmListing>> ListOn(TunnelConnection conn, JoinRequest? only, CancellationToken ct)
    {
        await conn.SendAsync(TunnelMessage.Data(TunnelType.List, only is null ? Array.Empty<byte>() : LmJson.Encode(only)), ct);
        while (true)
        {
            var m = await conn.ReceiveAsync(ct) ?? throw new TunnelAuthException("hub closed the connection");
            if (m.Type != TunnelType.ListReply) continue;
            return LmJson.Decode<List<LmListing>>(m.Payload) ?? new();
        }
    }

    /// <summary>Asks the hub which LMs this relay may join (the LM browser). One short connection.</summary>
    public static async Task<List<LmListing>> ListLmsAsync(string host, int port, string relayId, byte[] token, CancellationToken ct, JoinRequest? only = null)
    {
        using var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(host, port, ct);
        await using var conn = await TunnelConnection.ConnectAsClientAsync(tcp.GetStream(), relayId, token, ct);
        await conn.SendAsync(TunnelMessage.Data(TunnelType.List, only is null ? Array.Empty<byte>() : LmJson.Encode(only)), ct);
        while (true)
        {
            var m = await conn.ReceiveAsync(ct) ?? throw new TunnelAuthException("hub closed the connection");
            if (m.Type != TunnelType.ListReply) continue;
            return LmJson.Decode<List<LmListing>>(m.Payload) ?? new();
        }
    }

    /// <summary>The card server's seat-control client: one short connection as <see cref="HubServer.ControlId"/> with the control token.</summary>
    public static async Task<SeatControlResult> SeatControlAsync(string host, int port, byte[] controlToken, SeatControlRequest req, CancellationToken ct)
    {
        using var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(host, port, ct);
        await using var conn = await TunnelConnection.ConnectAsClientAsync(tcp.GetStream(), HubServer.ControlId, controlToken, ct);
        await conn.SendAsync(TunnelMessage.Data(TunnelType.SeatControl, LmJson.Encode(req)), ct);
        while (true)
        {
            var m = await conn.ReceiveAsync(ct) ?? throw new TunnelAuthException("hub closed the connection");
            if (m.Type != TunnelType.SeatControlResult) continue;
            return LmJson.Decode<SeatControlResult>(m.Payload) ?? new SeatControlResult(false, "Error", "unreadable answer from the hub");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        foreach (var (_, s) in _sockets) s.Dispose();
        try { await Task.WhenAll(_tasks).WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        _journal?.Dispose();
        if (_toHub is not null) await _toHub.DisposeAsync();
        if (_fromHub is not null) await _fromHub.DisposeAsync();
    }
}

/// <summary>[2026-11-20] One connected cab: address, seat (if known), ms since its last packet, ms until the idle drop.</summary>
public sealed record CabLinkInfo(string Address, int? Seat, long QuietMs, long DropsInMs);

