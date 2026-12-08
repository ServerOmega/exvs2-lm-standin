using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Exvs2LmStandin.Cli;
using Exvs2LmStandin.Cli.Tui;
using Exvs2LmStandin.Config;
using Exvs2LmStandin.Discovery;
using Exvs2LmStandin.Logging;
using Exvs2LmStandin.Lm;
using Exvs2LmStandin.Session;
using Exvs2LmStandin.Ulg;

// Capture-mode host. Binds the LM discovery ports (49000-49015) and the LM session port
// (48000) on one local IPv4, logs every datagram as timestamped hex, answers cab discovery
// with an LM-shaped reply (fields from the real-LM capture), broadcasts announces, and
// (EXPERIMENTAL) runs a 60 Hz link keepalive toward the cab's session port.

// EXPERIMENTAL relay modes (docs/RELAY.md) live in RelayCli.cs.
if (RelayCli.IsRelayCommand(args)) return await RelayCli.Run(args);
// Watch-only LM (EXV-51): one replay, no hub or matchmaking. See ReplayWatchCli.cs.
if (ReplayWatchCli.IsCommand(args)) return await ReplayWatchCli.Run(args);

// ---------- configuration: standin.json (optional) + command line ----------
if (CommandLine.WantsHelp(args)) { Console.WriteLine(CommandLine.Usage); return 0; }
var version = typeof(StandinConfig).Assembly.GetName().Version is { } ver ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "0.0.0";
var canAsk = !Console.IsInputRedirected && !Console.IsOutputRedirected && !args.Contains("--headless");
if (OperatingSystem.IsWindows()) { try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { } }

// Fatal startup problem: plain message plus a fix, and keep a double-clicked window open.
int Fatal(params string[] lines)
{
    Console.Error.WriteLine();
    foreach (var l in lines) Console.Error.WriteLine(l);
    if (canAsk) { Console.Error.WriteLine(); Console.Error.WriteLine("Press Enter to close."); try { Console.ReadLine(); } catch { } }
    return 2;
}
var configPath = Path.GetFullPath(CommandLine.ConfigPath(args) ?? Path.Combine(AppContext.BaseDirectory, StandinConfig.DefaultFileName));
StandinConfig cfg;
bool configFound;
try
{
    (cfg, configFound) = StandinConfig.Load(configPath);
    if (CommandLine.ConfigPath(args) is not null && !configFound) throw new ConfigException($"{configPath}: file not found (--config)");
}
catch (ConfigException ex)
{
    return Fatal("There's a problem in your settings file:", "  " + ex.Message, "", "Fix it in a text editor, or delete standin.json to start with the defaults.");
}

var argErrors = CommandLine.Apply(cfg, args);
var cfgErrors = argErrors.Concat(cfg.Validate()).ToList();
if (cfgErrors.Count > 0)
{
    return Fatal(new[] { $"There's a problem with these settings ({(configFound ? configPath : "defaults")} + command line):" }
        .Concat(cfgErrors.Select(e => "  - " + e))
        .Concat(new[] { "", "Fix them in standin.json (or on the command line) and start again." }).ToArray());
}

// First run (no standin.json, no --listen): find this PC's LAN IP by itself. If several adapters
// qualify, ask once and offer to save the choice.
var listenGiven = args.Contains("--listen");
if (!configFound && !listenGiven)
{
    cfg.Listen = StandinConfig.AutoListen;
    var choices = LanAddress.Qualifying(LanAddress.Enumerate()).ToList();
    if (choices.Count > 1 && canAsk)
    {
        Console.WriteLine("EXVS2 Stand-in LM: first run. This PC has more than one network adapter:");
        for (var i = 0; i < choices.Count; i++) Console.WriteLine($"  {i + 1}. {choices[i].Address,-16} {choices[i].Interface}");
        Console.Write($"Which IP should your cabs use? [1-{choices.Count}, Enter = 1]: ");
        var pick = Console.ReadLine()?.Trim();
        var idx = int.TryParse(pick, out var pn) && pn >= 1 && pn <= choices.Count ? pn - 1 : 0;
        cfg.Listen = choices[idx].Address.ToString();
        Console.Write($"Save {cfg.Listen} to standin.json so you aren't asked again? [Y/n]: ");
        var yn = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (yn is null or "" or "y" or "yes")
        {
            try { File.WriteAllText(configPath, ConfigFileWriter.SetValue(null, "listen", cfg.Listen)); configFound = true; Console.WriteLine($"Saved to {configPath}."); }
            catch (Exception ex) { Console.WriteLine($"Couldn't save ({ex.Message}); using it for this run only."); }
        }
    }
}

IPAddress listen;
if (string.Equals(cfg.Listen, StandinConfig.AutoListen, StringComparison.OrdinalIgnoreCase))
{
    var picked = LanAddress.PickPrimary();
    if (picked is null) return Fatal("No network connection was found on this PC.", "Connect to your network (cable or Wi-Fi), or set \"listen\" in standin.json to the IP your cabs use.");
    listen = picked;
}
else listen = IPAddress.Parse(cfg.Listen);

var basePort = (ushort)cfg.DiscoveryPort;
var seatCount = cfg.Seats;
var sessionPort = (ushort)cfg.SessionPort;
var announceMs = cfg.AnnounceIntervalMs;
var respond = cfg.Respond;
uint fallbackGroup = cfg.Group;
var sessionMode = cfg.SessionMode; // off | respond
var tickMs = cfg.TickMs;
var idleStopSeconds = 120;
var sendSessionRequest = cfg.SessionRequestOnHello; // real LM sends type 0 only after the cab's type 13
var periodicControl = cfg.PeriodicControl;
string? serialFile = string.IsNullOrWhiteSpace(cfg.LmSerialFile) ? null : cfg.LmSerialFile;
var allowCabs = cfg.BuildAllowList();
var interactive = !cfg.Headless;
var startedUtc = DateTime.UtcNow;
var pendingRestart = new List<string>();
StandinConfig? savedCfg = null; // what standin.json + command line say now (may include restart-only changes)

