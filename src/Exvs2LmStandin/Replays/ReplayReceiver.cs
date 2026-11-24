using System.Buffers.Binary;
using Exvs2LmStandin.Lm;

namespace Exvs2LmStandin.Replays;

/// <summary>A replay a cab finished sending (the svd1 body, already checked against the cab's size and CRC-64).</summary>
public sealed record ReplayUpload(string Cab, uint Terminal, byte[] Body);

/// <summary>
/// The LM side of replay saving (ULG 24/25/26). After each match the cab offers its replay to the LM and the LM
/// pulls it in, the same way the real LM does it:
/// <code>
/// cab → LM  ULG 24 ReplayRecvCheck (64 B)   +24 u32 sender role (1 = cab) | +28 u32 terminal | +32 u32 size | +40 u64 CRC-64
/// LM  → cab ULG 24 flag 1 (32 B)            empty return
/// LM  → cab ULG 25 ReplaySendStart (48 B)   "send it to me": +24 u32 LM index 0 | +28 u32 role 2 (LM)
/// cab → LM  ULG 26 ReplayRecvUpdate (320 B) +24 u32 last | +28 terminal | +32 role | +36 seq | +40 offset | +44 total
///                                          | +48 u32 length (≤ 256) | +52 data
/// LM  → cab ULG 26 flag 1 (32 B)            +12 u32 bytes taken (0 = stop) | +16 u32 wait before the next chunk (62 ms)
/// </code>
/// The cab gives up if no ULG 25 comes within ~5 s, or a chunk isn't answered within ~10 s; a 0 in the answer stops it.
/// Returns end with the request's last 12 bytes (u32 + u64 the cab uses to match the answer), like every LM return.
/// Calls and returns are framed like the other LM messages: [u32 size][u16 id][u16 flag][u32][u32][u64 target][body].
/// </summary>
public sealed class ReplayReceiver
{
    public const ushort RecvCheck = 24, SendStart = 25, RecvUpdate = 26;
    public const int CheckLength = 64, StartLength = 48, UpdateLength = 320, ReturnLength = 32, ChunkMax = 256;
    /// <summary>Wait the real LM asks for between chunks.</summary>
    public const uint ChunkWaitMs = 62;
    /// <summary>The game's ULG 25 target, as in the real LM's message (same kind of constant as the captured 4/5/6 messages).</summary>
    public const ulong SendStartTarget = 0x006D62A0;
    public const uint RoleCab = 1, RoleLm = 2;

    private sealed class Transfer
    {
        public required uint Terminal { get; init; }
        public required uint Size { get; init; }
        public required ulong Crc { get; init; }
        public required long StartedMs { get; init; }
        public long LastMs { get; set; }
        public MemoryStream Data { get; } = new();
        public uint NextSeq { get; set; }
        public bool SeqKnown { get; set; }
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Transfer> _byCab = new(StringComparer.Ordinal);
    private readonly Func<long> _nowMs;

    /// <summary>Largest replay accepted (real ones are 3-6 KB).</summary>
    public int MaxReplayBytes { get; init; } = 4 << 20;
    /// <summary>A transfer with no chunk for this long is dropped.</summary>
    public int TransferTimeoutMs { get; init; } = 30_000;
    /// <summary>A finished, checked replay. Called outside the receiver's lock; may be slow (file I/O on the caller's thread
    /// is avoided by the relay, which queues it).</summary>
    public Action<ReplayUpload>? Completed { get; init; }
    public Action<string> Info { get; init; } = _ => { };
    public Action<string> Warn { get; init; } = _ => { };

    public ReplayReceiver(Func<long>? nowMs = null) => _nowMs = nowMs ?? (() => Environment.TickCount64);

    /// <summary>True for the replay messages this class answers (ULG 24 and 26 calls, and the cab's return for our 25).</summary>
    public static bool IsReplayMessage(byte kind, ReadOnlySpan<byte> payload)
    {
        if (kind != 2 || payload.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(payload) != (uint)payload.Length) return false;
        var id = BinaryPrimitives.ReadUInt16LittleEndian(payload[4..]);
        var flag = BinaryPrimitives.ReadUInt16LittleEndian(payload[6..]);
        return (flag == 0 && id is RecvCheck or RecvUpdate) || (flag == 1 && id == SendStart);
    }

