using System.Buffers.Binary;
using System.Text;
using Exvs2LmStandin.Lm;
using Exvs2LmStandin.Replays;

namespace Exvs2LmStandin.Tests;

public class ReplayOfferTests
{
    [Fact]
    public void RecvCheck_IsOfficialOfferLayout()
    {
        var body = Svd1.Body(CabReplay.Json());
        var crc = Svd1.Crc64(body);
        var p = ReplayOffer.BuildCheck((uint)body.Length, crc, tail: 0);
        Assert.Equal(64, p.Length);
        Assert.Equal(64u, BinaryPrimitives.ReadUInt32LittleEndian(p));
        Assert.Equal(ReplayOffer.RecvCheck, BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4)));
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(6)));
        Assert.Equal(ReplayOffer.RecvCheckTarget, BinaryPrimitives.ReadUInt64LittleEndian(p.AsSpan(16)));
        Assert.Equal(ReplayOffer.RoleLm, BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(24)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(28)));
        Assert.Equal((uint)body.Length, BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(32)));
        Assert.Equal(ReplayOffer.OfferExtra, BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(36)));
        Assert.Equal(crc, BinaryPrimitives.ReadUInt64LittleEndian(p.AsSpan(40)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(48)));
    }

    [Fact]
    public void RecvUpdate_SplitsBodyInto256ByteChunks_LastFlagOnTheEnd()
    {
        var body = new byte[300];
        for (var i = 0; i < body.Length; i++) body[i] = (byte)(i * 3);
        var a = ReplayOffer.BuildChunk(body, 0, 0);
        var b = ReplayOffer.BuildChunk(body, 256, 1);
        Assert.Equal(320, a.Length);
        Assert.Equal(ReplayOffer.RecvUpdate, BinaryPrimitives.ReadUInt16LittleEndian(a.AsSpan(4)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(a.AsSpan(24))); // not last
        Assert.Equal(ReplayOffer.RoleLm, BinaryPrimitives.ReadUInt32LittleEndian(a.AsSpan(32)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(a.AsSpan(36)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(a.AsSpan(40)));
        Assert.Equal(300u, BinaryPrimitives.ReadUInt32LittleEndian(a.AsSpan(44)));
        Assert.Equal(256u, BinaryPrimitives.ReadUInt32LittleEndian(a.AsSpan(48)));
        Assert.Equal(body.AsSpan(0, 256).ToArray(), a.AsSpan(52, 256).ToArray());
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(24))); // last
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(36)));
        Assert.Equal(256u, BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(40)));
        Assert.Equal(44u, BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(48)));
        Assert.Equal(body.AsSpan(256, 44).ToArray(), b.AsSpan(52, 44).ToArray());
    }
}

public class WatchStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "exvs2-watchstore-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void Prepare_WritesOneListEntry_WithMatchingCrc()
    {
        var body = Svd1.Body(CabReplay.Json(1795546311, "WATCH-A"));
        var src = Path.Combine(_dir, "src.bin");
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(src, Svd1.Wrap(body));
        var dest = Path.Combine(_dir, "game");
        var r = WatchStore.Prepare(dest, src);
        Assert.Equal(body, r.Body);
        Assert.Equal(Svd1.Crc64(body), r.Crc);
        Assert.Equal(body.Length, r.Size);
        Assert.Equal(new[] { r.FileName }, ReplayStoreWriter.ListedFiles(dest));
        var listed = ReplayStoreWriter.ListedFiles(dest);
        Assert.Single(listed);
    }

    [Fact]
    public void LoadBody_AcceptsWrappedFileOrBareBody()
    {
        var body = Svd1.Body(CabReplay.Json());
        Directory.CreateDirectory(_dir);
        var wrap = Path.Combine(_dir, "w.bin");
        var bare = Path.Combine(_dir, "b.bin");
        File.WriteAllBytes(wrap, Svd1.Wrap(body));
        File.WriteAllBytes(bare, body);
        Assert.Equal(body, WatchStore.LoadBody(wrap));
        Assert.Equal(body, WatchStore.LoadBody(bare));
    }

    [Fact]
    public void LoadBody_RejectsJunk()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "no.bin");
        File.WriteAllBytes(path, "this is not a replay"u8.ToArray());
        Assert.Throws<Svd1Exception>(() => WatchStore.LoadBody(path));
    }
}