// Relative paths in the config resolve against the config file's folder (normally the exe folder).
var configDir = Path.GetDirectoryName(configPath)!;
string Resolve(string p) => Path.IsPathRooted(p) ? p : Path.GetFullPath(Path.Combine(configDir, p));
if (!string.IsNullOrWhiteSpace(cfg.LmSerialFile)) { cfg.LmSerialFile = Resolve(cfg.LmSerialFile); serialFile = cfg.LmSerialFile; }
var logDir = string.IsNullOrWhiteSpace(cfg.LogDir) ? AppContext.BaseDirectory : Resolve(cfg.LogDir);
var logPath = cfg.LogFile is { Length: > 0 } lf0 ? Path.GetFullPath(lf0) : Path.Combine(logDir, $"standin-{DateTime.Now:yyyyMMdd-HHmmss}.log");
var logFamily = cfg.LogFile is { Length: > 0 } ? Path.GetFileNameWithoutExtension(logPath) : "standin-";
LogLevels.TryParse(cfg.LogLevel, out var startLevel);
StandinLog log;
try { log = new StandinLog(logPath, logFamily, startLevel, cfg.RawPackets, (long)cfg.LogMaxSizeMb * 1024 * 1024, cfg.LogMaxFiles); }
catch (Exception ex) { Console.Error.WriteLine($"Cannot open log {logPath}: {ex.Message}"); return 2; }
ConsoleUi? ui = null;
log.ConsoleSink = (level, line) => ui?.Detail(line);
var cabNames = new CabNames();
var throttle = new EventThrottle(TimeSpan.FromSeconds(30));
long selfEchoes = 0;
void EventOnce(string key, string line, LogLevel level = LogLevel.Info)
{
    if (!throttle.Allow(key, out var hidden)) { log.Debug(line + " (repeat hidden on console)"); return; }
    var text = EventThrottle.WithSuppressed(line, hidden);
    if (level == LogLevel.Warn) log.Warn(text); else if (level == LogLevel.Error) log.Error(text); else log.Event(text);
}

// Detail lines (protocol trace) go to the file at debug level; raw hex only when rawPackets is on.
void Log(string line) => log.Debug(line);
void Raw(string line) => log.Raw(line);

var banner = $"EXVS2 LM stand-in {typeof(StandinConfig).Assembly.GetName().Version} (clean-room prototype)";
log.Always(banner);
foreach (var l in cfg.Describe(listen, configFound ? configPath : $"{configPath} (not found; defaults)", logPath)) log.Always("  " + l);
if (serialFile is not null && !File.Exists(serialFile)) log.Always("WARN lmSerialFile not found; using a blank serial");

log.Always($"start pid={Environment.ProcessId} listen={listen} discovery={basePort}+{seatCount - 1} session={sessionPort} announceMs={announceMs} respond={respond} group(fallback)={fallbackGroup} sessionMode={sessionMode} allowCab={allowCabs} (EXPERIMENTAL) tickMs={tickMs:F2} log={logPath}");