    /// <summary>Answers one replay message from <paramref name="cab"/> (any stable per-cab key). Empty when there is
    /// nothing to send (the cab's return for our 25, or a message that doesn't parse).</summary>
    public IReadOnlyList<LmOutbound> Handle(string cab, byte[] p)
    {
        if (!IsReplayMessage(2, p)) return Array.Empty<LmOutbound>();
        var id = BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4));
        var flag = BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(6));
        if (flag == 1) return Array.Empty<LmOutbound>(); // cab's empty return for our ULG 25
        return id == RecvCheck ? OnCheck(cab, p) : OnUpdate(cab, p);
    }

    /// <summary>Drops transfers that went quiet (call now and then).</summary>
    public void Sweep()
    {
        lock (_lock)
            foreach (var (k, t) in _byCab.Where(x => _nowMs() - x.Value.LastMs > TransferTimeoutMs).ToList())
            {
                _byCab.Remove(k);
                Warn($"replay from terminal {t.Terminal} stopped after {t.Data.Length} of {t.Size} bytes; dropped");
            }
    }

    public int Pending { get { lock (_lock) return _byCab.Count; } }

    private IReadOnlyList<LmOutbound> OnCheck(string cab, byte[] p)
    {
        if (p.Length != CheckLength) return Array.Empty<LmOutbound>();
        var role = R32(p, 24);
        var terminal = R32(p, 28);
        var size = R32(p, 32);
        var crc = BinaryPrimitives.ReadUInt64LittleEndian(p.AsSpan(40));
        var ret = Return(RecvCheck, p, 48, 0, 0);
        if (role != RoleCab || size <= Svd1.InnerHeaderLength || size > MaxReplayBytes)
        {
            Warn($"replay offer from terminal {terminal} refused (role {role}, {size} bytes)");
            return new[] { new LmOutbound(2, ret, "ulg-reply id=24 flag=1 (replay refused)") };
        }

        var now = _nowMs();
        lock (_lock) _byCab[cab] = new Transfer { Terminal = terminal, Size = size, Crc = crc, StartedMs = now, LastMs = now };
        Info($"replay offered by terminal {terminal} ({size} bytes); asking for it");
        return new[]
        {
            new LmOutbound(2, ret, "ulg-reply id=24 flag=1 (replay check)"),
            new LmOutbound(2, StartCall(), "ulg-call id=25 (replay send start)"),
        };
    }

    private IReadOnlyList<LmOutbound> OnUpdate(string cab, byte[] p)
    {
        if (p.Length != UpdateLength) return Array.Empty<LmOutbound>();
        var last = R32(p, 24) != 0;
        var terminal = R32(p, 28);
        var role = R32(p, 32);
        var seq = R32(p, 36);
        var offset = R32(p, 40);
        var total = R32(p, 44);
        var len = R32(p, 48);
        uint taken = 0;
        ReplayUpload? done = null;
        string? problem = null;
        lock (_lock)
        {
            if (!_byCab.TryGetValue(cab, out var t)) problem = "no replay offer before this chunk";
            else if (role != RoleCab || terminal != t.Terminal || total != t.Size) problem = "chunk doesn't match the offer";
            else if (len > ChunkMax || len == 0 && !last) problem = "chunk length is wrong";
            else if (offset != t.Data.Length || offset + len > t.Size) problem = $"chunk at {offset} but {t.Data.Length} received";
            else if (t.SeqKnown && seq != t.NextSeq) problem = "chunk out of order";
            if (problem is null)
            {
                t!.Data.Write(p, 52, (int)len);
                t.LastMs = _nowMs();
                t.NextSeq = seq + 1; t.SeqKnown = true;
                taken = len;
                if (last || t.Data.Length == t.Size)
                {
                    _byCab.Remove(cab);
                    var body = t.Data.ToArray();
                    if (body.Length != t.Size) problem = $"replay ended at {body.Length} of {t.Size} bytes";
                    else if (Svd1.Crc64(body) != t.Crc) problem = "replay CRC-64 doesn't match the offer";
                    else done = new ReplayUpload(cab, t.Terminal, body);
                    if (problem is not null) { Warn($"replay from terminal {terminal} dropped: {problem}"); problem = null; } // answered normally, like the real LM
                }
            }
            else _byCab.Remove(cab);
        }
        if (problem is not null) Warn($"replay chunk from terminal {terminal} refused: {problem}");
        var ret = Return(RecvUpdate, p, 308, taken, taken == 0 ? 0 : ChunkWaitMs);
        if (done is not null)
        {
            Info($"replay from terminal {terminal} received ({done.Body.Length} bytes)");
            try { Completed?.Invoke(done); } catch (Exception ex) { Warn("replay save failed: " + ex.Message); }
        }
        return new[] { new LmOutbound(2, ret, $"ulg-reply id=26 flag=1 (replay chunk {taken} B{(last ? ", last" : "")})") };
    }

    /// <summary>A return: [0x20][id][1][u32 req+8][u32 a][u32 b][u32 req@echoAt][u64 req tail].</summary>
    public static byte[] Return(ushort id, byte[] req, int echoAt, uint a, uint b)
    {
        var r = new byte[ReturnLength];
        BinaryPrimitives.WriteUInt32LittleEndian(r, ReturnLength);
        BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(4), id);
        BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(6), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(8), R32(req, 8));
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(12), a);
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(16), b);
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(20), R32(req, echoAt));
        if (req.Length >= 8) req.AsSpan(req.Length - 8).CopyTo(r.AsSpan(24));
        return r;
    }

    /// <summary>ULG 25 to the cab that offered: the LM (role 2, index 0) is ready to receive.</summary>
    public static byte[] StartCall()
    {
        var r = new byte[StartLength];
        BinaryPrimitives.WriteUInt32LittleEndian(r, StartLength);
        BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(4), SendStart);
        BinaryPrimitives.WriteUInt64LittleEndian(r.AsSpan(16), SendStartTarget);
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(24), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(28), RoleLm);
        return r;
    }

    private static uint R32(byte[] b, int off) => b.Length >= off + 4 ? BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(off)) : 0;
}
