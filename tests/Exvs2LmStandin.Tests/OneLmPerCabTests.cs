using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Exvs2LmStandin.Discovery;
using Exvs2LmStandin.Lm;
using Exvs2LmStandin.Relay;
using Exvs2LmStandin.Replays;
using Xunit;
using SimCab = Exvs2LmStandin.Tests.RelayEndToEndTests.SimCab;

namespace Exvs2LmStandin.Tests;

/// <summary>
/// [2026-11-25] One LM per cab: four built-in LMs on one PC, each on its own address and serving only its own cab
/// (AllowedCabs), with the periodic announce sent only to that cab. Each cab must boot, take a card, get the same
/// operator settings (time rental) and save its replay into the shared replay folder exactly as with one LM, and
/// never hear another LM (two LMs heard = error 21-11). Loopback addresses stand in for the PC's IP aliases.
/// </summary>
public sealed class OneLmPerCabTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "standin-percab-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    static IPAddress Lm(int i) => IPAddress.Parse($"127.0.11.{i}");
    static IPAddress Cab(int i) => IPAddress.Parse($"127.0.12.{i}");
    static (int, int) Id(CabMessage m) => RelayEndToEndTests.Id(m);

    static ushort FreePort(Func<ushort, bool> okOnAll)
    {
        for (var tries = 0; tries < 50; tries++)
        {
            using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var p = (ushort)((IPEndPoint)u.Client.LocalEndPoint!).Port;
            u.Dispose();
            if (okOnAll(p)) return p;
        }
        throw new InvalidOperationException("no free UDP port");
    }

    static bool BindsEverywhere(ushort p)
    {
        var held = new List<UdpClient>();
        try
        {
            for (var i = 1; i <= 4; i++) { held.Add(new UdpClient(new IPEndPoint(Lm(i), p))); held.Add(new UdpClient(new IPEndPoint(Cab(i), p))); }
            return true;
        }
        catch (SocketException) { return false; }
        finally { foreach (var h in held) h.Dispose(); }
    }

    [Fact]
    public void Announce_goes_to_the_allowed_cabs_only_when_asked()
    {
        RelayOptions O(bool only, params string[] cabs) => new()
        {
            LanIp = Lm(1), HubHost = "", RelayId = "t", AnnounceToAllowedCabsOnly = only,
            AllowedCabs = new CabAllowList(cabs.Select(IPAddress.Parse)),
        };
        Assert.False(new RelayOptions { LanIp = Lm(1), HubHost = "", RelayId = "t" }.AnnounceToAllowedCabsOnly);   // default: broadcast as before
        Assert.Equal(new[] { IPAddress.Broadcast }, RelayNode.AnnounceTargets(O(false, "127.0.12.1")));
        Assert.Equal(new[] { IPAddress.Broadcast }, RelayNode.AnnounceTargets(O(true)));                        // no cab named: broadcast
        Assert.Equal(new[] { Cab(1) }, RelayNode.AnnounceTargets(O(true, "127.0.12.1")));
    }

    [Fact]
    public async Task Four_lms_on_one_pc_each_serve_only_their_cab_and_everything_still_works()
    {
        var ev = RelayEndToEndTests.Fixture();
        RelayEndToEndTests.Ev C(int s) => ev.Single(e => e.Dir == "cab" && e.Seq == s);
        var game = Path.Combine(_dir, "game");
        Directory.CreateDirectory(game);
        var disc = FreePort(BindsEverywhere);
        var sess = FreePort(p => p != disc && BindsEverywhere(p));
        var boot = new LmBootSettings { Groups = new List<LmGroupSettings?> { new() { TimeRental = 1 } } };
        var logs = Enumerable.Range(0, 4).Select(_ => new List<string>()).ToArray();
        var lms = new List<RelayNode>();
        var cabDisc = new List<UdpClient>();
        var sims = new List<SimCab>();
        try
        {
            for (var i = 1; i <= 4; i++)
            {
                var log = logs[i - 1];
                var n = new RelayNode(new RelayOptions
                {
                    LanIp = Lm(i), HubHost = "", RelayId = "pc-cab" + i, Discovery = true, DiscoveryPort = disc, Seats = 1, SessionPort = sess,
                    AnnounceIntervalMs = 100, AnnounceToAllowedCabsOnly = true, AllowedCabs = new CabAllowList(new[] { Cab(i) }),
                    LmSettings = boot, ReplayFolder = game, ReplayBackupDir = Path.Combine(_dir, "bk"), ReplayRejectDir = Path.Combine(_dir, "rej" + i),
                    Info = s => { lock (log) log.Add(s); }, Warn = s => { lock (log) log.Add("WARN " + s); }, Debug = _ => { },
                });
                n.Start();
                lms.Add(n);
                cabDisc.Add(new UdpClient(new IPEndPoint(Cab(i), disc)));
            }

            // Discovery: each cab's announce reaches every LM (as a broadcast would); only its own LM answers.
            for (var i = 1; i <= 4; i++)
            {
                var a = new DiscoveryPacket { Address = Cab(i), Port = disc, Group = 3, Role = DiscoveryPacket.RoleClient, TerminalIndex = (ushort)(i + 1), SessionPort = (ushort)(48001 + i + 1) }.ToBytes();
                for (var j = 1; j <= 4; j++) await cabDisc[i - 1].SendAsync(a, new IPEndPoint(Lm(j), disc));
            }
            var heard = Enumerable.Range(0, 4).Select(_ => new List<DiscoveryPacket>()).ToArray();
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 800)
                for (var i = 0; i < 4; i++)
                    while (cabDisc[i].Available > 0)
                    {
                        IPEndPoint? from = null;
                        var b = cabDisc[i].Receive(ref from);
                        if (DiscoveryPacket.TryParse(b, out var p) && p.IsLm) { heard[i].Add(p); Assert.Equal(Lm(i + 1), from!.Address); }
                    }
                    // (the loop above also asserts the sender address of every LM packet)
            for (var i = 0; i < 4; i++)
            {
                Assert.All(heard[i], p => Assert.Equal(Lm(i + 1), p.Address));       // never another LM: no 21-11
                Assert.Contains(heard[i], p => p.Flag == 1);                          // the direct reply
                Assert.Contains(heard[i], p => p.Flag == 0);                          // the periodic announce, sent to this cab only
            }

            // A cab that knocks on another cab's LM gets no accept.
            await using (var stray = new SimCab(new IPEndPoint(Lm(2), sess), new IPEndPoint(Cab(1), 0)))
                await stray.ConnectAsync(expectAccept: false, timeoutMs: 400);

            // Boot, card, time rental, replay: each cab on its own LM.
            for (var i = 1; i <= 4; i++)
            {
                var s = new SimCab(new IPEndPoint(Lm(i), sess), new IPEndPoint(Cab(i), 0));
                sims.Add(s);
                await s.ConnectAsync();
            }
            var r10 = new List<byte[]>();
            for (var i = 0; i < 4; i++)
            {
                var s = sims[i];
                await s.SendAsync(0, C(1).Bytes);
                await s.WaitFor(1);
                await s.SendAsync(0, C(2).Bytes);
                await s.WaitFor(4);
                foreach (var q in new[] { 3, 4, 5, 6, 7, 8 }) await s.SendAsync((byte)C(q).Kind, C(q).Bytes);
                var got = await s.WaitFor(9);
                Assert.Equal(new[] { (2, 1), (0, 0), (0, 0), (13, 1), (10, 1), (16, 1), (17, 1), (3, 0), (9, 1) }, got.Take(9).Select(g => Id(g.M)));
                r10.Add(got[4].M.Payload);
                await s.SendAsync(2, C(13).Bytes);                                    // ULG 22: the LM address is this cab's LM
                got = await s.WaitFor(10);
                Assert.Equal(Lm(i + 1).GetAddressBytes(), got[9].M.Payload[16..20]);

                var card = new byte[80];                                              // synthetic card insert
                BinaryPrimitives.WriteUInt32LittleEndian(card, 80); BinaryPrimitives.WriteUInt16LittleEndian(card.AsSpan(4), 11);
                "TESTCARD00000000000000000000000"u8.ToArray().CopyTo(card, 28);
                await s.SendAsync(2, card);
                got = await s.WaitFor(12);
                Assert.Contains((11, 1), got.Skip(10).Select(g => Id(g.M)));
            }
            // the same operator settings (time rental on) from every LM: 10r is identical apart from its clock (+16)
            byte[] NoClock(byte[] b) { var c = (byte[])b.Clone(); c.AsSpan(16, 4).Clear(); return c; }
            Assert.All(r10, b => Assert.Equal(NoClock(r10[0]), NoClock(b)));
            var tr = boot.Writes().Single(w => w.Name == "groups[0].timeRental");
            Assert.All(r10, b => Assert.Equal((uint)tr.Value, BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(tr.Offset))));
            for (var i = 0; i < 4; i++)
            {
                Assert.Equal(1, lms[i].CabCount);
                Assert.Equal(0, lms[i].LocalRelays);                                  // nothing of a cab reaches another store's cab
                Assert.All(lms[i].TakenSeats, t => Assert.Equal(Cab(i + 1), t.Cab.Address));
            }

            // Replays: all four cabs send theirs at once into the one shared replay folder.
            await Task.WhenAll(sims.Select(async (s, i) =>
            {
                var body = Svd1.Body(ReplaySendRecordTests.Record(CabReplay.Json(saveTime: 1795546311u + (uint)i * 7, name: "PLAYER-" + (char)('A' + i), pad: 50)));
                await s.SendAsync(2, CabReplay.Check((uint)i + 2, body));
                await s.WaitFor(13);
                foreach (var u in CabReplay.Updates((uint)i + 2, body)) await s.SendAsync(2, u);
            }));
            sw.Restart();
            while (lms.Sum(l => l.ReplaysSaved) < 4 && sw.ElapsedMilliseconds < 8000) await Task.Delay(20);
            Assert.All(lms, l => Assert.Equal(1, l.ReplaysSaved));
            Assert.Equal(4, ReplayStoreWriter.ListedFiles(game).Count);
            foreach (var log in logs) lock (log) Assert.DoesNotContain(log, l => l.Contains("another LM", StringComparison.Ordinal));
        }
        finally
        {
            foreach (var s in sims) await s.DisposeAsync();
            foreach (var u in cabDisc) u.Dispose();
            foreach (var n in lms) await n.DisposeAsync();
        }
    }
}