public class ReplayWatchTests
{
    private static byte[] StartCall()
    {
        var p = new byte[48];
        BinaryPrimitives.WriteUInt32LittleEndian(p, 48);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4), ReplayOffer.SendStart);
        return p;
    }

    private static byte[] ChunkAck(uint taken)
    {
        var p = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(p, 32);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4), ReplayOffer.RecvUpdate);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(6), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(12), taken);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(16), ReplayOffer.ChunkWaitMs);
        return p;
    }

    [Fact]
    public void OffersOnce_AfterTheDelay()
    {
        var now = 1000L;
        var body = Svd1.Body(CabReplay.Json());
        var w = new ReplayWatch(body, offerAfterMs: 50, nowMs: () => now);
        w.CabUp("cab-a", now);
        Assert.Empty(w.Tick(now));
        var due = w.Tick(now + 50);
        Assert.Single(due);
        Assert.Equal("cab-a", due[0].Cab);
        var p = due[0].Out.Payload;
        Assert.Equal(ReplayOffer.RecvCheck, BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4)));
        Assert.Equal((uint)body.Length, BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(32)));
        Assert.Equal(Svd1.Crc64(body), BinaryPrimitives.ReadUInt64LittleEndian(p.AsSpan(40)));
        Assert.Empty(w.Tick(now + 100)); // already offered
    }

    [Fact]
    public void AfterCabAsks_SendsChunks_WaitingOnEachAck()
    {
        var now = 0L;
        var body = new byte[300];
        for (var i = 0; i < body.Length; i++) body[i] = (byte)i;
        var w = new ReplayWatch(body, offerAfterMs: 0, nowMs: () => now);
        w.CabUp("cab-a", now);
        Assert.Single(w.Tick(now)); // offer
        var first = w.Handle("cab-a", StartCall());
        Assert.Single(first);
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(first[0].Payload.AsSpan(24)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(first[0].Payload.AsSpan(40)));
        Assert.Equal((uint)body.Length, BinaryPrimitives.ReadUInt32LittleEndian(first[0].Payload.AsSpan(44)));
        Assert.Empty(w.Handle("cab-a", ChunkAck(256)));
        Assert.Empty(w.Tick(now + 10)); // still in the 62 ms wait
        now = 62;
        var next = w.Tick(now);
        Assert.Single(next);
        var last = BinaryPrimitives.ReadUInt32LittleEndian(next[0].Out.Payload.AsSpan(24)) == 1;
        Assert.True(last);
        Assert.Equal(256u, BinaryPrimitives.ReadUInt32LittleEndian(next[0].Out.Payload.AsSpan(40)));
    }

    [Fact]
    public void ZeroTaken_StopsTheSend()
    {
        var now = 0L;
        var body = new byte[300];
        var w = new ReplayWatch(body, offerAfterMs: 0, nowMs: () => now);
        w.CabUp("cab-a", now);
        w.Tick(now);
        Assert.Single(w.Handle("cab-a", StartCall()));
        w.Handle("cab-a", ChunkAck(0));
        now = 10_000;
        Assert.Empty(w.Tick(now));
    }

    [Fact]
    public void IsPullMessage_DoesNotTakeUploadChecks()
    {
        var body = Svd1.Body(CabReplay.Json());
        var upload = CabReplay.Check(1, body);
        Assert.False(ReplayOffer.IsPullMessage(2, upload));
        Assert.True(ReplayReceiver.IsReplayMessage(2, upload));
        Assert.True(ReplayOffer.IsPullMessage(2, StartCall()));
        Assert.False(ReplayReceiver.IsReplayMessage(2, StartCall()));
    }
}