// One stand-in per IP. The sockets use SO_REUSEADDR (so it can share ports with other programs
// such as a cab running under Wine on the same PC), which would let a second copy bind silently.
FileStream? instanceLock = null;
try
{
    // FileShare.None takes an exclusive lock (flock on Linux) that the OS drops if we crash.
    instanceLock = new FileStream(Path.Combine(Path.GetTempPath(), FriendlyText.InstanceLockName(listen.ToString()) + ".lock"),
        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
}
catch (IOException) { return Fatal(FriendlyText.AlreadyRunning(listen.ToString())); }
catch (Exception ex) { log.Warn($"single-instance check unavailable: {ex.Message}"); }
GC.KeepAlive(instanceLock);

var ports = Enumerable.Range(basePort, seatCount).Select(p => (ushort)p).Append(sessionPort).Distinct().ToList();
var sockets = new Dictionary<ushort, UdpClient>();
SocketException? bindError = null;
ushort? bindErrorPort = null;
foreach (var p in ports)
{
    try
    {
        var s = new UdpClient(AddressFamily.InterNetwork);
        s.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        s.Client.Bind(new IPEndPoint(listen, p));
        s.EnableBroadcast = true;
        if (OperatingSystem.IsWindows())
        {
            try { s.Client.IOControl(-1744830452 /* SIO_UDP_CONNRESET off */, new byte[] { 0 }, null); } catch { }
        }

        sockets[p] = s;
        Log($"bound udp {listen}:{p}");
    }
    catch (Exception ex)
    {
        log.Error($"cannot bind UDP {listen}:{p}: {ex.Message}");
        bindError ??= ex as SocketException;
        bindErrorPort ??= p;
    }
}

// Linux/macOS: a socket bound to one IP does not receive broadcasts, so add receive-only
// sockets bound to the broadcast address(es) on the same ports. Replies always go out from the
// sockets bound to the stand-in's own IP. No-op on Windows.
var broadcastSockets = new List<(ushort Port, UdpClient Socket)>();
foreach (var baddr in BroadcastBinding.ExtraReceiveAddresses(listen, OperatingSystem.IsWindows(), BroadcastBinding.LocalMask(listen)))
{
    foreach (var p in ports)
    {
        try
        {
            var b = new UdpClient(AddressFamily.InterNetwork);
            b.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            b.Client.Bind(new IPEndPoint(baddr, p));
            broadcastSockets.Add((p, b));
            Log($"bound udp {baddr}:{p} (broadcast receive)");
        }
        catch (Exception ex)
        {
            log.Warn($"cannot bind broadcast receive {baddr}:{p}: {ex.Message}; cabs on this LAN may not find the stand-in");
        }
    }
}

if (!sockets.ContainsKey(basePort) || bindError is not null)
{
    log.Error($"discovery port {basePort} not bound on {listen}; is the IP on this PC and is another LM running? Exiting.");
    log.Dispose();
    return Fatal(FriendlyText.BindFailure(listen.ToString(), bindErrorPort ?? basePort, bindError?.SocketErrorCode));
}

var discoverySocket = sockets[basePort];
sockets.TryGetValue(sessionPort, out var sessionSocket);
var discovery = new DiscoveryService(listen, basePort, sessionPort, fallbackGroup) { AllowedCabs = allowCabs };
var ignoredLogged = new ConcurrentDictionary<string, int>();
var handler = new MinimalUlgHandler();
string? lmSerial = null;
if (serialFile is not null && File.Exists(serialFile)) lmSerial = File.ReadAllText(serialFile).Trim();
var responder = new LmBootResponder(listen, sessionPort, lmSerial) { BootSettings = cfg.LmSettings is { IsEmpty: false } bs ? bs : null };
// [2026-11-24] Peer sync (lmSettings.peerSync, default on since 2026-12-04): live 9r, ctl 13 peer list, clock mesh.
// A tracking list is always shared so a joining cab can be sent id 3 for the cabs already here even when the mesh
// is off (live 2026-11-25 15:13 PT: only later cabs showed up on the in-store team list). One responder per cab.
var peerTerminals = new LmTerminalHub();
var mesh = LmBootSettings.PeerSyncFor(cfg.LmSettings);
var lanMatching = mesh && LmBootSettings.LanMatchingFor(cfg.LmSettings);
LmBootResponder ResponderFor(LinkState l) => l.Responder ??= new LmBootResponder(listen, sessionPort, lmSerial)
{
    BootSettings = responder.BootSettings, Notice15DelayMs = responder.Notice15DelayMs, Terminals = peerTerminals, PeerSync = mesh, LanMatching = lanMatching, LiveMonitor = LmBootSettings.LiveMonitorFor(cfg.LmSettings),
    KeepNamesOnLeave = LmBootSettings.KeepNamesOnLeaveFor(cfg.LmSettings),
};
foreach (var l in (cfg.LmSettings ?? new LmBootSettings()).Describe()) log.Always("  lm setting  : " + l);
if (cfg.LmSettings?.Raw is { Count: > 0 }) log.Warn("lmSettings.raw writes UNVERIFIED bytes into the boot info; cabs may misbehave");
if (cfg.LmSettings?.Groups is { } lg && lg.Any(g => g?.BattleMode is int m && m != 0))
    log.Warn("lmSettings: battleMode other than 0 selects in-store (LAN) play on the real game; online matching may not start");
if (lanMatching) log.Warn("lmSettings.lanMatching is on (EXPERIMENTAL): no effect yet; the clock mesh between cabs now comes with peerSync");
else if (cfg.LmSettings?.LanMatching == true) log.Warn("lmSettings.lanMatching needs peerSync on; it is off");
log.Always($"lm id=0x{responder.LmId:X8} serial={(lmSerial is null ? "placeholder" : "from file (not logged)")}");
{
    var o = listen.GetAddressBytes();
    handler.LmTerminalId = 0x00026440u | ((uint)o[^1] << 24);
}
uint outboundSeq = 1;
var seqLock = new object();
var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
// SIGTERM (systemd stop, `kill`, docker stop) shuts down cleanly like Ctrl+C. Works on Windows too (console close).
using var sigTerm = System.Runtime.InteropServices.PosixSignalRegistration.Create(
    System.Runtime.InteropServices.PosixSignal.SIGTERM, c => { c.Cancel = true; cts.Cancel(); });

var cabSessionPorts = new ConcurrentDictionary<string, IPEndPoint>();
var links = new ConcurrentDictionary<string, LinkState>();
var seatGuard = new SeatGuard(SeatGuard.Parse(cfg.SeatConflict));
long NowMs() => Environment.TickCount64;

/// <summary>False = drop this packet: its seat is held by another live cab (seatConflict keep).</summary>
bool SeatAllows(IPEndPoint cabSession, bool claim)
{
    var d = claim ? seatGuard.Claim(cabSession, NowMs()) : seatGuard.Peek(cabSession, NowMs());
    if (d.Verdict == SeatVerdict.Allow || d.Holder is null || d.Seat is not int seat) return true;
    if (d.Verdict == SeatVerdict.Refuse)
    {
        if (throttle.Allow($"seat:{seat}:{cabSession.Address}", out _))
        {
            log.Warn(EventText.SeatTaken(seat, CabLabel(d.Holder), d.Holder.Address, cabSession.Address));
            ui?.Notify(FriendlyText.SeatTaken(seat, cabNames.Number(d.Holder), cabSession.Address.ToString()), LogLevel.Warn);
        }
        return false;
    }
    if (!claim) return true;
    if (links.TryRemove(d.Holder.ToString(), out var old)) old.Ticking = false;
    log.Warn(EventText.SeatReplaced(seat, CabLabel(d.Holder), d.Holder.Address, cabSession.Address));
    ui?.Notify(FriendlyText.SeatReplaced(seat, cabNames.Number(d.Holder), cabSession.Address.ToString()), LogLevel.Warn);
    return true;
}

string CabLabel(IPEndPoint ep) => cabNames.Name(ep);

static void Touch(LinkState link, string what) { link.LastMsg = what; link.LastMsgUtc = DateTime.UtcNow; }

static string Age(DateTime? utc)
{
    if (utc is null) return "-";
    var t = DateTime.UtcNow - utc.Value;
    return t.TotalSeconds < 60 ? $"{t.TotalSeconds:F0}s" : t.TotalMinutes < 60 ? $"{(int)t.TotalMinutes}m{t.Seconds:D2}s" : $"{(int)t.TotalHours}h{t.Minutes:D2}m";
}
var selfLogged = 0;

async Task Send(UdpClient s, ushort localPort, byte[] data, IPEndPoint to, string why, bool logIt = true)
{
    try
    {
        await s.SendAsync(data, data.Length, to);
        if (logIt) Raw($"SEND lp={localPort} to={to} len={data.Length} why={why} hex={Convert.ToHexString(data)}");
    }
    catch (Exception ex)
    {
        log.Error($"SEND FAILED lp={localPort} to={to} why={why}: {ex.Message}");
        if (throttle.Allow($"sendfail:{to.Address}", out _)) ui?.Notify(FriendlyText.SendFailed(to.Address.ToString()), LogLevel.Warn);
    }
}

LinkState GetLink(IPEndPoint peer) => links.GetOrAdd(peer.ToString(), _ => new LinkState(peer));

void StartTicks(LinkState link)
{
    if (link.Ticking) return;
    link.Ticking = true;
    link.ConnectedUtc = DateTime.UtcNow;
    EventOnce($"conn:{link.Peer}", EventText.Connected(CabLabel(link.Peer), EventText.Seat(link.Peer), link.Peer.Address));
    ui?.Notify(FriendlyText.Joined(cabNames.Number(link.Peer), link.Peer.Address.ToString()));
    Log($"LINK established peer={link.Peer} ch={link.Channel} acceptTail={link.AcceptTail} -> starting 60Hz link frames");
    _ = Task.Run(() => TickLoop(link));
}

async Task TickLoop(LinkState link)
{
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(tickMs));
    try
    {
        while (await timer.WaitForNextTickAsync(cts.Token))
        {
            if (!link.Ticking) return;
            var quietS = (DateTime.UtcNow - link.LastActivityUtc).TotalSeconds;
            if (quietS > LmTerminalHub.LinkLostSeconds && link.Responder?.LinkLost() is { } left)
            {
                // [2026-11-24, GAPS G4] Like the official LM: after 20 s without a packet the other cabs hear this
                // terminal is gone. The link itself stays until idleStopSeconds.
                log.Event($"{CabLabel(link.Peer)}: no packets for {LmTerminalHub.LinkLostSeconds}s, told the other cabs it left");
                foreach (var other in links.Values.Where(l => l.Ticking && !ReferenceEquals(l, link)).ToList())
                    await SendReliable(other, sessionSocket!, sessionPort, other.Peer, other.Channel, left with { ToOthers = false, Why = left.Why + $" (from {link.Peer})" });
            }
            if (quietS > idleStopSeconds)
            {
                log.Event(EventText.Disconnected(CabLabel(link.Peer), $"timeout, no packets for {idleStopSeconds}s"));
                ui?.Notify(FriendlyText.Left(cabNames.Number(link.Peer), idleStopSeconds), LogLevel.Warn);
                Log($"LINK stop peer={link.Peer} (sent {link.TicksSent} ticks)");
                links.TryRemove(link.Peer.ToString(), out _);
                seatGuard.Release(link.Peer);
                return;
            }

            byte[] frame;
            var resent = 0;
            var periodic = false;
            var bigResends = new List<byte[]>();
            lock (link)
            {
                var parts = new List<byte[]>();
                foreach (var m in link.Unacked)
                {
                    if ((DateTime.UtcNow - m.LastSentUtc).TotalMilliseconds >= 250)
                    {
                        foreach (var part in m.Parts)
                        {
                            if (part.Length > 200) bigResends.Add(part); else parts.Add(part);
                        }

                        m.LastSentUtc = DateTime.UtcNow;
                        resent++;
                    }
                }

                if (periodicControl && respond && link.HelloDone && (DateTime.UtcNow - link.LastControlUtc).TotalSeconds >= 8)
                {
                    // Real LM sends a kind-0 type-0 request every ~8 s; the cab answers with flag 1.
                    link.LastControlUtc = DateTime.UtcNow;
                    var seq = ++link.OutboundSeq;
                    var msg = SessionFraming.EncodeMessage(seq, link.Channel, ControlMessages.SessionRequest(link.PeerId, link.ConnParam), ControlMessages.Kind);
                    link.Unacked.Add(new Outbound(seq, new List<byte[]> { msg }) { LastSentUtc = DateTime.UtcNow });
                    parts.Add(msg);
                    periodic = true;
                }

                parts.Add(LinkFrames.EncodeTick(link.HighestReceived, link.Counter++, link.LastPeerPing, link.Channel));
                frame = LinkFrames.Concat(parts.ToArray());
            }

            foreach (var big in bigResends) await Send(sessionSocket!, sessionPort, big, link.Peer, "resend-fragment", logIt: false);
            var n = ++link.TicksSent;
            await Send(sessionSocket!, sessionPort, frame, link.Peer, $"link-tick#{n}{(resent > 0 ? $" +resend{resent}" : "")}{(periodic ? " +control-request type=0" : "")}", logIt: n <= 120 || n % 60 == 0 || resent > 0 || periodic);
        }
    }
    catch (OperationCanceledException) { }
}

