using System.Buffers.Binary;
using Exvs2LmStandin.Lm;

namespace Exvs2LmStandin.Replays;

/// <summary>
/// Builds the official LM's replay *offer* (ULG 24, role 2) and, by inversion of the cab→LM upload,
/// the ULG 26 chunks an LM would send if a cab asked for the file (ULG 25). The offer layout is
/// taken from the official LM (same 64-byte check as a cab upload, role 2, terminal 0, size and
/// CRC-64 of the stored replay body, plus a fixed field the official LM sets the same on every
/// offer). The 25/26 *send* path has not been seen on a cab (cabs did not pull the official offer
/// in the captured session), so the chunk layout follows the cab's upload with role 2.
/// </summary>
public static class ReplayOffer
{
    public const ushort RecvCheck = 24, SendStart = 25, RecvUpdate = 26;
    public const int CheckLength = 64, UpdateLength = 320, ReturnLength = 32, ChunkMax = 256;
    public const uint RoleCab = 1, RoleLm = 2;
    /// <summary>ULG 24 +36 on every official LM offer in the 2026-11-24 pass-through; meaning unknown.</summary>
    public const uint OfferExtra = 0x781B;
    /// <summary>The same kind of header target as other captured ULG calls (24 from cab and from LM share this).</summary>
    public const ulong RecvCheckTarget = 0x006D6150;
    /// <summary>Target on the cab's ULG 26 upload. Unconfirmed for LM→cab sends; used until a watch capture exists.</summary>
    public const ulong RecvUpdateTarget = 0x006D6190;
    public const uint ChunkWaitMs = 62;

    /// <summary>ULG 24 flag 0, 64 B: the LM (role 2) has a replay of <paramref name="size"/> bytes with this CRC.</summary>
    public static byte[] BuildCheck(uint size, ulong crc, ulong tail = 0)
    {
        var p = new byte[CheckLength];
        BinaryPrimitives.WriteUInt32LittleEndian(p, CheckLength);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4), RecvCheck);
        BinaryPrimitives.WriteUInt64LittleEndian(p.AsSpan(16), RecvCheckTarget);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(24), RoleLm);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(28), 0); // terminal 0, as the official LM
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(32), size);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(36), OfferExtra);
        BinaryPrimitives.WriteUInt64LittleEndian(p.AsSpan(40), crc);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(48), 0);
        BinaryPrimitives.WriteUInt64LittleEndian(p.AsSpan(56), tail);
        return p;
    }

    /// <summary>One ULG 26 flag 0 chunk of the body (≤ 256 data bytes, 320 B message).</summary>
    public static byte[] BuildChunk(byte[] body, int offset, uint seq, ulong? target = null, ulong tail = 0)
    {
        ArgumentNullException.ThrowIfNull(body);
        if ((uint)offset > (uint)body.Length) throw new ArgumentOutOfRangeException(nameof(offset));
        var len = Math.Min(ChunkMax, body.Length - offset);
        var p = new byte[UpdateLength];
        BinaryPrimitives.WriteUInt32LittleEndian(p, UpdateLength);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4), RecvUpdate);
        BinaryPrimitives.WriteUInt64LittleEndian(p.AsSpan(16), target ?? RecvUpdateTarget);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(24), (uint)(offset + len >= body.Length ? 1 : 0));
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(28), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(32), RoleLm);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(36), seq);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(40), (uint)offset);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(44), (uint)body.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(48), (uint)len);
        if (len > 0) body.AsSpan(offset, len).CopyTo(p.AsSpan(52));
        BinaryPrimitives.WriteUInt64LittleEndian(p.AsSpan(312), tail);
        return p;
    }

    /// <summary>True when this looks like a cab asking for, or acknowledging, an LM send
    /// (ULG 25 flag 0, or ULG 26 flag 1). The cab→LM *upload* path stays in <see cref="ReplayReceiver"/>.</summary>
    public static bool IsPullMessage(byte kind, ReadOnlySpan<byte> payload)
    {
        if (kind != 2 || payload.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(payload) != (uint)payload.Length) return false;
        var id = BinaryPrimitives.ReadUInt16LittleEndian(payload[4..]);
        var flag = BinaryPrimitives.ReadUInt16LittleEndian(payload[6..]);
        return (flag == 0 && id == SendStart && payload.Length >= 48) || (flag == 1 && id == RecvUpdate && payload.Length >= ReturnLength);
    }

    /// <summary>Bytes-taken in a ULG 26 flag 1 return (0 = stop). Null if the return does not parse.</summary>
    public static uint? Taken(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 16) return null;
        if (BinaryPrimitives.ReadUInt16LittleEndian(payload[4..]) != RecvUpdate) return null;
        if (BinaryPrimitives.ReadUInt16LittleEndian(payload[6..]) != 1) return null;
        return BinaryPrimitives.ReadUInt32LittleEndian(payload[12..]);
    }
}

