using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Exvs2LmStandin.Relay;
using Exvs2LmStandin.Replays;
using Xunit;

namespace Exvs2LmStandin.Tests;

/// <summary>Builds what a cab sends for one replay (layout from docs/PROTOCOL.md §7), with made-up content.</summary>
internal static class CabReplay
{
    public const ulong CheckTarget = 0x1111_1111, UpdateTarget = 0x2222_2222, Callback = 0x7FF6_1234_5678UL; // made-up values; the LM ignores them

    /// <summary>A small replay JSON shaped like the game's (no real player data).</summary>
    public static byte[] Json(uint saveTime = 1795546311, string name = "PLAYER-A", int stage = 25, int pad = 0)
    {
        var st = new Dictionary<string, object>
        {
            [".data.m_SaveTimeUTC"] = new { type = 4, value = new[] { saveTime, 0u } },
            [".data.m_GameVersion.m_Major"] = new { type = 1, value = 13 },
            [".data.m_GameVersion.m_Minor"] = new { type = 1, value = 30 },
            [".data.m_GameVersion.m_Micro"] = new { type = 1, value = 106547 },
            [".data.m_BattleInfo.m_StageNetowrkId"] = new { type = 2, value = stage },
            [".data.m_BattleInfo.m_WinTeamId"] = new { type = 1, value = 0 },
            [".data.m_BattleInfo.m_SpotName"] = new { type = 8, value = Convert.ToBase64String(Encoding.UTF8.GetBytes("SHOP\0\0")) },
            [".data.m_BattleInfo.m_PlayerInfo.[0].m_Name"] = new { type = 7, value = Convert.ToBase64String(Encoding.UTF8.GetBytes(name + "\0\0\0\0")) },
            [".data.m_BattleInfo.m_PlayerInfo.[0].m_IsHuman"] = new { type = 1, value = 1 },
            [".data.m_BattleCoreBinary.size"] = new { type = 1, value = pad },
            [".data.m_EventInfo.[0].m_OccurredFrame"] = new { type = 2, value = 120 },
        };
        for (var i = 0; i < pad; i++) st[$".data.m_EventInfo.[{i + 1}].m_OccurredFrame"] = new { type = 2, value = i * 7919 % 100003 };
        return JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["format_version"] = 1, ["storage"] = st }, new JsonSerializerOptions { WriteIndented = true });
    }

    public static byte[] Check(uint terminal, byte[] body, ulong? crc = null)
    {
        var p = new byte[64];
        BinaryPrimitives.WriteUInt32LittleEndian(p, 64);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4), 24);
        BinaryPrimitives.WriteUInt64LittleEndian(p.AsSpan(16), CheckTarget);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(24), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(28), terminal);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(32), (uint)body.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(p.AsSpan(40), crc ?? Svd1.Crc64(body));
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(48), 0x55);
        BinaryPrimitives.WriteUInt64LittleEndian(p.AsSpan(56), Callback);
        return p;
    }

    /// <summary>The chunks, 256 bytes each, last flag on the final one (what the cab's sender does).</summary>
    public static List<byte[]> Updates(uint terminal, byte[] body, uint firstSeq = 0)
    {
        var r = new List<byte[]>();
        uint seq = firstSeq;
        for (var off = 0; off < body.Length || off == 0 && body.Length == 0; off += 256)
        {
            var len = Math.Min(256, body.Length - off);
            var p = new byte[320];
            BinaryPrimitives.WriteUInt32LittleEndian(p, 320);
            BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4), 26);
            BinaryPrimitives.WriteUInt64LittleEndian(p.AsSpan(16), UpdateTarget);
            BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(24), body.Length <= off + 256 ? 1u : 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(28), terminal);
            BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(32), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(36), seq++);
            BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(40), (uint)off);
            BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(44), (uint)body.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(48), (uint)len);
            body.AsSpan(off, len).CopyTo(p.AsSpan(52));
            BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(308), 0x66 + seq);
            BinaryPrimitives.WriteUInt64LittleEndian(p.AsSpan(312), Callback + 0x10);
            r.Add(p);
        }
        return r;
    }

    public static uint U32(byte[] p, int o) => BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(o));
    public static (int Id, int Flag) Id(byte[] p) => (BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4)), BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(6)));
}

