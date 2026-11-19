using System.Text.Json;

namespace Exvs2LmStandin.Relay;

/// <summary>
/// [exvs2-lobbies 2026-11-18] A short window of hub ping/pong RTTs and missed pongs, turned into a public
/// stable/unstable/unknown badge. Never stores or writes exact RTT, IPs, adapter names, SSIDs or MACs.
/// </summary>
public sealed class LinkQuality
{
    public const int DefaultWindow = 20;
    public const int MinSamples = 5;
    public const double DefaultJitterMs = 20;
    public const double DefaultLoss = 0.10;

    private readonly object _gate = new();
    private readonly Queue<(double Rtt, bool Lost)> _w = new();
    private readonly int _window;
    private readonly double _jitterMs;
    private readonly double _loss;
    private bool _awaiting;

    public LinkQuality(int window = DefaultWindow, double jitterMs = DefaultJitterMs, double loss = DefaultLoss)
    {
        _window = Math.Clamp(window, MinSamples, 200);
        _jitterMs = Math.Max(1, jitterMs);
        _loss = Math.Clamp(loss, 0.01, 1);
    }

    public int Samples { get { lock (_gate) return _w.Count; } }

    /// <summary>A ping was sent; if the previous ping was still unanswered, that is a miss.</summary>
    public void Sent()
    {
        lock (_gate)
        {
            if (_awaiting) Push(0, true);
            _awaiting = true;
        }
    }

    public void Pong(double rttMs)
    {
        if (rttMs < 0) rttMs = 0;
        if (rttMs > 60_000) rttMs = 60_000;
        lock (_gate)
        {
            _awaiting = false;
            Push(rttMs, false);
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _w.Clear();
            _awaiting = false;
        }
    }

    public string Badge()
    {
        lock (_gate)
        {
            if (_w.Count < MinSamples) return "unknown";
            var loss = _w.Count(x => x.Lost) / (double)_w.Count;
            if (loss >= _loss) return "unstable";
            var rtts = _w.Where(x => !x.Lost).Select(x => x.Rtt).ToList();
            if (rtts.Count >= 3)
            {
                var mean = rtts.Average();
                var variance = rtts.Average(x => (x - mean) * (x - mean));
                if (Math.Sqrt(variance) >= _jitterMs) return "unstable";
            }
            return "stable";
        }
    }

    private void Push(double rtt, bool lost)
    {
        _w.Enqueue((rtt, lost));
        while (_w.Count > _window) _w.Dequeue();
    }

    /// <summary>Atomically write <c>{"connection","quality"}</c> only.</summary>
    public static void WriteFile(string? path, string connection, string quality)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        connection = connection is "wired" or "wifi" ? connection : "unknown";
        quality = quality is "stable" or "unstable" ? quality : "unknown";
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["connection"] = connection,
            ["quality"] = quality,
        }));
        File.Move(tmp, path, overwrite: true);
    }
}

/// <summary>wired / wifi / unknown from the adapter used toward a host. No names, SSIDs, IPs or MACs.</summary>
public static class ConnectionKind
{
    public static string DetectTo(string? host, int port = 443)
    {
        if (string.IsNullOrWhiteSpace(host)) return "unknown";
        try
        {
            var h = host.Trim().Trim('[', ']');
            if (!System.Net.IPAddress.TryParse(h, out var ip))
            {
                var addrs = System.Net.Dns.GetHostAddresses(h);
                ip = addrs.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                     ?? addrs.FirstOrDefault();
                if (ip is null) return "unknown";
            }
            using var s = new System.Net.Sockets.Socket(ip.AddressFamily, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
            s.Connect(new System.Net.IPEndPoint(ip, port <= 0 ? 9 : port));
            if (s.LocalEndPoint is not System.Net.IPEndPoint local) return "unknown";
            return OfAddress(local.Address);
        }
        catch (Exception)
        {
            return "unknown";
        }
    }

    public static string OfAddress(System.Net.IPAddress local)
    {
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (nic.GetIPProperties().UnicastAddresses.Any(u => u.Address.Equals(local)))
                    return KindOf(nic);
            }
        }
        catch (Exception) { }
        return "unknown";
    }

    public static string KindOf(System.Net.NetworkInformation.NetworkInterface nic)
    {
        var t = nic.NetworkInterfaceType;
        if (t is System.Net.NetworkInformation.NetworkInterfaceType.Loopback
            or System.Net.NetworkInformation.NetworkInterfaceType.Tunnel
            or System.Net.NetworkInformation.NetworkInterfaceType.Ppp)
            return "unknown";
        if (t == System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211) return "wifi";
        if (t is System.Net.NetworkInformation.NetworkInterfaceType.Ethernet
            or System.Net.NetworkInformation.NetworkInterfaceType.GigabitEthernet
            or System.Net.NetworkInformation.NetworkInterfaceType.FastEthernetFx
            or System.Net.NetworkInformation.NetworkInterfaceType.FastEthernetT
            or System.Net.NetworkInformation.NetworkInterfaceType.Ethernet3Megabit)
            return HasWirelessSysfs(nic.Name) ? "wifi" : "wired";
        return HasWirelessSysfs(nic.Name) ? "wifi" : "unknown";
    }

    public static bool HasWirelessSysfs(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(new[] { '/', '\\', '\0' }) >= 0) return false;
        try { return Directory.Exists(Path.Combine("/sys/class/net", name, "wireless")); }
        catch (Exception) { return false; }
    }
}