async Task SendReliable(LinkState link, UdpClient s, ushort localPort, IPEndPoint to, byte channel, LmOutbound o)
{
    List<byte[]> parts;
    uint seq;
    lock (link)
    {
        seq = ++link.OutboundSeq;
        parts = SessionFraming.EncodeReliable(seq, channel, o.Payload, o.Kind);
        link.Unacked.Add(new Outbound(seq, parts) { LastSentUtc = DateTime.UtcNow });
    }

    for (var k = 0; k < parts.Count; k++)
        await Send(s, localPort, parts[k], to, $"{o.Why} seq={seq} kind={o.Kind} len={o.Payload.Length}{(parts.Count > 1 ? $" frag={k + 1}/{parts.Count}" : "")}");
}

async Task HandleSession(ushort localPort, UdpClient s, IPEndPoint from, byte[] data)
{
    List<SessionRecord> records;
    try { records = SessionFraming.Decode(data); }
    catch (Exception ex) { EventOnce($"bad:{from}", EventText.BadPacket(CabLabel(from), ex.Message), LogLevel.Warn); return; }

    var link = GetLink(from);
    lock (link) { link.LastActivityUtc = DateTime.UtcNow; }
    var connectSeen = false;
    var nonConnectSeen = false;

    foreach (var rec in records)
    {
        var quiet = rec.Kind is SessionRecordKind.Connect && link.ConnectCount > 20;
        if (!quiet) Raw($"  record kind={rec.Kind} sub=0x{rec.Subtype:X2} ch={rec.Channel} seq={rec.Sequence} payloadLen={rec.Payload.Length} raw={Convert.ToHexString(rec.Raw)}");
        switch (rec.Kind)
        {
            case SessionRecordKind.Connect:
                connectSeen = true;
                link.Channel = rec.Channel;
                break;
            case SessionRecordKind.Ack:
                nonConnectSeen = true;
                lock (link) { link.Unacked.RemoveAll(m => m.Sequence <= rec.Sequence); }
                break;
            case SessionRecordKind.Ping:
                nonConnectSeen = true;
                break;
            case SessionRecordKind.Message:
            case SessionRecordKind.Other when rec.Raw.Length >= SessionFraming.MessageHeaderLength && rec.Raw[0] == SessionFraming.MessageTag:
                // Every c4 record (any kind) shares one reliable sequence space per channel.
                nonConnectSeen = true;
                lock (link) { if (rec.Sequence == link.HighestReceived + 1) link.HighestReceived = rec.Sequence; }
                if (!link.SeenSequences.Add(rec.Sequence) || !respond) break;
                var outs = new List<LmOutbound>();
                if (rec.Subtype == ControlMessages.Kind && ControlMessages.TryParse(rec.Payload, out var ctl))
                {
                    Log($"  control kind=0 type={ctl.Type} flag={ctl.Flag} size={ctl.Payload.Length}");
                    Touch(link, $"control {ctl.Type}");
                    if (ctl.Type == 3 && ctl.Flag == 0) { log.Event(EventText.ExitSave(CabLabel(from))); ui?.Notify(FriendlyText.ExitSave(cabNames.Number(from))); }
                    if (ctl.Type == ControlMessages.TypeHello && ctl.Flag == 0)
                    {
                        link.ConnParam = ctl.U32(32);
                        link.PeerId = ctl.U32(28);
                        link.HelloDone = true;
                        link.LastControlUtc = DateTime.UtcNow;
                    }

                    outs.AddRange(ResponderFor(link).OnControl(rec.Payload));
                    if (ctl.Type == ControlMessages.TypeHello && ctl.Flag == 0 && sendSessionRequest)
                        outs.Add(new LmOutbound(0, ControlMessages.SessionRequest(link.PeerId, link.ConnParam), "control-request type=0 (on hello)"));
                }
                else if (rec.Subtype == SessionFraming.MessageKind && (UlgEnvelope.TryUnwrap(rec.Payload, out var ulg) || UlgMessage.TryParse(rec.Payload, out ulg)))
                {
                    Log($"  ulg id={ulg.Id} flag={ulg.Flag} bodyLen={ulg.Body.Length}");
                    Touch(link, EventText.MessageName(ulg.Id) + (ulg.Id == 8 && rec.Payload.Length > 28 ? $" ({EventText.StatusName(rec.Payload[28])})" : ""));
                    if (ulg.Id == 11 && ulg.Flag == 0) { link.Cards++; log.Event(EventText.CardInserted(CabLabel(from))); ui?.Notify(FriendlyText.CardIn(cabNames.Number(from))); }
                    if (ulg.Id == 8 && rec.Payload.Length > 28)
                    {
                        var st = rec.Payload[28];
                        if (link.State != st) { link.State = st; EventOnce($"st:{from}:{st}", EventText.Status(CabLabel(from), st)); }
                    }
                    var r = ResponderFor(link).OnUlg(rec.Payload);
                    if (r.Count > 0) outs.AddRange(r);
                    else if (ulg.Id == UlgIds.NoticeTournamentState) Log("  (cab app-ack; no reply)");
                    else
                    {
                        var fb = handler.Replies(ulg);
                        if (fb.Count == 0) EventOnce($"unans:{from}:{ulg.Id}", EventText.Unanswered(CabLabel(from), ulg.Id, rec.Payload.Length), LogLevel.Warn);
                        foreach (var m in fb) outs.Add(new LmOutbound(SessionFraming.MessageKind, UlgEnvelope.Wrap(m), $"ulg-reply id={m.Id} flag={m.Flag} (placeholder)"));
                    }
                }
                else if (rec.Subtype == 4)
                {
                    Log($"  clock kind=4 len={rec.Payload.Length}");
                    outs.AddRange(ResponderFor(link).OnClock(rec.Payload));
                }
                else
                {
                    EventOnce($"kind:{from}:{rec.Subtype}", EventText.UnknownKind(CabLabel(from), rec.Subtype, rec.Payload.Length), LogLevel.Warn);
                }

                foreach (var o in outs)
                {
                    if (o.ToOthers)
                    {
                        foreach (var other in links.Values.Where(l => l.Ticking && !ReferenceEquals(l, link)).ToList())
                            await SendReliable(other, s, localPort, other.Peer, other.Channel, o with { ToOthers = false, Why = o.Why + $" (from {from})" });
                        continue;
                    }

                    if (o.DelayMs > 0)
                    {
                        _ = Task.Run(async () => { await Task.Delay(o.DelayMs); await SendReliable(link, s, localPort, from, rec.Channel, o); });
                    }
                    else
                    {
                        await SendReliable(link, s, localPort, from, rec.Channel, o);
                    }
                }

                break;
        }
    }

    foreach (var c in LinkFrames.PeerPingCounters(records))
    {
        lock (link) { link.LastPeerPing = c; }
    }

    if (sessionMode == "off") return;

    if (connectSeen && !nonConnectSeen)
    {
        link.ConnectCount++;
        if (link.Ticking)
        {
            // Cab went back to connect requests: reset and accept again.
            EventOnce($"reconn:{from}", EventText.Reconnecting(CabLabel(from)));
            ui?.Notify(FriendlyText.Reconnecting(cabNames.Number(from)));
            link.Ticking = false;
            lock (link) { link.ResetSession(); }
        }

        link.FirstConnectUtc ??= DateTime.UtcNow;
        if ((DateTime.UtcNow - link.FirstConnectUtc.Value).TotalSeconds > 2 && link.AcceptTailSwitches < 20)
        {
            // Still asking after 2s: try the other guess for the accept tail.
            link.AcceptTail = link.AcceptTail == 1u ? 2u : 1u;
            link.FirstConnectUtc = DateTime.UtcNow;
            link.AcceptTailSwitches++;
            Log($"  accept not taken after 2s; switching acceptTail -> {link.AcceptTail}");
        }

        var reply = LinkFrames.EncodeConnectReply(link.Channel, from.Address, (ushort)from.Port, link.AcceptTail);
        lock (link) { link.Counter = 1; }
        await Send(s, localPort, reply, from, $"connect-accept#{link.ConnectCount} tail={link.AcceptTail}", logIt: link.ConnectCount <= 20 || link.ConnectCount % 60 == 0);
        return;
    }

    if (nonConnectSeen && !link.Ticking)
    {
        // Normally after our accept; also adopts a cab whose link was set up by an earlier
        // stand-in process (it keeps sending pings/c4 and would time out in ~5 s without acks).
        if (link.ConnectCount == 0) Log($"LINK adopt peer={from} (traffic without a connect request)");
        StartTicks(link);
    }
}

