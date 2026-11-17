using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Exvs2LmStandin.Cli;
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

// ---------- configuration: standin.json (optional) + command line ----------
if (CommandLine.WantsHelp(args)) { Console.WriteLine(CommandLine.Usage); return 0; }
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
    Console.Error.WriteLine($"Config error: {ex.Message}");
    return 2;
}

var argErrors = CommandLine.Apply(cfg, args);
var cfgErrors = argErrors.Concat(cfg.Validate()).ToList();
if (cfgErrors.Count > 0)
{
    Console.Error.WriteLine($"Config error{(cfgErrors.Count > 1 ? "s" : "")} ({(configFound ? configPath : "defaults")} + command line):");
    foreach (var e in cfgErrors) Console.Error.WriteLine($"  - {e}");
    return 2;
}

IPAddress listen;
if (string.Equals(cfg.Listen, StandinConfig.AutoListen, StringComparison.OrdinalIgnoreCase))
{
    var picked = LanAddress.PickPrimary();
    if (picked is null) { Console.Error.WriteLine("Config error: listen is \"auto\" but no LAN IPv4 with a gateway was found; set listen to an IP."); return 2; }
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
var consoleLock = new object();
var useColor = cfg.ConsoleColors && !Console.IsOutputRedirected;
log.ConsoleSink = (level, line) =>
{
    lock (consoleLock)
    {
        try
        {
            if (useColor && level <= LogLevel.Warn) Console.ForegroundColor = level == LogLevel.Error ? ConsoleColor.Red : ConsoleColor.Yellow;
            Console.WriteLine(line);
        }
        catch { }
        finally { if (useColor && level <= LogLevel.Warn) { try { Console.ResetColor(); } catch { } } }
    }
};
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
lock (consoleLock)
{
    Console.WriteLine(banner);
    foreach (var l in cfg.Describe(listen, configFound ? configPath : $"{configPath} (not found; defaults)", logPath)) Console.WriteLine("  " + l);
    if (serialFile is not null && !File.Exists(serialFile)) Console.WriteLine($"  WARN lmSerialFile not found; using a blank serial");
    Console.WriteLine(interactive ? "Type 'help' for commands." : "Headless: no command prompt; stop with Ctrl+C or by ending the process.");
}

log.Always($"start pid={Environment.ProcessId} listen={listen} discovery={basePort}+{seatCount - 1} session={sessionPort} announceMs={announceMs} respond={respond} group(fallback)={fallbackGroup} sessionMode={sessionMode} allowCab={allowCabs} (EXPERIMENTAL) tickMs={tickMs:F2} log={logPath}");

var ports = Enumerable.Range(basePort, seatCount).Select(p => (ushort)p).Append(sessionPort).Distinct().ToList();
var sockets = new Dictionary<ushort, UdpClient>();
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
    }
}

if (!sockets.ContainsKey(basePort))
{
    log.Error($"discovery port {basePort} not bound on {listen}; is the IP on this PC and is another LM running? Exiting.");
    log.Dispose();
    return 1;
}

var discoverySocket = sockets[basePort];
sockets.TryGetValue(sessionPort, out var sessionSocket);
var discovery = new DiscoveryService(listen, basePort, sessionPort, fallbackGroup) { AllowedCabs = allowCabs };
var ignoredLogged = new ConcurrentDictionary<string, int>();
var handler = new MinimalUlgHandler();
string? lmSerial = null;
if (serialFile is not null && File.Exists(serialFile)) lmSerial = File.ReadAllText(serialFile).Trim();
var responder = new LmBootResponder(listen, sessionPort, lmSerial);
log.Always($"lm id=0x{responder.LmId:X8} serial={(lmSerial is null ? "placeholder" : "from file (not logged)")}");
{
    var o = listen.GetAddressBytes();
    handler.LmTerminalId = 0x00026440u | ((uint)o[^1] << 24);
}
uint outboundSeq = 1;
var seqLock = new object();
var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

var cabSessionPorts = new ConcurrentDictionary<string, IPEndPoint>();
var links = new ConcurrentDictionary<string, LinkState>();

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
    }
}

LinkState GetLink(IPEndPoint peer) => links.GetOrAdd(peer.ToString(), _ => new LinkState(peer));

