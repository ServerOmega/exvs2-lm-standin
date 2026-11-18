using System.Buffers.Binary;
using System.Net;
using Exvs2LmStandin.Session;

namespace Exvs2LmStandin.Relay;

/// <summary>A reliable message from the cab, reassembled: c4 kind (0 control, 2 ULG, 4 clock) and payload.</summary>
public sealed record CabMessage(byte Kind, byte[] Payload, uint Sequence);

/// <summary>What one datagram from the cab meant for the link.</summary>
public sealed class LinkInput
{
    /// <summary>Send this right away (connect reply), or null.</summary>
    public byte[]? Reply { get; set; }
    /// <summary>The link just came up (first non-connect traffic after a connect).</summary>
    public bool Established { get; set; }
    /// <summary>The cab started a new session over an established one (reboot / reconnect).</summary>
    public bool Reset { get; set; }
    /// <summary>New reliable messages, in sequence order, each delivered once.</summary>
    public List<CabMessage> Messages { get; } = new();
}

/// <summary>
/// The LM side of one cab's session link, without any LM application logic: connect/accept,
/// cumulative acks, 60 Hz ping/pong, reliable sends with resend, c0 fragmentation and
/// reassembly, and duplicate suppression. Same wire behaviour as the stand-in's host loop
/// (see PROTOCOL.md §2a, §3). Pure logic: the caller owns sockets and time, so it is testable.
/// <para>The relay runs this on the player's LAN, so the latency-critical link traffic never
/// crosses the internet; only whole application messages do.</para>
/// </summary>
public sealed class CabLink
{
    private sealed class Pending
    {
        public required uint Seq { get; init; }
        public required List<byte[]> Parts { get; init; }
        public long LastSentMs { get; set; }
    }

    private readonly List<Pending> _unacked = new();
    private readonly SortedDictionary<uint, CabMessage> _outOfOrder = new();
    private readonly Dictionary<uint, (byte Kind, byte[][] Parts, int Have, int Total)> _fragments = new();
    private uint _outSeq;
    private uint _counter;

    public IPEndPoint Peer { get; }
    public byte Channel { get; private set; } = 1;
    /// <summary>Accept record tail: 1 for an LM (real-LM capture); 2 is what a p2p peer sends.</summary>
    public uint AcceptTail { get; init; } = 1;
    public int ResendMs { get; init; } = 250;
    public bool IsEstablished { get; private set; }
    public uint HighestContiguous { get; private set; }
    public uint? LastPeerPing { get; private set; }
    public long LastActivityMs { get; private set; }
    public int ConnectRequests { get; private set; }
    public int UnackedCount => _unacked.Count;
    public long TicksSent { get; private set; }

    public CabLink(IPEndPoint peer) => Peer = peer;

    public LinkInput OnDatagram(ReadOnlySpan<byte> data, long nowMs)
    {
        var input = new LinkInput();
        LastActivityMs = nowMs;
        List<SessionRecord> records;
        try { records = SessionFraming.Decode(data); }
        catch { return input; }

        var connect = false;
        var other = false;
        foreach (var rec in records)
        {
            switch (rec.Kind)
            {
                case SessionRecordKind.Connect:
                    connect = true;
                    Channel = rec.Channel;
                    break;
                case SessionRecordKind.Ack:
                    other = true;
                    _unacked.RemoveAll(m => m.Seq <= rec.Sequence);
                    break;
                case SessionRecordKind.Ping:
                    other = true;
                    if (rec.Raw.Length >= SessionFraming.PingLength && rec.Raw[16] != 0)
                        LastPeerPing = BinaryPrimitives.ReadUInt32LittleEndian(rec.Raw.AsSpan(8, 4));
                    break;
                default:
                    if (rec.Raw.Length >= SessionFraming.MessageHeaderLength && rec.Raw[0] == SessionFraming.MessageTag)
                    {
                        other = true;
                        Accept(new CabMessage(rec.Raw[9], rec.Payload, rec.Sequence), input);
                    }
                    else if (rec.Subtype == SessionFraming.FragmentTag && rec.Raw.Length >= SessionFraming.FragmentHeaderLength)
                    {
                        other = true;
                        OnFragment(rec, input);
                    }
                    break;
            }
        }

        if (connect && !other)
        {
            ConnectRequests++;
            if (IsEstablished)
            {
                ResetSession();
                input.Reset = true;
            }

            _counter = 1;
            input.Reply = LinkFrames.EncodeConnectReply(Channel, Peer.Address, (ushort)Peer.Port, AcceptTail);
            return input;
        }

        if (other && !IsEstablished)
        {
            IsEstablished = true;
            input.Established = true;
        }

        return input;
    }

    private void OnFragment(SessionRecord rec, LinkInput input)
    {
        var raw = rec.Raw;
        var seq = rec.Sequence;
        var kind = raw[9];
        var idx = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(12));
        var count = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(16));
        var total = (int)BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(20));
        if (count <= 0 || count > 256 || idx < 0 || idx >= count || total < 0 || total > 1 << 20) return;
        if (seq <= HighestContiguous || _outOfOrder.ContainsKey(seq)) return; // already delivered
        if (!_fragments.TryGetValue(seq, out var f)) f = (kind, new byte[count][], 0, total);
        if (f.Parts.Length != count) return;
        if (f.Parts[idx] is null) { f.Parts[idx] = rec.Payload; f.Have++; }
        _fragments[seq] = f;
        if (f.Have < count) return;
        _fragments.Remove(seq);
        var all = f.Parts.SelectMany(p => p).ToArray();
        if (all.Length != f.Total) return;
        Accept(new CabMessage(f.Kind, all, seq), input);
    }

    /// <summary>Deliver each sequence once and in order; the cumulative ack only covers contiguous seqs.</summary>
    private void Accept(CabMessage m, LinkInput input)
    {
        if (m.Sequence <= HighestContiguous || _outOfOrder.ContainsKey(m.Sequence)) return;
        _outOfOrder[m.Sequence] = m;
        while (_outOfOrder.TryGetValue(HighestContiguous + 1, out var next))
        {
            _outOfOrder.Remove(HighestContiguous + 1);
            HighestContiguous++;
            input.Messages.Add(next);
        }
    }

    /// <summary>Queue a reliable message to the cab; returns the datagrams to send now.</summary>
    public List<byte[]> Enqueue(byte kind, byte[] payload, long nowMs)
    {
        var seq = ++_outSeq;
        var parts = SessionFraming.EncodeReliable(seq, Channel, payload, kind);
        _unacked.Add(new Pending { Seq = seq, Parts = parts, LastSentMs = nowMs });
        return parts;
    }

    /// <summary>One 60 Hz frame: due resends (small ones packed in front), ack, ping and pong.</summary>
    public List<byte[]> Tick(long nowMs)
    {
        var out1 = new List<byte[]>();
        var packed = new List<byte[]>();
        foreach (var m in _unacked)
        {
            if (nowMs - m.LastSentMs < ResendMs) continue;
            m.LastSentMs = nowMs;
            foreach (var p in m.Parts)
                if (p.Length > 200) out1.Add(p); else packed.Add(p);
        }

        packed.Add(LinkFrames.EncodeTick(HighestContiguous, _counter++, LastPeerPing, Channel));
        out1.Add(LinkFrames.Concat(packed.ToArray()));
        TicksSent++;
        return out1;
    }

    private void ResetSession()
    {
        IsEstablished = false;
        _unacked.Clear();
        _outOfOrder.Clear();
        _fragments.Clear();
        _outSeq = 0;
        HighestContiguous = 0;
        LastPeerPing = null;
        TicksSent = 0;
    }
}