public class Svd1Tests
{
    [Fact]
    public void Crc64_IsTheXzPolynomialWithoutTheFinalInversion()
    {
        // CRC-64/XZ("123456789") = 0x995DC9BBDF1939FA; the game skips XZ's final XOR, so it keeps the complement.
        Assert.Equal(~0x995DC9BBDF1939FAUL, Svd1.Crc64("123456789"u8));
        Assert.Equal(ulong.MaxValue, Svd1.Crc64(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void Body_Wrap_Unwrap_Json_RoundTrip_LikeTheGame()
    {
        var json = CabReplay.Json();
        var body = Svd1.Body(json);
        Assert.Equal(0x0389, BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(12)));
        Assert.Equal(0x0064, BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(14)));
        Assert.Equal(0x78, body[16]); Assert.Equal(0x9C, body[17]);                     // zlib default level, like the game
        var file = Svd1.Wrap(body);
        Assert.Equal("svd1"u8.ToArray(), file[..4]);
        Assert.Equal(body, Svd1.Unwrap(file));
        Assert.Equal(json, Svd1.Json(body));
    }

    [Fact]
    public void Tampering_IsRefused()
    {
        var body = Svd1.Body(CabReplay.Json());
        var bad = (byte[])body.Clone(); bad[^1] ^= 1;
        Assert.Throws<Svd1Exception>(() => Svd1.Json(bad));                               // data check
        var file = Svd1.Wrap(body); file[^1] ^= 1;
        Assert.Throws<Svd1Exception>(() => Svd1.Unwrap(file));                            // SHA-1
        var magic = (byte[])body.Clone(); magic[12] = 0;
        Assert.Throws<Svd1Exception>(() => Svd1.Json(magic));
        Assert.Throws<Svd1Exception>(() => Svd1.Json("MZ\x90\0 this is not a replay at all"u8.ToArray()));
    }
}

public class ReplayStoreWriterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "standin-replays-" + Guid.NewGuid().ToString("N"));
    private string Store => Path.Combine(_dir, "game", "29", "replay_store");
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }
    private ReplayStoreWriter Writer() => new(Path.Combine(_dir, "game")) { BackupDir = Path.Combine(_dir, "backups") };

    [Fact]
    public void Save_WritesTheBodyUnchanged_NamedBySaveTime_AndListsIt()
    {
        var body = Svd1.Body(CabReplay.Json());
        var r = Writer().Save(body);
        Assert.True(r.Saved); Assert.True(r.ListUpdated, r.Message);
        Assert.Equal("20261124_185151_00000000.bin", r.File);                         // 1795546311 = 2026-11-24 18:51:51 UTC
        Assert.Equal(Svd1.Wrap(body), File.ReadAllBytes(Path.Combine(Store, r.File!)));
        Assert.Equal(new[] { r.File! }, ReplayStoreWriter.ListedFiles(Path.Combine(_dir, "game")));

        using var doc = JsonDocument.Parse(Svd1.Json(Svd1.Unwrap(File.ReadAllBytes(Path.Combine(Store, "replay_list.json")))));
        var st = doc.RootElement.GetProperty("storage");
        Assert.Equal(1, doc.RootElement.GetProperty("format_version").GetInt32());
        Assert.Equal(1, st.GetProperty(".list.m_FileList.size").GetProperty("value").GetInt32());
        Assert.Equal(4, st.GetProperty(".list.m_FileList.[0].m_SaveTimePosixUTC").GetProperty("type").GetInt32());
        Assert.Equal(1795546311u, st.GetProperty(".list.m_FileList.[0].m_SaveTimePosixUTC").GetProperty("value")[0].GetUInt32());
        Assert.Equal(25, st.GetProperty(".list.m_FileList.[0].m_BattleInfo.m_StageNetowrkId").GetProperty("value").GetInt32());
        Assert.Equal(13, st.GetProperty(".list.m_FileList.[0].m_GameVersion.m_Major").GetProperty("value").GetInt32());
        var fn = st.GetProperty(".list.m_FileList.[0].m_FileName");
        Assert.Equal(7, fn.GetProperty("type").GetInt32());
        var raw = Convert.FromBase64String(fn.GetProperty("value").GetString()!);
        Assert.Equal(260, raw.Length);
        Assert.StartsWith("./29/replay_store/20261124_185151_00000000.bin\0", Encoding.UTF8.GetString(raw));
        Assert.False(st.TryGetProperty(".list.m_FileList.[0].m_EventInfo.[0].m_OccurredFrame", out _));  // only list fields
        Assert.DoesNotContain("\r", Encoding.UTF8.GetString(Svd1.Json(Svd1.Unwrap(File.ReadAllBytes(Path.Combine(Store, "replay_list.json"))))));
        Assert.Empty(Directory.GetFiles(Store, "*.standin-tmp"));
    }

    [Fact]
    public void NewestFirst_ExistingEntriesKept_SameSecondGetsNextCounter_DuplicateIgnored()
    {
        var w = Writer();
        var a = Svd1.Body(CabReplay.Json(1795546000, "A"));
        var b = Svd1.Body(CabReplay.Json(1795546311, "B"));
        var c = Svd1.Body(CabReplay.Json(1795546311, "C"));                             // same second as b
        Assert.True(w.Save(a).Saved);
        Assert.True(w.Save(b).Saved);
        var rc = w.Save(c);
        Assert.Equal("20261124_185151_00000001.bin", rc.File);
        var again = w.Save(b);
        Assert.False(again.Saved);                                                         // exact same replay: nothing new
        Assert.Equal(new[] { "20261124_185151_00000001.bin", "20261124_185151_00000000.bin", "20261124_184640_00000000.bin" },
            ReplayStoreWriter.ListedFiles(Path.Combine(_dir, "game")));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(_dir, "backups"), "replay_list-*.json").Length); // one copy per change after the first
    }

    [Fact]
    public void ListThatFailsItsChecks_IsLeftAlone_ButTheReplayIsSaved()
    {
        Directory.CreateDirectory(Store);
        var junk = "not an svd1 list"u8.ToArray();
        File.WriteAllBytes(Path.Combine(Store, "replay_list.json"), junk);
        var r = Writer().Save(Svd1.Body(CabReplay.Json()));
        Assert.True(r.Saved);
        Assert.False(r.ListUpdated);
        Assert.Contains("left alone", r.Message);
        Assert.Equal(junk, File.ReadAllBytes(Path.Combine(Store, "replay_list.json")));
        Assert.True(File.Exists(Path.Combine(Store, r.File!)));
    }

    [Fact]
    public void ListIsCapped_OldFilesStay()
    {
        var w = new ReplayStoreWriter(Path.Combine(_dir, "game")) { MaxListEntries = 2 };
        for (uint i = 0; i < 3; i++) Assert.True(w.Save(Svd1.Body(CabReplay.Json(1795546000 + i * 60, "P" + i))).Saved);
        Assert.Equal(2, ReplayStoreWriter.ListedFiles(Path.Combine(_dir, "game")).Count);
        Assert.Equal(3, Directory.GetFiles(Store, "*.bin").Length);
    }

    [Fact]
    public void NotAReplay_IsRefused_AndNothingIsWritten()
    {
        var other = Svd1.Body("{\"format_version\":1,\"storage\":{\".list.m_FileList.size\":{\"type\":1,\"value\":0}}}"u8.ToArray());
        Assert.Throws<Svd1Exception>(() => Writer().Save(other));
        Assert.Throws<Svd1Exception>(() => Writer().Save(new byte[100]));
        Assert.False(Directory.Exists(Store) && Directory.GetFiles(Store).Length > 0);
    }
}