async Task ReceiveLoop(ushort localPort, UdpClient s)
{
    while (!cts.IsCancellationRequested)
    {
        UdpReceiveResult r;
        try { r = await s.ReceiveAsync(cts.Token); }
        catch (OperationCanceledException) { break; }
        catch (SocketException ex) { log.Warn($"RECV ERROR lp={localPort}: {ex.SocketErrorCode} {ex.Message}"); continue; }

        var data = r.Buffer;
        var from = r.RemoteEndPoint;
        // Self echo = our own LM announce or anything from our own session port. A cab on this PC that shares the
        // LM address (single IP) sends from the same IP, so the IP alone is not enough.
        if (from.Address.Equals(listen) && (from.Port == sessionPort
            || (DiscoveryPacket.TryParse(data, out var selfAnn) && selfAnn.IsLm && selfAnn.Address.Equals(listen))))
        {
            Interlocked.Increment(ref selfEchoes);
            if (Interlocked.Increment(ref selfLogged) <= 20)
                Raw($"RECV lp={localPort} from={from} (self, only first 20 logged) len={data.Length} hex={Convert.ToHexString(data)}");
            continue;
        }

        if (!allowCabs.Allows(from.Address))
        {
            // Not one of our cabs (--allow-cab): never reply, never adopt a session link.
            if (ignoredLogged.AddOrUpdate(from.Address.ToString(), 1, (_, c) => c + 1) <= 5)
                EventOnce($"ign:{from.Address}", EventText.Ignored(from.Address));
            continue;
        }

        var isRepeatConnect = data.Length == SessionFraming.ConnectLength && LinkFrames.IsHello(data)
            && links.TryGetValue(from.ToString(), out var lk) && lk.ConnectCount > 20 && lk.ConnectCount % 60 != 0;
        if (!isRepeatConnect) Raw($"RECV lp={localPort} from={from} len={data.Length} hex={Convert.ToHexString(data)}");

        if (DiscoveryPacket.TryParse(data, out var announce))
        {
            if (announce.IsLm)
            {
                // Another LM (real or stand-in) on this LAN: cabs get 21-11.
                if (throttle.Allow($"otherlm:{from.Address}", out _)) { log.Warn($"another LM announcing from {from.Address}"); ui?.ShowError(FriendlyText.AnotherLm(from.Address.ToString())); }
                continue;
            }
            Log($"  discovery announcer={announce.Address}:{announce.Port} flag={announce.Flag} group={announce.Group} role={announce.Role} index={announce.TerminalIndex} sessionPort={announce.SessionPort}");
            if (!respond) continue;
            if (announce.Address is { } annAddr)
            {
                var annPort = announce.SessionPort != 0 ? announce.SessionPort : (ushort)(DiscoveryPacket.ClientSessionPortBase + announce.TerminalIndex);
                if (!SeatAllows(new IPEndPoint(annAddr, annPort), claim: false)) continue; // seat held by another live cab: stay silent
            }
            var reply = discovery.TryBuildReply(data, out var cab);
            if (reply is null || cab is null) { Log("  (not a cab announce; no reply)"); continue; }
            await Send(discoverySocket, basePort, reply, new IPEndPoint(cab.Address, basePort), $"discovery-reply group={discovery.CurrentGroup}");
            var sp = cab.SessionPort != 0 ? cab.SessionPort : (ushort)(DiscoveryPacket.ClientSessionPortBase + cab.TerminalIndex);
            var cabSession = new IPEndPoint(cab.Address, sp);
            cabSessionPorts.TryAdd(cabSession.ToString(), cabSession);
            EventOnce($"disc:{cabSession}", EventText.Discovery(CabLabel(cabSession), cab.Address, announce.Group, sp));
            continue;
        }

        if (localPort == sessionPort && sessionSocket is not null)
        {
            if (!SeatAllows(from, claim: true)) continue;
            await HandleSession(localPort, sessionSocket, from, data);
        }
    }
}

