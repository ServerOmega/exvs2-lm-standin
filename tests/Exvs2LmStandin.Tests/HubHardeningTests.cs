using System.Net;
using System.Net.Sockets;
using Exvs2LmStandin.Relay;
using Xunit;

namespace Exvs2LmStandin.Tests;

/// <summary>[2026-11-24 security audit H2/L3] Pre-auth frame cap, delayed allocation, handshake limits, masked log addresses.</summary>
public class HubHardeningTests
{
    private static readonly byte[] Token = TunnelCrypto.TokenBytes("test-token-0123456789abcdef");

    [Fact]
    public async Task PreAuth_BigFrameHeader_IsRefusedWithoutWaitingForTheBody()
    {
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
        var server = Task.Run(async () => { var t = await l.AcceptTcpClientAsync(); return await TunnelConnection.AcceptAsServerAsync(t.GetStream(), _ => Token, new CancellationTokenSource(5000).Token); });
        using var tc = new TcpClient(); await tc.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)l.LocalEndpoint).Port);
        // announces 1 MiB (the old post-auth limit) and sends nothing else
        await tc.GetStream().WriteAsync(new byte[] { 0, 0, 0x10, 0 });
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => server);
        Assert.Contains("handshake frame too large", ex.Message);
        l.Stop();
    }

    [Fact]
    public async Task PreAuth_FrameJustOverTheCap_IsRefused()
    {
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
        var server = Task.Run(async () => { var t = await l.AcceptTcpClientAsync(); return await TunnelConnection.AcceptAsServerAsync(t.GetStream(), _ => Token, new CancellationTokenSource(5000).Token); });
        using var tc = new TcpClient(); await tc.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)l.LocalEndpoint).Port);
        await tc.GetStream().WriteAsync(BitConverter.GetBytes(TunnelConnection.MaxHandshakeFrame + 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => server);
        l.Stop();
    }

    [Fact]
    public async Task AfterAuth_LargeFrames_StillArrive()
    {
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
        var st = Task.Run(async () => { var t = await l.AcceptTcpClientAsync(); return await TunnelConnection.AcceptAsServerAsync(t.GetStream(), _ => Token, CancellationToken.None); });
        var tcp = new TcpClient(); await tcp.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)l.LocalEndpoint).Port);
        await using var c = await TunnelConnection.ConnectAsClientAsync(tcp.GetStream(), "shop", Token, new CancellationTokenSource(5000).Token);
        await using var s = await st; l.Stop();
        // a normal message, then a sealed frame far above one read piece (64 KiB): it must arrive whole and pass the
        // AES-GCM check (only then does the message parser see it, and refuse it as too big for an LM message)
        var ok = new byte[TunnelMessage.MaxPayload]; new Random(7).NextBytes(ok);
        await c.SendAsync(TunnelMessage.App(1, 2, ok), default);
        Assert.Equal(ok, (await s.ReceiveAsync(default))!.Payload);
        var big = new byte[300_000]; new Random(8).NextBytes(big);
        await c.SendAsync(TunnelMessage.App(1, 2, big), default);
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => s.ReceiveAsync(default));
        Assert.Equal("malformed tunnel message", ex.Message);
    }

    [Fact]
    public async Task Hub_LimitsHandshakesInProgressPerAddress()
    {
        var port = FreePort();
        await using var hub = new HubServer(new HubOptions
        {
            Listen = new IPEndPoint(IPAddress.Loopback, port), TokenFor = _ => Token, MaxPendingPerIp = 2, AuthTimeoutMs = 4000, SeatStateFile = null,
        });
        hub.Start();
        var idle = new List<TcpClient>();
        try
        {
            for (int i = 0; i < 2; i++) { var t = new TcpClient(); await t.ConnectAsync(IPAddress.Loopback, port); idle.Add(t); }
            await WaitFor(() => hub.PendingHandshakes == 2);
            using var third = new TcpClient(); await third.ConnectAsync(IPAddress.Loopback, port);
            var buf = new byte[1];
            using var cts = new CancellationTokenSource(3000);
            Assert.Equal(0, await third.GetStream().ReadAsync(buf, cts.Token));   // closed at once, nothing read
            Assert.Equal(2, hub.PendingHandshakes);
        }
        finally { foreach (var t in idle) t.Dispose(); }
        await WaitFor(() => hub.PendingHandshakes == 0);
    }

    [Fact]
    public async Task Hub_PendingHandshakesCountTowardMaxRelays()
    {
        var port = FreePort();
        await using var hub = new HubServer(new HubOptions
        {
            Listen = new IPEndPoint(IPAddress.Loopback, port), TokenFor = _ => Token, MaxRelays = 1, AuthTimeoutMs = 4000, SeatStateFile = null,
        });
        hub.Start();
        using var first = new TcpClient(); await first.ConnectAsync(IPAddress.Loopback, port);
        await WaitFor(() => hub.PendingHandshakes == 1);
        using var second = new TcpClient(); await second.ConnectAsync(IPAddress.Loopback, port);
        using var cts = new CancellationTokenSource(3000);
        Assert.Equal(0, await second.GetStream().ReadAsync(new byte[1], cts.Token));
    }

    [Fact]
    public async Task Hub_StillAcceptsARealRelayAfterRefusals()
    {
        var port = FreePort();
        await using var hub = new HubServer(new HubOptions
        {
            Listen = new IPEndPoint(IPAddress.Loopback, port), TokenFor = _ => Token, MaxPendingPerIp = 1, AuthTimeoutMs = 4000, SeatStateFile = null,
        });
        hub.Start();
        using (var junk = new TcpClient())
        {
            await junk.ConnectAsync(IPAddress.Loopback, port);
            await junk.GetStream().WriteAsync(new byte[] { 0, 0, 0x10, 0 });   // refused: too large before auth
            await WaitFor(() => hub.PendingHandshakes == 0);
        }
        var tcp = new TcpClient(); await tcp.ConnectAsync(IPAddress.Loopback, port);
        await using var c = await TunnelConnection.ConnectAsClientAsync(tcp.GetStream(), "shop", Token, new CancellationTokenSource(5000).Token);
        Assert.Equal("shop", c.RelayId);
    }

    [Theory]
    [InlineData("203.0.113.77", 51234, "203.0.x.x")]
    [InlineData("192.168.1.50", 51234, "192.168.1.50:51234")]
    [InlineData("10.1.2.3", 9, "10.1.2.3:9")]
    [InlineData("172.20.0.4", 9, "172.20.0.4:9")]
    [InlineData("172.32.0.4", 9, "172.32.x.x")]
    [InlineData("127.0.0.1", 9, "127.0.0.1:9")]
    [InlineData("2001:db8:1234:5678::1", 9, "2001:db8:1234:x")]
    [InlineData("::ffff:198.51.100.9", 9, "198.51.x.x")]
    public void MaskAddress_HidesPublicAddresses(string ip, int port, string expected)
        => Assert.Equal(expected, HubServer.MaskAddress(new IPEndPoint(IPAddress.Parse(ip), port)));

    [Fact]
    public void MaskAddress_FullWhenAsked()
        => Assert.Equal("203.0.113.77:5", HubServer.MaskAddress(new IPEndPoint(IPAddress.Parse("203.0.113.77"), 5), full: true));

    private static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

    private static async Task WaitFor(Func<bool> ok, int ms = 3000)
    {
        var until = Environment.TickCount64 + ms;
        while (!ok()) { if (Environment.TickCount64 > until) Assert.Fail("timed out waiting"); await Task.Delay(20); }
    }
}
