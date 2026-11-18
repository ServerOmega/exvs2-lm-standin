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
    public required byte[] Token { get; init; }
    public ushort DiscoveryPort { get; init; } = 49000;
    public int Seats { get; init; } = 16;
    /// <summary>0 = any free port (tests only; real cabs need 48000).</summary>
    public ushort SessionPort { get; init; } = 48000;
    /// <summary>Answer discovery and broadcast announces. Off in loopback tests.</summary>
    public bool Discovery { get; init; } = true;
    public int AnnounceIntervalMs { get; init; } = 5000;
    public uint Group { get; init; } = 3;
    /// <summary>Answer from the built-in LM while the hub is unreachable, so cabs still boot.</summary>
    public bool LocalFallback { get; init; } = true;
    /// <summary>Answer clock-sync (kind 4) here: it carries timestamps, so it must not wait for the internet.</summary>
    public bool LocalClock { get; init; } = true;
    /// <summary>Test aid: extra round-trip time to the hub (half each way).</summary>
    public int InjectRttMs { get; init; }
    public int InjectJitterMs { get; init; }
    public double TickMs { get; init; } = 1000.0 / 60;
    public int IdleSeconds { get; init; } = 120;
    public CabAllowList AllowedCabs { get; init; } = new();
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
public sealed class RelayNode : IAsyncDisposable
{
    private sealed class RelayCab
    {
        public required CabLink Link { get; init; }
        public ushort Key { get; set; }
        public bool Up { get; set; }
        public required LmApplication Local { get; set; }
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
    private DelayLine? _toHub;
    private DelayLine? _fromHub;
    private ushort _nextKey;

    public RelayNode(RelayOptions options)
    {
        _o = options;
        _discovery = new DiscoveryService(options.LanIp, options.DiscoveryPort, 48000, options.Group) { AllowedCabs = options.AllowedCabs };
    }

    public ushort SessionPort { get; private set; }
    public bool HubConnected => _tunnel is not null;
    public double? LastRttMs { get; private set; }
    public int CabCount { get { lock (_lock) return _cabs.Values.Count(c => c.Link.IsEstablished); } }
    public long LocalAnswers;
    public long HubAnswers;

    private long Now => _clock.ElapsedMilliseconds;

    public void Start()
    {
        var ports = new List<ushort>();
        if (_o.Discovery) ports.AddRange(Enumerable.Range(_o.DiscoveryPort, _o.Seats).Select(p => (ushort)p));
        _session = Bind(_o.LanIp, _o.SessionPort);
        SessionPort = (ushort)((IPEndPoint)_session.Client.LocalEndPoint!).Port;
        _sockets.Add((SessionPort, _session));
        foreach (var p in ports.Where(p => p != SessionPort)) _sockets.Add((p, Bind(_o.LanIp, p)));
        _discoverySocket = _sockets.FirstOrDefault(s => s.Port == _o.DiscoveryPort).Socket;
        if (_o.Discovery)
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
            if (r.RemoteEndPoint.Address.Equals(_o.LanIp) && r.RemoteEndPoint.Port is 48000 or 49000 && _o.Discovery) continue; // own broadcasts
            if (!_o.AllowedCabs.Allows(r.RemoteEndPoint.Address)) continue;
            try
            {
                if (DiscoveryPacket.TryParse(r.Buffer, out var announce)) { await OnDiscovery(announce, r.Buffer); continue; }
                if (port == SessionPort) await OnSession(r.RemoteEndPoint, r.Buffer);
            }
            catch (Exception ex) { _o.Debug($"packet from {r.RemoteEndPoint} not handled: {ex.Message}"); }
        }
    }

    private async Task OnDiscovery(DiscoveryPacket announce, byte[] data)
    {
        if (!_o.Discovery) return;
        if (announce.IsLm)
        {
            if (!announce.Address.Equals(_o.LanIp)) _o.Warn($"another LM is announcing from {announce.Address}; cabs will show error 21-11");
            return;
        }

        var reply = _discovery.TryBuildReply(data, out var cab);
        if (reply is null || cab is null || _discoverySocket is null) return;
        await _discoverySocket.SendAsync(reply, new IPEndPoint(cab.Address, _o.DiscoveryPort));
        _o.Debug($"discovery reply to {cab.Address} (index {cab.TerminalIndex})");
    }