async Task AnnounceLoop()
{
    var n = 0;
    while (!cts.IsCancellationRequested)
    {
        if (announceMs <= 0) { try { await Task.Delay(1000, cts.Token); } catch (OperationCanceledException) { break; } continue; }
        var payload = discovery.LocalAnnounce.ToBytes();
        var targets = Enumerable.Range(basePort, seatCount).Select(p => new IPEndPoint(IPAddress.Broadcast, p))
            .Concat(cabSessionPorts.Values.Select(c => new IPEndPoint(IPAddress.Broadcast, c.Port)))
            .ToList();
        foreach (var t in targets)
        {
            try { await discoverySocket.SendAsync(payload, payload.Length, t); }
            catch (Exception ex) { log.Warn($"ANNOUNCE FAILED to={t}: {ex.Message}"); }
        }

        if (n % 12 == 0) Log($"ANNOUNCE x{targets.Count} ports=[{string.Join(',', targets.Select(t => t.Port))}] group={discovery.CurrentGroup} (logged every 12th)");
        n++;
        try { await Task.Delay(announceMs, cts.Token); } catch (OperationCanceledException) { break; }
    }
}

// ---------- console UI ----------
string Reload()
{
    StandinConfig next;
    bool found;
    try { (next, found) = StandinConfig.Load(configPath); }
    catch (ConfigException ex) { return $"Reload failed, nothing changed: {ex.Message}"; }
    var errs = CommandLine.Apply(next, args).Concat(next.Validate()).ToList();
    if (errs.Count > 0) return "Reload failed, nothing changed: " + string.Join("; ", errs);
    if (!string.IsNullOrWhiteSpace(next.LmSerialFile)) next.LmSerialFile = Resolve(next.LmSerialFile);
    var live = StandinConfig.LiveChanges(cfg, next);
    var restart = StandinConfig.RestartRequired(cfg, next);
    LogLevels.TryParse(next.LogLevel, out var lv);
    log.Level = lv;
    log.RawPackets = next.RawPackets;
    log.MaxBytes = (long)next.LogMaxSizeMb * 1024 * 1024;
    log.MaxFiles = next.LogMaxFiles;
    allowCabs = next.BuildAllowList();
    discovery.AllowedCabs = allowCabs;
    seatGuard.Policy = SeatGuard.Parse(next.SeatConflict);
    announceMs = next.AnnounceIntervalMs;
    if (ui is not null)
    {
        ui.Verbose = next.Verbose;
        if (next.ConsoleColors != cfg.ConsoleColors) ui.SetColors(PickColors(next.ConsoleColors));
    }
    // Keep the running values for restart-only settings so status stays truthful; the file has the new ones.
    savedCfg = next.Clone();
    var keep = cfg;
    next.Listen = keep.Listen; next.Seats = keep.Seats; next.DiscoveryPort = keep.DiscoveryPort; next.SessionPort = keep.SessionPort;
    next.Group = keep.Group; next.SessionMode = keep.SessionMode; next.LmSerialFile = keep.LmSerialFile; next.LogDir = keep.LogDir; next.Headless = keep.Headless;
    pendingRestart = restart.Count > 0 ? restart : pendingRestart;
    cfg = next;
    log.Always($"reload ({(found ? configPath : "no file")}): live [{string.Join(", ", live)}] restart-needed [{string.Join(", ", restart)}]");
    var parts = new List<string> { live.Count == 0 ? "Reloaded; nothing to apply live." : $"Applied: {string.Join(", ", live)}." };
    if (restart.Count > 0) parts.Add($"Restart to use: {string.Join(", ", restart)}.");
    return string.Join(" ", parts);
}

