using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Exvs2LmStandin.Discovery;
using Exvs2LmStandin.Relay;
using Exvs2LmStandin.Session;
using Xunit;

namespace Exvs2LmStandin.Tests;

/// <summary>
/// [2026-12-03] Single IP: one cab and the stand-in LM on the same address, no extra address and no admin.
/// The cab holds LanIp:DiscoveryPort itself (bound first, no SO_REUSEADDR, like the game). Linux: the LM listens on
/// DiscoveryAltPort and the cab hook sends a copy of its announce there. Windows: the LM listens on 0.0.0.0.
/// Either way the LM must answer a cab whose address is its own, and accept its session link.
/// </summary>
public sealed class SharedHostTests
{
    static readonly IPAddress Lan = IPAddress.Parse("127.0.21.1");

    static ushort Free(params ushort[] not)
    {
        for (var i = 0; i < 200; i++)
        {
            using var u = new UdpClient(new IPEndPoint(Lan, 0));
            var p = (ushort)((IPEndPoint)u.Client.LocalEndPoint!).Port;
            if (p < 65000 && !not.Contains(p) && !not.Contains((ushort)(p + 1))) return p;
        }
        throw new InvalidOperationException("no free port");
    }

    static async Task<List<DiscoveryPacket>> Hear(UdpClient s, int ms)
    {
        var got = new List<DiscoveryPacket>();
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            while (s.Available > 0)
            {
                IPEndPoint? from = null;
                var b = s.Receive(ref from);
                if (DiscoveryPacket.TryParse(b, out var p)) got.Add(p);
            }
            await Task.Delay(10);
        }
        return got;
    }

    static async Task<bool> SessionAccepts(ushort sess)
    {
        using var cabSess = new UdpClient(new IPEndPoint(Lan, 0));
        var hello = new byte[] { 0xC1, 0x02, 0, 0, 1, 0, 0, 0 };
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 1500)
        {
            await cabSess.SendAsync(hello, new IPEndPoint(Lan, sess));
            await Task.Delay(30);
            while (cabSess.Available > 0)
            {
                IPEndPoint? from = null;
                var b = cabSess.Receive(ref from);
                if (SessionFraming.Decode(b).Any(r => r.Kind == SessionRecordKind.Accept)) return true;
            }
        }
        return false;
    }

    static RelayOptions Opts(ushort disc, ushort sess, ushort alt, List<string> log) => new()
    {
        LanIp = Lan, HubHost = "", RelayId = "single-ip", Discovery = true, DiscoveryPort = disc, Seats = 1, SessionPort = sess,
        SharedHost = true, DiscoveryAltPort = alt, AnnounceIntervalMs = 100,
        Info = s => { lock (log) log.Add(s); }, Warn = s => { lock (log) log.Add("WARN " + s); }, Debug = _ => { },
    };

    static byte[] CabAnnounce(ushort disc) =>
        new DiscoveryPacket { Address = Lan, Port = disc, Group = 3, Role = DiscoveryPacket.RoleClient, TerminalIndex = 0, SessionPort = 48001 }.ToBytes();

    [Fact]
    public async Task Alt_port_lm_answers_a_cab_on_its_own_address_without_binding_the_cab_port()
    {
        var disc = Free(); var alt = Free(disc); var sess = Free(disc, alt);
        using var cab = new UdpClient(new IPEndPoint(Lan, disc));   // the game: first, no SO_REUSEADDR
        var log = new List<string>();
        await using var n = new RelayNode(Opts(disc, sess, alt, log));
        n.Start();
        Assert.NotEqual(0, n.SendPort);
        Assert.Contains(log, l => l.Contains($"discovery on port {alt}"));

        await cab.SendAsync(CabAnnounce(disc), new IPEndPoint(Lan, alt));   // the hook's copy of the announce
        var heard = await Hear(cab, 600);
        Assert.Contains(heard, p => p.IsLm && p.Flag == 1 && p.Address.Equals(Lan));   // the direct reply reached the cab
        Assert.DoesNotContain(log, l => l.StartsWith("WARN another LM", StringComparison.Ordinal));
        Assert.True(await SessionAccepts(sess));
    }

    [Fact]
    public async Task Windows_wildcard_lm_shares_the_discovery_port_with_the_cab()
    {
        if (!OperatingSystem.IsWindows()) return;   // Linux refuses 0.0.0.0:P next to a no-reuse LanIp:P (tested; that is why Linux uses the alt port)
        var disc = Free(); var sess = Free(disc);
        using var cab = new UdpClient(new IPEndPoint(Lan, disc));
        var log = new List<string>();
        await using var n = new RelayNode(Opts(disc, sess, 0, log));
        n.Start();
        using var other = new UdpClient(new IPEndPoint(Lan, 0));
        await other.SendAsync(CabAnnounce(disc), new IPEndPoint(IPAddress.Parse("127.0.21.9"), disc));   // reaches only the wildcard
        await Task.Delay(50);
        // The LM must still answer the cab even though cab and LM share one address.
        await cab.SendAsync(CabAnnounce(disc), new IPEndPoint(IPAddress.Parse("127.0.21.9"), disc));
        var heard = await Hear(cab, 600);
        Assert.Contains(heard, p => p.IsLm && p.Flag == 1);
        Assert.True(await SessionAccepts(sess));
    }

    [Fact]
    public async Task Own_echo_is_only_our_own_ports_never_a_cab_on_the_same_address()
    {
        var disc = Free(); var alt = Free(disc); var sess = Free(disc, alt);
        var log = new List<string>();
        await using var n = new RelayNode(Opts(disc, sess, alt, log));
        n.Start();
        Assert.True(n.IsOwnEcho(new IPEndPoint(Lan, sess)));
        Assert.True(n.IsOwnEcho(new IPEndPoint(Lan, n.SendPort)));
        Assert.False(n.IsOwnEcho(new IPEndPoint(Lan, disc)));     // the cab's discovery socket
        Assert.False(n.IsOwnEcho(new IPEndPoint(Lan, 48001)));    // the cab's session socket
    }

    [Fact]
    public void Discovery_service_answers_a_cab_on_its_own_address_but_not_itself()
    {
        var service = new DiscoveryService(Lan);
        Assert.NotNull(service.TryBuildReply(CabAnnounce(49000)));
        Assert.Null(service.TryBuildReply(service.LocalAnnounce.ToBytes()));
    }
}
