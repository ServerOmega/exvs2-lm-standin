using System.Buffers.Binary;
using System.Net;

namespace Exvs2LmStandin.Session;

/// <summary>
/// Connection setup and 60 Hz link frames, copied from a full p2p connection setup between
/// two cabs in our own capture (2026-11-15). The LM link is assumed to work the same way on
/// channel 1 (the cab sends <c>c1 02</c> on channel 1 to the LM's :48000 after discovery).
/// <list type="number">
/// <item>Initiator repeats <c>c1 02 | ch</c> (connect request) every frame.</item>
/// <item>Responder answers once per request: ack(ch, 0) + accept(<c>c1 03</c>, the initiator's
/// IP and source port as seen) + ping(counter 0).</item>
/// <item>Then each side sends ~60 frames/s: ack(ch, highest reliable seq received) +
/// ping(own counter, flag 1) + pong(peer's last counter, flag 0). Reliable <c>c4</c>
/// messages are prepended to the same datagram when there are any.</item>
/// </list>
/// EXPERIMENTAL for the LM link: the accept's last u32 was 2 in the only capture, where the
/// channel was also 2, so it is either the channel or an address family. The host can try both.
/// </summary>
public static class LinkFrames
{
    public const int PingRecordLength = SessionFraming.PingLength;
    public const byte PingSubtype = SessionFraming.PingSubtype;
    public const byte HelloSubtype = SessionFraming.ConnectSubtype;

    public static byte[] EncodePing(uint counter, byte channel = 1, bool isPong = false)
    {
        var data = new byte[PingRecordLength];
        data[0] = SessionFraming.ControlTag;
        data[1] = PingSubtype;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), channel);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8, 4), counter);
        if (!isPong)
        {
            data[16] = 1;
        }

        return data;
    }

    public static byte[] EncodeConnect(byte channel = 1)
    {
        var data = new byte[SessionFraming.ConnectLength];
        data[0] = SessionFraming.ControlTag;
        data[1] = SessionFraming.ConnectSubtype;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), channel);
        return data;
    }

    public static byte[] EncodeAccept(byte channel, IPAddress peer, ushort peerPort, uint tail)
    {
        var data = new byte[SessionFraming.AcceptLength];
        data[0] = SessionFraming.ControlTag;
        data[1] = SessionFraming.AcceptSubtype;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), channel);
        peer.GetAddressBytes().CopyTo(data, 12);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(28, 2), peerPort);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(32, 4), tail);
        return data;
    }

    /// <summary>Responder's answer to a connect request: ack(0) + accept + ping(0).</summary>
    public static byte[] EncodeConnectReply(byte channel, IPAddress peer, ushort peerPort, uint tail)
    {
        return Concat(SessionFraming.EncodeAck(0, channel), EncodeAccept(channel, peer, peerPort, tail), EncodePing(0, channel));
    }

    /// <summary>One 60 Hz tick: ack + our ping (+ pong of the peer's counter when known).</summary>
    public static byte[] EncodeTick(uint ackSequence, uint counter, uint? pongCounter, byte channel = 1)
    {
        var ack = SessionFraming.EncodeAck(ackSequence, channel);
        var ping = EncodePing(counter, channel);
        return pongCounter.HasValue ? Concat(ack, ping, EncodePing(pongCounter.Value, channel, isPong: true)) : Concat(ack, ping);
    }

    public static byte[] Concat(params byte[][] parts)
    {
        var data = new byte[parts.Sum(p => p.Length)];
        var o = 0;
        foreach (var p in parts) { p.CopyTo(data, o); o += p.Length; }
        return data;
    }

    /// <summary>The peer's ping counters (c1 05 with flag byte != 0).</summary>
    public static IEnumerable<uint> PeerPingCounters(IEnumerable<SessionRecord> records)
    {
        foreach (var r in records)
        {
            if (r.Kind == SessionRecordKind.Ping && r.Raw.Length >= PingRecordLength && r.Raw[16] != 0)
            {
                yield return BinaryPrimitives.ReadUInt32LittleEndian(r.Raw.AsSpan(8, 4));
            }
        }
    }

    public static bool IsHello(ReadOnlySpan<byte> datagram) =>
        datagram.Length >= 2 && datagram[0] == SessionFraming.ControlTag && datagram[1] == HelloSubtype;
}