/// <summary>
/// One replay to offer to every cab that comes up. After <see cref="OfferAfterMs"/> it sends ULG 24
/// role 2. If a cab answers with ULG 25, it sends the body in 256-byte ULG 26 chunks, waiting for each
/// 26-return (inferred; not seen on a cab).
/// </summary>
public sealed class ReplayWatch
{
    public const int DefaultOfferAfterMs = 5000;
    public const int ChunkTimeoutMs = 10_000;

    private readonly Func<long> _nowMs;
    private readonly object _lock = new();
    private readonly Dictionary<string, Cab> _cabs = new();

    private sealed class Cab
    {
        public bool Offered;
        public long OfferDueMs;
        public uint Seq;
        public int Offset;
        public long NextChunkMs;
        public bool Sending;
        public bool Done;
    }

    public ReplayWatch(byte[] body, int offerAfterMs = DefaultOfferAfterMs, Func<long>? nowMs = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (body.Length <= Svd1.InnerHeaderLength) throw new ArgumentException("replay body is too small.", nameof(body));
        Body = body;
        Crc = Svd1.Crc64(body);
        OfferAfterMs = offerAfterMs < 0 ? 0 : offerAfterMs;
        _nowMs = nowMs ?? (() => Environment.TickCount64);
    }

    public byte[] Body { get; }
    public uint Size => (uint)Body.Length;
    public ulong Crc { get; }
    public int OfferAfterMs { get; }
    public Action<string> Info { get; init; } = _ => { };
    public Action<string> Warn { get; init; } = _ => { };

    public byte[] OfferPacket() => ReplayOffer.BuildCheck(Size, Crc);

    public void CabUp(string cab, long? nowMs = null)
    {
        lock (_lock)
        {
            _cabs[cab] = new Cab { OfferDueMs = (nowMs ?? _nowMs()) + OfferAfterMs };
        }
    }

    public void CabDown(string cab)
    {
        lock (_lock) _cabs.Remove(cab);
    }

    /// <summary>Due offers and delayed chunks. Call from the node's tick.</summary>
    public IReadOnlyList<(string Cab, LmOutbound Out)> Tick(long nowMs)
    {
        var list = new List<(string, LmOutbound)>();
        lock (_lock)
        {
            foreach (var (id, c) in _cabs)
            {
                if (!c.Offered && nowMs >= c.OfferDueMs && !c.Done)
                {
                    c.Offered = true;
                    list.Add((id, new LmOutbound(2, OfferPacket(), "ulg-call id=24 (replay offer, role 2)")));
                    Info($"offered watch replay ({Size} B) to a cab");
                }
                if (c.Sending && !c.Done && nowMs >= c.NextChunkMs && c.Offset < Body.Length)
                    list.Add((id, NextChunk(c)));
                if (c.Sending && !c.Done && c.Offset < Body.Length && nowMs - c.NextChunkMs > ChunkTimeoutMs)
                {
                    c.Sending = false;
                    Warn($"watch replay send to a cab stopped after {c.Offset} of {Size} bytes (no answer)");
                }
            }
        }
        return list;
    }

    public IReadOnlyList<LmOutbound> Handle(string cab, byte[] p)
    {
        if (!ReplayOffer.IsPullMessage(2, p)) return Array.Empty<LmOutbound>();
        var id = BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4));
        var flag = BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(6));
        lock (_lock)
        {
            if (!_cabs.TryGetValue(cab, out var c))
            {
                c = new Cab { Offered = true, OfferDueMs = _nowMs() };
                _cabs[cab] = c;
            }
            if (id == ReplayOffer.SendStart && flag == 0)
            {
                if (c.Done) return Array.Empty<LmOutbound>();
                c.Sending = true;
                c.Seq = 0;
                c.Offset = 0;
                c.NextChunkMs = _nowMs();
                Info("cab asked for the watch replay");
                return new[] { NextChunk(c) };
            }
            if (id == ReplayOffer.RecvUpdate && flag == 1)
            {
                if (!c.Sending || c.Done) return Array.Empty<LmOutbound>();
                var taken = ReplayOffer.Taken(p);
                if (taken is null or 0)
                {
                    c.Sending = false;
                    Warn("cab stopped the watch replay send");
                    return Array.Empty<LmOutbound>();
                }
                c.NextChunkMs = _nowMs() + ReplayOffer.ChunkWaitMs;
                // The next chunk is released by Tick after the wait, matching the cab's 62 ms hint.
                return Array.Empty<LmOutbound>();
            }
        }
        return Array.Empty<LmOutbound>();
    }

    private LmOutbound NextChunk(Cab c)
    {
        var pkt = ReplayOffer.BuildChunk(Body, c.Offset, c.Seq);
        var len = Math.Min(ReplayOffer.ChunkMax, Body.Length - c.Offset);
        c.Offset += len;
        c.Seq++;
        c.NextChunkMs = _nowMs() + ReplayOffer.ChunkWaitMs;
        if (c.Offset >= Body.Length)
        {
            c.Sending = false;
            c.Done = true;
            Info("watch replay sent");
        }
        return new LmOutbound(2, pkt, $"ulg-call id=26 (watch replay chunk {len} B{(c.Done ? ", last" : "")})");
    }
}