    private async Task OnSession(IPEndPoint from, byte[] data)
    {
        var sends = new List<byte[]>();
        var toHub = new List<TunnelMessage>();
        lock (_lock)
        {
            if (!_cabs.TryGetValue(from.ToString(), out var cab))
            {
                if (_cabs.Count >= 64) return;
                cab = new RelayCab { Link = new CabLink(from), Local = NewLocalApp() };
                _cabs[from.ToString()] = cab;
            }

            var input = cab.Link.OnDatagram(data, Now);
            if (input.Reply is not null) sends.Add(input.Reply);
            if (input.Reset && cab.Up)
            {
                toHub.Add(TunnelMessage.CabDown(cab.Key));
                _byKey.Remove(cab.Key);
                cab.Up = false;
                cab.Local = NewLocalApp();
                _o.Info($"{from.Address} is reconnecting");
            }

            if (input.Established && !cab.Up)
            {
                cab.Key = ++_nextKey == 0 ? ++_nextKey : _nextKey;
                cab.Up = true;
                _byKey[cab.Key] = cab;
                toHub.Add(TunnelMessage.CabUp(cab.Key, from.Address, (ushort)from.Port));
                _o.Info($"cab {from.Address} joined");
            }

            foreach (var m in input.Messages)
            {
                if (m.Kind == 4 && _o.LocalClock)
                {
                    foreach (var o in cab.Local.Handle(m.Kind, m.Payload, out _, out _)) sends.AddRange(cab.Link.Enqueue(o.Kind, o.Payload, Now));
                    continue;
                }

                if (_tunnel is not null) { toHub.Add(TunnelMessage.App(cab.Key, m.Kind, m.Payload)); continue; }
                if (_o.LocalFallback)
                {
                    Interlocked.Increment(ref LocalAnswers);
                    foreach (var o in cab.Local.Handle(m.Kind, m.Payload, out var ev, out _))
                    {
                        if (o.ToOthers) continue; // in-store relays need the hub's view of all cabs
                        if (o.DelayMs > 0) { var c = cab; var oo = o; _ = Task.Run(async () => { await Task.Delay(oo.DelayMs); await EnqueueAndSend(c, oo.Kind, oo.Payload); }); }
                        else sends.AddRange(cab.Link.Enqueue(o.Kind, o.Payload, Now));
                    }
                    continue;
                }

                if (_pending.Count < 512) _pending.Add((cab.Key, m.Kind, m.Payload));
            }
        }

        foreach (var d in sends) await SendUdp(d, from);
        foreach (var t in toHub) SendToHub(t);
    }

