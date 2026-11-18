using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Exvs2LmStandin.Lm;

namespace Exvs2LmStandin.Relay;

public sealed class HubOptions
{
    public IPEndPoint Listen { get; init; } = new(IPAddress.Any, RelayDefaults.HubPort);
    /// <summary>Token for a relay id, or null to refuse it. Never logged.</summary>
    public required Func<string, byte[]?> TokenFor { get; init; }
    public int MaxRelays { get; init; } = 64;
    public int MaxCabsPerRelay { get; init; } = 16;
    public int AuthTimeoutMs { get; init; } = 10_000;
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
/// The remote half: accepts authenticated relays over TCP and runs the LM application for each
/// relay's cabs. Each relay is one "store": in-store relays (another cab's card, state and new
/// terminal) go to the other cabs of the same relay only. The LM address used in replies is
/// the relay's LAN IP, so the cabs never see the hub's address.
/// </summary>
public sealed class HubServer : IAsyncDisposable
{
    private readonly HubOptions _o;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<int, RelaySession> _relays = new();
    private int _nextId;
    private Task? _accept;

    public HubServer(HubOptions options)
    {
        _o = options;
        _listener = new TcpListener(options.Listen);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public int RelayCount => _relays.Count;
    public int CabCount => _relays.Values.Sum(r => r.Cabs.Count);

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
        var session = new RelaySession(name, conn, outLine, _cts.Token);
        _relays[id] = session;
        _o.Info($"relay '{name}' connected from {remote}");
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
            _o.Info($"relay '{name}' disconnected");
            await conn.DisposeAsync();
            tcp.Dispose();
        }
    }

    private sealed class HubCab(ushort key, IPAddress ip, ushort port, LmApplication app)
    {
        public ushort Key { get; } = key;
        public IPAddress Ip { get; } = ip;
        public ushort Port { get; } = port;
        public LmApplication App { get; } = app;
    }

    private sealed class RelaySession(string name, TunnelConnection conn, DelayLine outLine, CancellationToken ct)
    {
        public string Name { get; } = name;
        public IPAddress? LanIp { get; set; }
        public ConcurrentDictionary<ushort, HubCab> Cabs { get; } = new();
        public volatile bool Closed;

        public void Send(TunnelMessage m) => outLine.Post(async () => { if (!Closed) await conn.SendAsync(m, ct); });
    }

    private void Process(RelaySession s, TunnelMessage m)
    {
        switch (m.Type)
        {
            case TunnelType.RelayInfo:
                s.LanIp = m.Address;
                _o.Info($"relay '{s.Name}': LM address on its LAN is {m.Address}, {m.Port} seats");
                break;
            case TunnelType.Ping:
                s.Send(TunnelMessage.Pong(m.Time));
                break;
            case TunnelType.CabUp:
                if (s.LanIp is null) { _o.Debug($"relay '{s.Name}': cab before relay info; ignored"); break; }
                if (s.Cabs.Count >= _o.MaxCabsPerRelay && !s.Cabs.ContainsKey(m.Key)) { _o.Info($"relay '{s.Name}': too many cabs"); break; }
                s.Cabs[m.Key] = new HubCab(m.Key, m.Address!, m.Port, new LmApplication(s.LanIp, 48000, _o.Serial, _o.Now));
                _o.Info($"relay '{s.Name}': cab {m.Key} up ({m.Address})");
                break;
            case TunnelType.CabDown:
                if (s.Cabs.TryRemove(m.Key, out _)) _o.Info($"relay '{s.Name}': cab {m.Key} down");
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
        }
    }

    private void Deliver(RelaySession s, HubCab from, LmOutbound o)
    {
        if (o.ToOthers)
        {
            foreach (var other in s.Cabs.Values.Where(c => c.Key != from.Key))
                s.Send(TunnelMessage.App(other.Key, o.Kind, o.Payload));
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

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        if (_accept is not null) { try { await _accept; } catch { } }
    }
}