public class ReplayReceiverTests
{
    private static (ReplayReceiver R, List<ReplayUpload> Done, List<string> Log) New(Func<long>? now = null)
    {
        var done = new List<ReplayUpload>(); var log = new List<string>();
        return (new ReplayReceiver(now) { Completed = done.Add, Info = log.Add, Warn = log.Add }, done, log);
    }

    [Fact]
    public void Offer_GetsEmptyReturn_ThenSendStart_ThenEveryChunkIsTaken()
    {
        var (r, done, _) = New();
        var body = Svd1.Body(CabReplay.Json(pad: 300));
        Assert.True(body.Length > 1000);
        var check = CabReplay.Check(3, body);
        var out1 = r.Handle("cab", check);
        Assert.Equal(2, out1.Count);
        var ret = out1[0].Payload;
        Assert.Equal((24, 1), CabReplay.Id(ret));
        Assert.Equal(32, ret.Length);
        Assert.Equal(0u, CabReplay.U32(ret, 12));
        Assert.Equal(0x55u, CabReplay.U32(ret, 20));                                     // request's u32 before the tail
        Assert.Equal(check[^8..], ret[^8..]);                                              // tail echoed
        var start = out1[1].Payload;
        Assert.Equal((25, 0), CabReplay.Id(start));
        Assert.Equal(48, start.Length);
        Assert.Equal(48u, CabReplay.U32(start, 0));
        Assert.Equal(ReplayReceiver.SendStartTarget, BinaryPrimitives.ReadUInt64LittleEndian(start.AsSpan(16)));
        Assert.Equal(0u, CabReplay.U32(start, 24)); Assert.Equal(2u, CabReplay.U32(start, 28)); // LM index 0, role 2
        Assert.Empty(r.Handle("cab", ReplayReceiver.Return(25, start, 40, 0, 0)));         // cab's return for 25: nothing to send

        var ups = CabReplay.Updates(3, body);
        for (var i = 0; i < ups.Count; i++)
        {
            var o = r.Handle("cab", ups[i]);
            var a = Assert.Single(o).Payload;
            Assert.Equal((26, 1), CabReplay.Id(a));
            Assert.Equal((uint)Math.Min(256, body.Length - i * 256), CabReplay.U32(a, 12)); // bytes taken
            Assert.Equal(62u, CabReplay.U32(a, 16));
            Assert.Equal(CabReplay.U32(ups[i], 308), CabReplay.U32(a, 20));
            Assert.Equal(ups[i][^8..], a[^8..]);
        }
        var up = Assert.Single(done);
        Assert.Equal(body, up.Body);
        Assert.Equal(3u, up.Terminal);
        Assert.Equal(0, r.Pending);
    }