    private LmApplication NewLocalApp() => new(_o.LanIp, 48000);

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
                            _cabs.Remove(key);
                            if (cab.Up) { _byKey.Remove(cab.Key); gone.Add(TunnelMessage.CabDown(cab.Key)); }
                            _o.Info($"cab {cab.Link.Peer.Address} left (no packets for {_o.IdleSeconds} s)");
                            continue;
                        }

                        if (!cab.Link.IsEstablished) continue;
                        foreach (var d in cab.Link.Tick(Now)) batch.Add((d, cab.Link.Peer));
                    }
                }

                foreach (var (d, to) in batch) await SendUdp(d, to);
                foreach (var g in gone) SendToHub(g);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task AnnounceLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            var payload = _discovery.LocalAnnounce.ToBytes();
            List<ushort> cabPorts;
            lock (_lock) cabPorts = _cabs.Values.Select(c => (ushort)c.Link.Peer.Port).Distinct().ToList();
            foreach (var p in Enumerable.Range(_o.DiscoveryPort, _o.Seats).Select(p => (ushort)p).Concat(cabPorts))
            {
                try { await _discoverySocket!.SendAsync(payload, new IPEndPoint(IPAddress.Broadcast, p)); }
                catch (Exception ex) { _o.Debug($"announce to :{p} failed: {ex.Message}"); }
            }
            try { await Task.Delay(_o.AnnounceIntervalMs, _cts.Token); } catch (OperationCanceledException) { return; }
        }
    }

    // ---------------- hub side ----------------

    private void SendToHub(TunnelMessage m)
    {
        var t = _tunnel;
        if (t is null) return;
        _toHub!.Post(() => t.SendAsync(m, _cts.Token));
    }

    private async Task TunnelLoop()
    {
        var backoff = new[] { 1000, 2000, 5000, 10000 };
        var attempt = 0;
        var announcedDown = false;
        while (!_cts.IsCancellationRequested)
        {
            TcpClient? tcp = null;
            TunnelConnection? conn = null;
            try
            {
                tcp = new TcpClient { NoDelay = true };
                using (var c = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
                {
                    c.CancelAfter(10_000);
                    await tcp.ConnectAsync(_o.HubHost, _o.HubPort, c.Token);
                    conn = await TunnelConnection.ConnectAsClientAsync(tcp.GetStream(), _o.RelayId, _o.Token, c.Token);
                }

                await conn.SendAsync(TunnelMessage.RelayInfo(_o.LanIp, (ushort)_o.Seats), _cts.Token);
                List<(ushort, byte, byte[])> flush;
                lock (_lock)
                {
                    foreach (var cab in _byKey.Values)
                        conn.SendAsync(TunnelMessage.CabUp(cab.Key, cab.Link.Peer.Address, (ushort)cab.Link.Peer.Port), _cts.Token).GetAwaiter().GetResult();
                    flush = _pending.ToList();
                    _pending.Clear();
                    _tunnel = conn;
                }
                foreach (var (k, kind, p) in flush) SendToHub(TunnelMessage.App(k, kind, p));
                attempt = 0;
                announcedDown = false;
                _o.Info($"connected to hub {_o.HubHost}:{_o.HubPort}");
                await RunTunnel(conn);
                _o.Warn("hub connection closed");
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                if (!announcedDown || ex is TunnelAuthException)
                    _o.Warn($"hub {_o.HubHost}:{_o.HubPort} unavailable: {Describe(ex)}{(_o.LocalFallback ? "; answering cabs locally until it is back" : "")}");
                announcedDown = true;
            }
            finally
            {
                lock (_lock) { if (ReferenceEquals(_tunnel, conn)) _tunnel = null; }
                LastRttMs = null;
                if (conn is not null) await conn.DisposeAsync();
                tcp?.Dispose();
            }

            try { await Task.Delay(backoff[Math.Min(attempt++, backoff.Length - 1)], _cts.Token); } catch (OperationCanceledException) { break; }
        }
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
        var pinger = Task.Run(async () =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    SendToHub(TunnelMessage.Ping(Now));
                    await Task.Delay(RelayDefaults.PingIntervalMs, stop.Token);
                }
            }
            catch (OperationCanceledException) { }
        });

        try
        {
            while (true)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                idle.CancelAfter(RelayDefaults.DeadAfterMs);
                TunnelMessage? m;
                try { m = await conn.ReceiveAsync(idle.Token); }
                catch (OperationCanceledException) when (!_cts.IsCancellationRequested) { _o.Warn("hub stopped answering"); return; }
                if (m is null) return;
                _fromHub!.Post(() => FromHub(m));
            }
        }
        finally
        {
            stop.Cancel();
            await pinger;
        }
    }

    private async Task FromHub(TunnelMessage m)
    {
        switch (m.Type)
        {
            case TunnelType.Pong:
                LastRttMs = Now - m.Time;
                _o.Debug($"hub round trip {LastRttMs:F0} ms");
                break;
            case TunnelType.Ping:
                SendToHub(TunnelMessage.Pong(m.Time));
                break;
            case TunnelType.App:
            {
                RelayCab? cab;
                lock (_lock) _byKey.TryGetValue(m.Key, out cab);
                if (cab is null) return; // cab rebooted meanwhile
                Interlocked.Increment(ref HubAnswers);
                await EnqueueAndSend(cab, m.Kind, m.Payload!);
                break;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        foreach (var (_, s) in _sockets) s.Dispose();
        try { await Task.WhenAll(_tasks).WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        if (_toHub is not null) await _toHub.DisposeAsync();
        if (_fromHub is not null) await _fromHub.DisposeAsync();
    }
}
