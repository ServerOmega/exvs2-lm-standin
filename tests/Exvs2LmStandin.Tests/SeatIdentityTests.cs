using System.Buffers.Binary;
using System.Net;
using Exvs2LmStandin.Relay;
using Exvs2LmStandin.Session;
using Xunit;
using SimCab = Exvs2LmStandin.Tests.RelayEndToEndTests.SimCab;

namespace Exvs2LmStandin.Tests;

/// <summary>Seat = the terminal number the cab says (ULG 9 index, discovery index, cab id), not its session port.</summary>
public class CabSeatTests
{
    static byte[] Ctl(ushort type, int idOffset, uint id)
    {
        var p = new byte[48];
        BinaryPrimitives.WriteUInt32LittleEndian(p, 48);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4), type);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(idOffset), id);
        return p;
    }

    [Fact]
    public void CabId_FromRealCaptures_GivesTheSeat()
    {
        // capture 2026-11-17 14:05: 192.168.1.69 index 3 (seat 4) and 192.168.1.73 index 14 (seat 15)
        Assert.Equal(4, CabSeat.FromCabId(0x45026444));
        Assert.Equal(15, CabSeat.FromCabId(0x4902644F));
        Assert.Null(CabSeat.FromCabId(0x45026440)); // the LM id (seat 0)
        Assert.Null(CabSeat.FromCabId(0x12345678));
        Assert.Equal(4, CabSeat.FromCabIdIn(0, Ctl(2, 28, 0x45026444), IPAddress.Parse("192.168.1.69")));
        Assert.Equal(15, CabSeat.FromCabIdIn(0, Ctl(13, 28, 0x4902644F), IPAddress.Parse("192.168.1.73")));
        Assert.Equal(15, CabSeat.FromCabIdIn(0, Ctl(3, 24, 0x4902644F), IPAddress.Parse("192.168.1.73")));
        // the id's top byte must be the cab's own last octet (the fixture's masked id is not)
        Assert.Null(CabSeat.FromCabIdIn(0, Ctl(2, 28, 0x45026444), IPAddress.Parse("192.168.1.73")));
    }

    [Fact]
    public void Ulg9_TerminalIndex_GivesTheSeat()
    {
        Assert.Equal(16, CabSeat.FromTerminalIndex(2, MultiLmEndToEndTests.Ulg9(15, IPAddress.Parse("192.168.1.69"))));
        Assert.Equal(1, CabSeat.FromTerminalIndex(2, MultiLmEndToEndTests.Ulg9(0, IPAddress.Parse("192.168.1.69"))));
        Assert.Null(CabSeat.FromTerminalIndex(2, MultiLmEndToEndTests.Ulg9(16, IPAddress.Parse("192.168.1.69"))));
        Assert.Null(CabSeat.FromTerminalIndex(0, Ctl(2, 28, 0x45026444)));
    }

    static IPEndPoint Ep(string ip, int port) => new(IPAddress.Parse(ip), port);

    [Fact]
    public void Guard_UsesTheAnnouncedSeat_NotThePort()
    {
        var g = new SeatGuard();
        Assert.Equal(SeatVerdict.Allow, g.Claim(Ep("10.0.0.69", 48016), 16, 0).Verdict);
        Assert.Equal(SeatVerdict.Allow, g.Claim(Ep("10.0.0.73", 48003), 3, 0).Verdict);
        // the second cab changes to TERMINAL No. 16 in its test menu: its port stays 48003
        var d = g.Claim(Ep("10.0.0.73", 48003), 16, 100);
        Assert.Equal(SeatVerdict.Refuse, d.Verdict);
        Assert.Equal(Ep("10.0.0.69", 48016), d.Holder);
        // the first cab moves to seat 1: seat 16 is free, and nothing else is held for it
        Assert.Equal(SeatVerdict.Allow, g.Claim(Ep("10.0.0.69", 48016), 1, 200).Verdict);
        Assert.Equal(new[] { 1, 3 }, g.Snapshot().Select(s => s.Seat));
        Assert.Equal(SeatVerdict.Allow, g.Claim(Ep("10.0.0.73", 48003), 16, 300).Verdict);
        Assert.Equal(new[] { 1, 16 }, g.Snapshot().Select(s => s.Seat));
    }

    [Fact]
    public void Guard_TwoLiveCabsOnOneIp_SecondRefused_ButARestartKeepsTheSeat()
    {
        var g = new SeatGuard();
        Assert.Equal(SeatVerdict.Allow, g.Claim(Ep("10.0.0.69", 48016), 16, 0).Verdict);
        // a second game instance on the same address (it could not bind 48016) claims seat 16 while the first plays
        Assert.Equal(SeatVerdict.Refuse, g.Claim(Ep("10.0.0.69", 50123), 16, 500).Verdict);
        Assert.Equal(SeatVerdict.Allow, g.Claim(Ep("10.0.0.69", 48016), 16, 600).Verdict); // first keeps playing
        // the first cab's game restarts on another port: its old link went quiet, same cab, keeps the seat
        var d = g.Claim(Ep("10.0.0.69", 50124), 16, 600 + g.RestartQuietMs + 10);
        Assert.Equal(SeatVerdict.Allow, d.Verdict);
        g.Release(Ep("10.0.0.69", 48016)); // the old link times out later: does not free the new link's seat
        Assert.Equal(Ep("10.0.0.69", 50124), g.Snapshot().Single().Cab);
    }
}