void StartPrompt()
{
    var t = new Thread(() =>
    {
        while (!cts.IsCancellationRequested)
        {
            string? line;
            try { line = Console.ReadLine(); }
            catch (Exception ex) { log.Warn($"command prompt stopped ({ex.Message}); still running"); return; }
            if (line is null) { log.Event("stdin closed; command prompt off (still running; stop with Ctrl+C)"); return; }
            try { if (!ui!.Input(line)) { cts.Cancel(); return; } }
            catch (Exception ex) { ui?.Notify($"That didn't work: {ex.Message}", LogLevel.Error); }
        }
    }) { IsBackground = true, Name = "standin-prompt" };
    t.Start();
}

IReadOnlyList<CabRow> CabRows() => links.Values
    .Select(l => new CabRow(cabNames.Number(l.Peer), l.Peer.Address.ToString(), EventText.Seat(l.Peer), l.Ticking, l.State, l.Cards,
        l.ConnectedUtc is { } c ? DateTime.UtcNow - c : null))
    .OrderBy(r => r.Number).ToList();

IReadOnlyList<string> InfoLines()
{
    var up = DateTime.UtcNow - startedUtc;
    var list = new List<string>
    {
        $"uptime {(int)up.TotalHours}h{up.Minutes:D2}m | listen {listen} | discovery {basePort}-{basePort + seatCount - 1} | session {sessionPort}",
        $"seats used {links.Values.Count(l => l.Ticking)}/{seatCount} | cabs seen {cabSessionPorts.Count} | own broadcast echoes {Interlocked.Read(ref selfEchoes)}",
        $"log {log.CurrentPath} (level {LogLevels.Names[(int)log.Level]}, raw {(log.RawPackets ? "on" : "off")})",
    };
    foreach (var l in links.Values.OrderBy(l => l.Peer.Port))
        list.Add($"{CabLabel(l.Peer),-7} {l.Peer,-22} {(l.Ticking ? "linked" : "connecting"),-10} unacked {l.Unacked.Count,3} last {l.LastMsg ?? "-"} ({Age(l.LastMsgUtc)} ago)");
    return list;
}