    [Fact]
    public void ChunkWithoutOffer_OrOutOfPlace_GetsZero_SoTheCabStops()
    {
        var (r, done, _) = New();
        var body = Svd1.Body(CabReplay.Json(pad: 100));
        var ups = CabReplay.Updates(1, body);
        Assert.Equal(0u, CabReplay.U32(Assert.Single(r.Handle("x", ups[0])).Payload, 12));
        r.Handle("x", CabReplay.Check(1, body));
        Assert.Equal(0u, CabReplay.U32(Assert.Single(r.Handle("x", ups[1])).Payload, 12)); // skipped chunk 0
        Assert.Equal(0, r.Pending);
        Assert.Empty(done);
    }

    [Fact]
    public void WrongCrc_IsDropped_AfterTheLastChunk()
    {
        var (r, done, log) = New();
        var body = Svd1.Body(CabReplay.Json());
        r.Handle("c", CabReplay.Check(2, body, crc: 12345));
        foreach (var u in CabReplay.Updates(2, body)) r.Handle("c", u);
        Assert.Empty(done);
        Assert.Contains(log, l => l.Contains("CRC-64"));
    }

    [Fact]
    public void Oversize_OrNotFromACab_IsRefused_WithoutSendStart()
    {
        var (r, _, _) = New();
        var big = CabReplay.Check(1, new byte[100]);
        BinaryPrimitives.WriteUInt32LittleEndian(big.AsSpan(32), 64u << 20);
        Assert.Single(r.Handle("c", big));
        var lm = CabReplay.Check(1, new byte[100]);
        BinaryPrimitives.WriteUInt32LittleEndian(lm.AsSpan(24), 2);
        Assert.Single(r.Handle("c", lm));
        Assert.Equal(0, r.Pending);
    }

    [Fact]
    public void QuietTransfer_IsSwept()
    {
        long now = 0;
        var (r, _, _) = New(() => now);
        r.Handle("c", CabReplay.Check(1, Svd1.Body(CabReplay.Json())));
        Assert.Equal(1, r.Pending);
        now += 31_000; r.Sweep();
        Assert.Equal(0, r.Pending);
    }