void StartTicks(LinkState link)
{
    if (link.Ticking) return;
    link.Ticking = true;
    link.ConnectedUtc = DateTime.UtcNow;
    EventOnce($"conn:{link.Peer}", EventText.Connected(CabLabel(link.Peer), EventText.Seat(link.Peer), link.Peer.Address));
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
            if ((DateTime.UtcNow - link.LastActivityUtc).TotalSeconds > idleStopSeconds)
            {
                log.Event(EventText.Disconnected(CabLabel(link.Peer), $"timeout, no packets for {idleStopSeconds}s"));
                Log($"LINK stop peer={link.Peer} (sent {link.TicksSent} ticks)");
                links.TryRemove(link.Peer.ToString(), out _);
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
                    if (ctl.Type == 3 && ctl.Flag == 0) log.Event(EventText.ExitSave(CabLabel(from)));
                    if (ctl.Type == ControlMessages.TypeHello && ctl.Flag == 0)
                    {
                        link.ConnParam = ctl.U32(32);
                        link.PeerId = ctl.U32(28);
                        link.HelloDone = true;
                        link.LastControlUtc = DateTime.UtcNow;
                    }

                    outs.AddRange(responder.OnControl(rec.Payload));
                    if (ctl.Type == ControlMessages.TypeHello && ctl.Flag == 0 && sendSessionRequest)
                        outs.Add(new LmOutbound(0, ControlMessages.SessionRequest(link.PeerId, link.ConnParam), "control-request type=0 (on hello)"));
                }
                else if (rec.Subtype == SessionFraming.MessageKind && (UlgEnvelope.TryUnwrap(rec.Payload, out var ulg) || UlgMessage.TryParse(rec.Payload, out ulg)))
                {
                    Log($"  ulg id={ulg.Id} flag={ulg.Flag} bodyLen={ulg.Body.Length}");
                    Touch(link, EventText.MessageName(ulg.Id) + (ulg.Id == 8 && rec.Payload.Length > 28 ? $" ({EventText.StatusName(rec.Payload[28])})" : ""));
                    if (ulg.Id == 11 && ulg.Flag == 0) { link.Cards++; log.Event(EventText.CardInserted(CabLabel(from))); }
                    if (ulg.Id == 8 && rec.Payload.Length > 28)
                    {
                        var st = rec.Payload[28];
                        if (link.State != st) { link.State = st; EventOnce($"st:{from}:{st}", EventText.Status(CabLabel(from), st)); }
                    }
                    var r = responder.OnUlg(rec.Payload);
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
                    outs.AddRange(responder.OnClock(rec.Payload));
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
        if (from.Address.Equals(listen))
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
            Log($"  discovery announcer={announce.Address}:{announce.Port} flag={announce.Flag} group={announce.Group} role={announce.Role} index={announce.TerminalIndex} sessionPort={announce.SessionPort}");
            if (!respond) continue;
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
            await HandleSession(localPort, s, from, data);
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

// ---------- interactive command prompt ----------
void Say(string text) { lock (consoleLock) { try { Console.WriteLine(text); } catch { } } }

void PrintStatus()
{
    var up = DateTime.UtcNow - startedUtc;
    var active = links.Values.Where(l => l.Ticking).ToList();
    Say($"uptime {(int)up.TotalHours}h{up.Minutes:D2}m{up.Seconds:D2}s | listen {listen} | discovery {basePort}-{basePort + seatCount - 1} | session {sessionPort}");
    Say($"seats used {active.Count}/{seatCount} | cabs seen {cabSessionPorts.Count} | own broadcast echoes {Interlocked.Read(ref selfEchoes)} | log {log.CurrentPath} (level {LogLevels.Names[(int)log.Level]}, raw {(log.RawPackets ? "on" : "off")})");
    foreach (var l in links.Values.OrderBy(l => l.Peer.Port))
        Say($"  {CabLabel(l.Peer),-7} {l.Peer,-22} {(l.Ticking ? "linked" : "connecting"),-10} unacked {l.Unacked.Count,3}  last packet {Age(l.LastActivityUtc)} ago");
    if (links.IsEmpty) Say("  no cabs connected");
}

void PrintCabs()
{
    if (links.IsEmpty) { Say("no cabs connected"); return; }
    Say($"{"cab",-7}{"seat",-5}{"address",-22}{"link",-11}{"age",-9}{"cards",-6}{"status",-20}last message");
    foreach (var l in links.Values.OrderBy(l => l.Peer.Port))
    {
        var idx = l.Peer.Port - DiscoveryPacket.ClientSessionPortBase;
        Say($"{CabLabel(l.Peer),-7}{(idx is >= 0 and < StandinConfig.MaxSeats ? idx.ToString(CultureInfo.InvariantCulture) : "?"),-5}{l.Peer,-22}{(l.Ticking ? "linked" : "connecting"),-11}{Age(l.ConnectedUtc),-9}{l.Cards,-6}{(l.State is { } st ? EventText.StatusName(st) : "-"),-20}{l.LastMsg ?? "-"} ({Age(l.LastMsgUtc)} ago)");
    }
}

void Reload()
{
    StandinConfig next;
    bool found;
    try { (next, found) = StandinConfig.Load(configPath); }
    catch (ConfigException ex) { Say($"reload failed, nothing changed: {ex.Message}"); return; }
    var errs = CommandLine.Apply(next, args).Concat(next.Validate()).ToList();
    if (errs.Count > 0) { Say("reload failed, nothing changed:"); foreach (var e in errs) Say($"  - {e}"); return; }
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
    announceMs = next.AnnounceIntervalMs;
    useColor = next.ConsoleColors && !Console.IsOutputRedirected;
    // Keep the running values for restart-only settings so status/describe stay truthful.
    next.Listen = cfg.Listen; next.Seats = cfg.Seats; next.DiscoveryPort = cfg.DiscoveryPort; next.SessionPort = cfg.SessionPort;
    next.Group = cfg.Group; next.SessionMode = cfg.SessionMode; next.LmSerialFile = cfg.LmSerialFile; next.LogDir = cfg.LogDir; next.Headless = cfg.Headless;
    cfg = next;
    Say($"reloaded {(found ? configPath : configPath + " (not found; defaults + command line)")}");
    Say(live.Count == 0 ? "  applied live: nothing changed" : $"  applied live: {string.Join(", ", live)}");
    if (restart.Count > 0) Say($"  needs a restart to take effect: {string.Join(", ", restart)}");
    log.Always($"reload: live [{string.Join(", ", live)}] restart-needed [{string.Join(", ", restart)}]");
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
            var c = ConsoleCommand.Parse(line);
            try
            {
                switch (c.Kind)
                {
                    case CommandKind.None: break;
                    case CommandKind.Help: Say(ConsoleCommand.HelpText); break;
                    case CommandKind.Status: PrintStatus(); break;
                    case CommandKind.Cabs: PrintCabs(); break;
                    case CommandKind.Log:
                        log.RawPackets = c.Arg == "on";
                        Say($"raw packet logging {c.Arg} ({log.CurrentPath})");
                        log.Always($"raw packet logging {c.Arg} (console)");
                        break;
                    case CommandKind.LogLevel:
                        LogLevels.TryParse(c.Arg, out var lv);
                        log.Level = lv;
                        Say($"log level {c.Arg}");
                        log.Always($"log level {c.Arg} (console)");
                        break;
                    case CommandKind.Reload: Reload(); break;
                    case CommandKind.Clear: lock (consoleLock) { try { Console.Clear(); } catch { } } break;
                    case CommandKind.Quit: Say("stopping..."); cts.Cancel(); return;
                    case CommandKind.Invalid: Say(c.Error!); break;
                }
            }
            catch (Exception ex) { Say($"command failed: {ex.Message}"); }
        }
    }) { IsBackground = true, Name = "standin-prompt" };
    t.Start();
}

var tasks = sockets.Select(kv => ReceiveLoop(kv.Key, kv.Value)).ToList();
tasks.Add(AnnounceLoop());
if (interactive) StartPrompt();
await Task.WhenAll(tasks);
log.Event("stopping");
foreach (var s in sockets.Values) { try { s.Dispose(); } catch { } }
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