string? HostCommand(ConsoleCommand c)
{
    switch (c.Kind)
    {
        case CommandKind.Log:
            log.RawPackets = c.Arg == "on";
            log.Always($"raw packet logging {c.Arg} (console)");
            return $"Raw packet logging {c.Arg} (log file only).";
        case CommandKind.LogLevel:
            LogLevels.TryParse(c.Arg, out var lv);
            log.Level = lv;
            log.Always($"log level {c.Arg} (console)");
            return $"Log detail set to {c.Arg}.";
        case CommandKind.Reload: return Reload();
        case CommandKind.Details: cfg.Verbose = ui!.Verbose; return null;
        default: return null;
    }
}

SaveResult SaveSetting(SettingDef def, StandinConfig next)
{
    try
    {
        var text = File.Exists(configPath) ? File.ReadAllText(configPath) : null;
        File.WriteAllText(configPath, ConfigFileWriter.SetValue(text, def.Key, def.FileValue(next)));
    }
    catch (Exception ex) { return new SaveResult(false, $"Couldn't save to {configPath}: {ex.Message}"); }
    log.Always($"settings menu: {def.Key} saved");
    var msg = Reload();
    var overridden = CommandLine.Overrides(args, def.Key);
    return new SaveResult(true, (def.Live ? "Applied now." : def.Key == "lmSettings" ? "Restart the stand-in, then reboot the cabs, to use it." : "Restart the stand-in to use it.")
        + (overridden ? " (The command line overrides this while it's running.)" : "")
        + (msg.StartsWith("Reload failed", StringComparison.Ordinal) ? " " + msg : ""));
}

var vtOk = WindowsConsole.TryEnableVt();
ColorMode PickColors(bool consoleColors) =>
    Ansi.Detect(consoleColors, Console.IsOutputRedirected, Environment.GetEnvironmentVariable, OperatingSystem.IsWindows(), vtOk);

var mode = PickColors(cfg.ConsoleColors);
(int, int) WindowSize() { try { return (Console.WindowWidth > 0 ? Console.WindowWidth : 80, Console.WindowHeight > 0 ? Console.WindowHeight : 25); } catch { return (80, 25); } }
ui = new ConsoleUi(Console.Out, mode, fullScreen: interactive && !Console.IsOutputRedirected && !Console.IsInputRedirected, new UiSource
{
    Version = version,
    Listen = () => listen.ToString(),
    Seats = () => seatCount,
    Cabs = CabRows,
    Info = InfoLines,
    Command = HostCommand,
    NewSettingsMenu = () => new SettingsMenu(() => savedCfg ?? cfg, () => LanAddress.Qualifying(LanAddress.Enumerate()).Select(c => (c.Interface, c.Address)).ToList(), SaveSetting, configPath),
}, WindowSize) { Verbose = cfg.Verbose, Headless = !interactive };
log.Always($"console: mode={mode} fullscreen={ui.FullScreen} vt={vtOk}");
ui.Start();

var tasks = sockets.Select(kv => ReceiveLoop(kv.Key, kv.Value)).ToList();
tasks.AddRange(broadcastSockets.Select(b => ReceiveLoop(b.Port, b.Socket)));
tasks.Add(AnnounceLoop());
if (interactive) StartPrompt();
await Task.WhenAll(tasks);
ui.Stop();
log.Event("stopping");
Console.WriteLine("EXVS2 Stand-in LM stopped.");
foreach (var s in sockets.Values) { try { s.Dispose(); } catch { } }
foreach (var (_, b) in broadcastSockets) { try { b.Dispose(); } catch { } }
instanceLock?.Dispose();
log.Dispose();
return 0;

sealed class LinkState(IPEndPoint peer)
{
    public IPEndPoint Peer { get; } = peer;
    public byte Channel { get; set; } = 1;
    public uint HighestReceived { get; set; }
    public uint OutboundSeq { get; set; }
    public uint ConnParam { get; set; }
    public uint PeerId { get; set; }
    public uint Counter { get; set; } = 1;
    public uint? LastPeerPing { get; set; }
    public uint AcceptTail { get; set; } = 1; // real LM accept tail (2 = p2p peer)
    public int AcceptTailSwitches { get; set; }
    public DateTime? FirstConnectUtc { get; set; }
    public int ConnectCount { get; set; }
    public bool Ticking { get; set; }
    public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;
    public HashSet<uint> SeenSequences { get; } = new();
    public List<Outbound> Unacked { get; } = new();
    public int TicksSent;
    public bool HelloDone { get; set; }
    public DateTime LastControlUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ConnectedUtc { get; set; }
    public string? LastMsg { get; set; }
    public DateTime? LastMsgUtc { get; set; }
    public byte? State { get; set; }
    public int Cards { get; set; }
    /// <summary>[2026-11-24] This cab's own LM responder when peer sync is on (null = the shared one).</summary>
    public LmBootResponder? Responder { get; set; }

    public void ResetSession()
    {
        HighestReceived = 0; OutboundSeq = 0; Counter = 1; LastPeerPing = null;
        SeenSequences.Clear(); Unacked.Clear(); FirstConnectUtc = null; HelloDone = false;
    }
}

sealed class Outbound(uint sequence, List<byte[]> parts)
{
    public uint Sequence { get; } = sequence;
    public List<byte[]> Parts { get; } = parts;
    public DateTime LastSentUtc { get; set; }
}