    [Fact]
    public void OnlyReplayMessages_AreClaimed()
    {
        Assert.True(ReplayReceiver.IsReplayMessage(2, CabReplay.Check(1, new byte[20])));
        Assert.False(ReplayReceiver.IsReplayMessage(0, CabReplay.Check(1, new byte[20])));
        var keepalive = new byte[56]; BinaryPrimitives.WriteUInt32LittleEndian(keepalive, 56); BinaryPrimitives.WriteUInt16LittleEndian(keepalive.AsSpan(4), 8);
        Assert.False(ReplayReceiver.IsReplayMessage(2, keepalive));
        var live = (byte[])CabReplay.Check(1, new byte[20]).Clone(); BinaryPrimitives.WriteUInt16LittleEndian(live.AsSpan(4), 27);
        Assert.False(ReplayReceiver.IsReplayMessage(2, live));
    }
}

public class ReplayRelayEndToEndTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "standin-replays-e2e-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private RelayNode Node(List<string> log, string? folder, List<ReplaySaveResult>? saved = null) => new(new RelayOptions
    {
        LanIp = IPAddress.Parse("127.0.0.2"), HubHost = "", RelayId = "replay-test", SessionPort = 0, Discovery = false,
        ReplayFolder = folder, ReplayBackupDir = folder is null ? null : Path.Combine(_dir, "backups"),
        ReplaySaved = r => { lock (log) saved?.Add(r); },
        Info = s => { lock (log) log.Add(s); }, Warn = s => { lock (log) log.Add(s); }, Debug = _ => { },
    });

    [Fact]
    public async Task LocalStandIn_ReceivesAReplay_AndWritesItIntoTheGameFolder()
    {
        var log = new List<string>(); var saved = new List<ReplaySaveResult>();
        await using var relay = Node(log, Path.Combine(_dir, "lm"), saved);
        relay.Start();
        await using var cab = new RelayEndToEndTests.SimCab(new IPEndPoint(IPAddress.Parse("127.0.0.2"), relay.SessionPort));
        await cab.ConnectAsync();
        var body = Svd1.Body(CabReplay.Json(pad: 200));
        await cab.SendAsync(2, CabReplay.Check(4, body));
        var got = await cab.WaitFor(2);
        Assert.Equal((24, 1), RelayEndToEndTests.Id(got[0].M));
        Assert.Equal((25, 0), RelayEndToEndTests.Id(got[1].M));
        var ups = CabReplay.Updates(4, body);
        foreach (var u in ups) await cab.SendAsync(2, u);
        got = await cab.WaitFor(2 + ups.Count);
        Assert.Equal(2 + ups.Count, got.Count);
        Assert.All(got.Skip(2), g => Assert.Equal((26, 1), RelayEndToEndTests.Id(g.M)));

        var sw = Stopwatch.StartNew();
        while (relay.ReplaysSaved == 0 && sw.ElapsedMilliseconds < 5000) await Task.Delay(10);
        Assert.Equal(1, relay.ReplaysSaved);
        var file = Path.Combine(_dir, "lm", "29", "replay_store", "20261124_185151_00000000.bin");
        Assert.Equal(Svd1.Wrap(body), File.ReadAllBytes(file));
        Assert.Equal(new[] { "20261124_185151_00000000.bin" }, ReplayStoreWriter.ListedFiles(Path.Combine(_dir, "lm")));
        lock (log) Assert.True(saved.Single().ListUpdated);
    }

    [Fact]
    public async Task ReplaySavingOff_LeavesTheOfferUnanswered_AsBefore()
    {
        var log = new List<string>();
        await using var relay = Node(log, null);
        relay.Start();
        await using var cab = new RelayEndToEndTests.SimCab(new IPEndPoint(IPAddress.Parse("127.0.0.2"), relay.SessionPort));
        await cab.ConnectAsync();
        await cab.SendAsync(2, CabReplay.Check(4, Svd1.Body(CabReplay.Json())));
        var got = await cab.WaitFor(1, 800);
        Assert.Empty(got);
        Assert.False(Directory.Exists(Path.Combine(_dir, "lm")));
    }
}