public partial class MultiLmEndToEndTests
{
    /// <summary>ULG 9 (terminal registration) with the terminal index at +28 and a cab id like a real cab's at +24.</summary>
    internal static byte[] Ulg9(uint index, IPAddress cab)
    {
        var p = (byte[])RelayEndToEndTests.Fixture().Single(e => e.Dir == "cab" && e.Seq == 6).Bytes.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(24), CabIdFor(cab, index));
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(28), index);
        return p;
    }
    /// <summary>ULG 8 status from the cab registered by <see cref="Boot"/> (its own terminal id, like a real cab).</summary>
    static byte[] StateFor(string cabIp, uint index, byte state)
    {
        var p = State(state);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(24), CabIdFor(IPAddress.Parse(cabIp), index));
        return p;
    }
    static uint CabIdFor(IPAddress cab, uint index) => ((uint)cab.GetAddressBytes()[3] << 24) | 0x026400u | (0x41u + index);

    /// <summary>Test menu Exit &amp; Save: ULG 8 state 11 and ctl 3 (cab id at +24).</summary>
    static async Task ExitSave(SimCab c, IPAddress cab, uint index)
    {
        await c.SendAsync(2, State(11));
        var p = new byte[48];
        BinaryPrimitives.WriteUInt32LittleEndian(p, 48);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(16), 0x203850);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(24), CabIdFor(cab, index));
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(32), 1);
        await c.SendAsync(0, p);
    }

    /// <summary>A cab booting on <paramref name="port"/> with TERMINAL No. index+1: link, hello, ULG 9.</summary>
    static async Task<SimCab> Boot(RelayNode relay, string relayIp, string cabIp, int port, uint index, bool expectServed = true)
    {
        var c = new SimCab(new IPEndPoint(IPAddress.Parse(relayIp), relay.SessionPort), new IPEndPoint(IPAddress.Parse(cabIp), port));
        await c.ConnectAsync();
        await c.SendAsync(0, Hello);
        Assert.Single(await c.WaitFor(1));
        await c.SendAsync(2, Ulg9(index, IPAddress.Parse(cabIp)));
        if (expectServed) Assert.True((await c.WaitFor(3)).Count >= 3, "ULG 9 answered");
        return c;
    }

    /// <summary>Exit &amp; Save then the re-registration the cab does right after (new link, hello, ULG 9). Port unchanged.</summary>
    static async Task ReRegister(SimCab c, string cabIp, uint oldIndex, uint newIndex)
    {
        await ExitSave(c, IPAddress.Parse(cabIp), oldIndex);
        await Task.Delay(100);
        await c.ResetLinkAsync();
        await c.SendAsync(0, Hello);
        await c.SendAsync(2, Ulg9(newIndex, IPAddress.Parse(cabIp)));
        await Task.Delay(150);
    }

    [Fact]
    public async Task LiveTest_SecondCabChangesToTakenSeatViaTestMenu_IsRefused_FirstKeepsPlaying()
    {
        // 11/18 live test: V29 booted as seat 16 (port 48016), P2 as seat 3 (port 48003), both on one PC (own IPs).
        // P2's TERMINAL No. was changed to 16 in the test menu (Exit & Save): the game keeps port 48003, so the seat
        // check by port saw seats 3 and 16 and refused nothing. The seat the cab says (ULG 9) is what counts.
        var net = NextIp();
        await using var rig = Start(Catalog());
        var r = await rig.Relay(net + "245", id: "DESKTOP-TEST");
        await using var v29 = await Boot(r, net + "245", net + "69", 48016, 15);
        await using var p2 = await Boot(r, net + "245", net + "73", 48003, 2);
        Assert.True(await Until(() => rig.Hub.CabsOn("main") == 2), rig.All());

        await ReRegister(p2, net + "73", 2, 15);
        Assert.True(await Until(() => rig.Logged($"cab {net}73 refused: seat 16 is taken by cab {net}69")), rig.All());
        Assert.True(await Until(() => rig.Hub.CabsOn("main") == 1), rig.All());
        var seats = await SeatsOn(rig, "main");
        Assert.Equal(16, Assert.Single(seats).Seat);
        Assert.Equal(new[] { 16 }, r.TakenSeats.Select(s => s.Seat));
        Assert.Equal(IPAddress.Parse(net + "69"), r.TakenSeats.Single().Cab.Address);

        // the refused cab gets nothing more (no link); the first keeps being answered
        var before = (await p2.WaitFor(0, 0)).Count;
        await p2.SendAsync(2, State(2));
        await Task.Delay(300);
        Assert.Equal(before, (await p2.WaitFor(0, 0)).Count);
        var had = (await v29.WaitFor(0, 0)).Count;
        await v29.SendAsync(2, StateFor(net + "69", 15, 2));
        Assert.True((await v29.WaitFor(had + 2)).Count >= had + 2, "first cab still served");
        // logged once, not once per packet
        lock (rig.Log) Assert.Single(rig.Log, l => l.Contains($"cab {net}73 refused"));
    }

    [Fact]
    public async Task ExitSave_SameSeat_IsTheSameCabContinuing_CountsStayRight()
    {
        var net = NextIp();
        await using var rig = Start(Catalog());
        var r = await rig.Relay(net + "245", id: "DESKTOP-TEST");
        await using var v29 = await Boot(r, net + "245", net + "69", 48016, 15);
        for (var i = 0; i < 3; i++) await ReRegister(v29, net + "69", 15, 15);
        Assert.True(await Until(() => rig.Logged("re-registered; cab 1 retired")), rig.All());
        await Task.Delay(300);
        Assert.Equal(1, rig.Hub.CabsOn("main"));
        var listing = (await RelayNode.ListLmsAsync("127.0.0.1", rig.Hub.Port, "x", TokBytes, CancellationToken.None)).Single(l => l.Id == "main");
        Assert.Equal(1, listing.Cabs);
        Assert.Equal(15, listing.SeatsFree);
        Assert.Equal(16, Assert.Single(listing.Seats!).Seat);
        Assert.False(rig.Logged("refused"), rig.All());
    }

    [Fact]
    public async Task ExitSave_ToAFreeSeat_MovesTheSeat_OldOneIsFreeForOthers()
    {
        var net = NextIp();
        await using var rig = Start(Catalog());
        var r = await rig.Relay(net + "245", id: "DESKTOP-TEST");
        await using var v29 = await Boot(r, net + "245", net + "69", 48016, 15);
        await ReRegister(v29, net + "69", 15, 0);             // TERMINAL No. 1, still on port 48016
        Assert.True(await UntilAsync(async () => (await SeatsOn(rig, "main")).SingleOrDefault()?.Seat == 1), rig.All());
        Assert.Equal(new[] { 1 }, r.TakenSeats.Select(s => s.Seat));
        await using var other = await Boot(r, net + "245", net + "72", 48016, 15); // seat 16 is free now
        Assert.True(await Until(() => rig.Hub.CabsOn("main") == 2), rig.All());
        Assert.Equal(new int?[] { 1, 16 }, (await SeatsOn(rig, "main")).Select(s => s.Seat));
    }

    [Fact]
    public async Task TwoGameInstancesOnOneIp_SameSeat_SecondRefused_FirstKeepsPlaying()
    {
        var net = NextIp();
        await using var rig = Start(Catalog());
        var r = await rig.Relay(net + "245", id: "DESKTOP-TEST");
        await using var first = await Boot(r, net + "245", net + "69", 48016, 15);
        // the second instance could not bind 48016 and runs on another port, but says TERMINAL No. 16 too
        await using var second = await Boot(r, net + "245", net + "69", 50016, 15, expectServed: false);
        Assert.True(await Until(() => rig.Logged($"cab {net}69 refused: seat 16 is taken by cab {net}69")), rig.All());
        Assert.True(await Until(() => rig.Hub.CabsOn("main") == 1), rig.All());
        var had = (await first.WaitFor(0, 0)).Count;
        await first.SendAsync(2, StateFor(net + "69", 15, 2));
        Assert.True((await first.WaitFor(had + 2)).Count >= had + 2, "first cab still served");
    }

    [Fact]
    public async Task SameCabRestartsOnNewPort_KeepsItsSeat_OldEntryRetiredAtOnce()
    {
        var net = NextIp();
        await using var rig = Start(Catalog());
        var r = await rig.Relay(net + "245", id: "DESKTOP-TEST");
        var first = await Boot(r, net + "245", net + "69", 50100, 15);
        Assert.True(await Until(() => rig.Hub.CabsOn("main") == 1), rig.All());
        await first.DisposeAsync();                            // game closed (no goodbye), started again
        await Task.Delay(1300);
        await using var again = await Boot(r, net + "245", net + "69", 50101, 15);
        Assert.True(rig.Logged($"cab {net}69 restarted on a new session port"), rig.All());
        Assert.True(await Until(() => rig.Hub.CabsOn("main") == 1), rig.All()); // not 2 until the old link times out
        Assert.Equal(16, Assert.Single(await SeatsOn(rig, "main")).Seat);
        Assert.False(rig.Logged("refused"), rig.All());
    }

    [Fact]
    public async Task SameCabReboot_SamePort_KeepsItsSeat()
    {
        var net = NextIp();
        await using var rig = Start(Catalog());
        var r = await rig.Relay(net + "245", id: "DESKTOP-TEST");
        var first = await Boot(r, net + "245", net + "69", 48016, 15);
        await first.DisposeAsync();
        await using var again = await Boot(r, net + "245", net + "69", 48016, 15);
        Assert.True(await Until(() => rig.Hub.CabsOn("main") == 1), rig.All());
        Assert.Equal(16, Assert.Single(await SeatsOn(rig, "main")).Seat);
        Assert.False(rig.Logged("refused"), rig.All());
    }

    [Fact]
    public async Task Hub_SharedLm_CabMovesOntoAnotherHomesSeat_IsRefusedByTheHub()
    {
        var net = NextIp();
        await using var rig = Start(Catalog(LmSharing.SharedExperimental));
        var ra = await rig.Relay(net + "2", lm: "casual", id: "home-a");
        var rb = await rig.Relay(net + "3", lm: "casual", id: "home-b");
        await using var a = await Boot(ra, net + "2", net + "21", 48004, 3);
        await using var b = await Boot(rb, net + "3", net + "31", 48005, 4);
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 2), rig.All());
        await ReRegister(b, net + "31", 4, 3);                // home-b's cab changes to TERMINAL No. 4 (port stays 48005)
        Assert.True(await Until(() => rig.Logged("refused: seat 4 is taken by cab 1 on 'home-a'")), rig.All());
        Assert.True(await Until(() => rig.Hub.CabsOn("casual") == 1), rig.All());
        Assert.Equal("home-a", Assert.Single(await SeatsOn(rig, "casual")).Relay);
    }

    static async Task<bool> UntilAsync(Func<Task<bool>> cond, int ms = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms) { if (await cond()) return true; await Task.Delay(20); }
        return await cond();
    }
}
