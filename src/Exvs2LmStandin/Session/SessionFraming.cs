using System.Buffers.Binary;

namespace Exvs2LmStandin.Session;

/// <summary>
/// Encode/decode the session records seen on the LM/cab session ports (48000-48015).
/// Layout verified against our own captures (2026-11-13..15), including a full p2p
/// connection setup between two cabs:
/// <code>
/// c4 rr rr rr | seq u32 | ch u8 kind u8 00 00 | len u32 | ch u32 | payload[len]   (20 + len)
/// c1 01 00 00 | ch u32 | ackSeq u32                                                 (12)
/// c1 02 00 00 | ch u32                                    connect request          (8)
/// c1 03 00 00 | ch u32 | 0 u32 | peer ipv4 | 12 x 00 | peer port u16 | 00 00 | tail u32  (36)
/// c1 05 00 00 | ch u32 | counter u32 | 0 u32 | flag u8 (1 ping, 0 pong) | 7 bytes echoed (24)
/// ff xx xx xx | 4 bytes                                   p2p-only, ignored        (8)
/// </code>
/// Bytes 1-3 of a c4 record vary per sender (zero is also seen); we send zeros.
/// </summary>
public static class SessionFraming
{
    public const byte MessageTag = 0xC4;
    public const byte ControlTag = 0xC1;
    public const byte MessageKind = 0x02;
    public const byte AckSubtype = 0x01;
    public const byte ConnectSubtype = 0x02;
    public const byte AcceptSubtype = 0x03;
    public const byte PingSubtype = 0x05;
    public const int MessageHeaderLength = 20;
    public const int AckLength = 12;
    public const int ConnectLength = 8;
    public const int AcceptLength = 36;
    public const int PingLength = 24;

    public static List<SessionRecord> Decode(ReadOnlySpan<byte> datagram)
    {
        var records = new List<SessionRecord>();
        var i = 0;
        while (i < datagram.Length)
        {
            var rest = datagram.Slice(i);
            var tag = rest[0];
            var sub = rest.Length > 1 ? rest[1] : (byte)0;

            if (tag == MessageTag)
            {
                if (rest.Length < MessageHeaderLength) { records.Add(Remainder(rest)); break; }
                var seq = BinaryPrimitives.ReadUInt32LittleEndian(rest.Slice(4, 4));
                var channel = rest[8];
                var kind = rest[9];
                var len = BinaryPrimitives.ReadInt32LittleEndian(rest.Slice(12, 4));
                if (len < 0 || MessageHeaderLength + len > rest.Length) { records.Add(Remainder(rest)); break; }
                records.Add(new SessionRecord
                {
                    Kind = kind == MessageKind ? SessionRecordKind.Message : SessionRecordKind.Other,
                    Sequence = seq,
                    Channel = channel,
                    Subtype = kind,
                    Payload = rest.Slice(MessageHeaderLength, len).ToArray(),
                    Raw = rest.Slice(0, MessageHeaderLength + len).ToArray()
                });
                i += MessageHeaderLength + len;
                continue;
            }

            if (tag == ControlTag)
            {
                var (kindOf, length) = sub switch
                {
                    AckSubtype => (SessionRecordKind.Ack, AckLength),
                    ConnectSubtype => (SessionRecordKind.Connect, ConnectLength),
                    AcceptSubtype => (SessionRecordKind.Accept, AcceptLength),
                    PingSubtype => (SessionRecordKind.Ping, PingLength),
                    _ => (SessionRecordKind.Other, 0)
                };
                if (length == 0 || rest.Length < length) { records.Add(Remainder(rest)); break; }
                var channel = BinaryPrimitives.ReadUInt32LittleEndian(rest.Slice(4, 4));
                var seq = length >= 12 ? BinaryPrimitives.ReadUInt32LittleEndian(rest.Slice(8, 4)) : 0u;
                records.Add(new SessionRecord
                {
                    Kind = kindOf,
                    Sequence = seq,
                    Channel = (byte)channel,
                    Subtype = sub,
                    Raw = rest.Slice(0, length).ToArray()
                });
                i += length;
                continue;
            }

            if (tag == FragmentTag && rest.Length >= FragmentHeaderLength)
            {
                var flen = BinaryPrimitives.ReadInt32LittleEndian(rest.Slice(24, 4));
                if (flen < 0 || FragmentHeaderLength + flen > rest.Length) { records.Add(Remainder(rest)); break; }
                records.Add(new SessionRecord
                {
                    Kind = SessionRecordKind.Other,
                    Sequence = BinaryPrimitives.ReadUInt32LittleEndian(rest.Slice(4, 4)),
                    Channel = rest[8],
                    Subtype = 0xC0,
                    Payload = rest.Slice(FragmentHeaderLength, flen).ToArray(),
                    Raw = rest.Slice(0, FragmentHeaderLength + flen).ToArray()
                });
                i += FragmentHeaderLength + flen;
                continue;
            }

            if (tag == 0xFF && rest.Length >= 8)
            {
                records.Add(new SessionRecord { Kind = SessionRecordKind.Other, Subtype = 0xFF, Raw = rest.Slice(0, 8).ToArray() });
                i += 8;
                continue;
            }

            records.Add(Remainder(rest));
            break;
        }

        return records;
    }

    public static byte[] EncodeMessage(uint sequence, byte channel, ReadOnlySpan<byte> payload, byte kind = MessageKind)
    {
        var data = new byte[MessageHeaderLength + payload.Length];
        data[0] = MessageTag;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), sequence);
        data[8] = channel;
        data[9] = kind;
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(12, 4), payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16, 4), channel);
        payload.CopyTo(data.AsSpan(MessageHeaderLength));
        return data;
    }

    public const byte FragmentTag = 0xC0;
    public const int FragmentHeaderLength = 36;
    public const int FragmentSize = 512;

    /// <summary>
    /// Large reliable messages (real LM: anything over 512 B) go out as c0 fragments, one per datagram, all with the same seq:
    /// <c>c0 00 00 00 | seq | ch kind 00 00 | idx u32 | count u32 | total u32 | fragLen u32 | 0 u32 | ch u32 | data</c>.
    /// </summary>
    public static List<byte[]> EncodeFragments(uint sequence, byte channel, ReadOnlySpan<byte> payload, byte kind = MessageKind, int fragmentSize = FragmentSize)
    {
        var parts = new List<byte[]>();
        var count = (payload.Length + fragmentSize - 1) / fragmentSize;
        for (var idx = 0; idx < count; idx++)
        {
            var off = idx * fragmentSize;
            var len = Math.Min(fragmentSize, payload.Length - off);
            var d = new byte[FragmentHeaderLength + len];
            d[0] = FragmentTag;
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(4), sequence);
            d[8] = channel; d[9] = kind;
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(12), (uint)idx);
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(16), (uint)count);
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(20), (uint)payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(24), (uint)len);
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(32), channel);
            payload.Slice(off, len).CopyTo(d.AsSpan(FragmentHeaderLength));
            parts.Add(d);
        }

        return parts;
    }

    /// <summary>One c4 record when it fits, else c0 fragments.</summary>
    public static List<byte[]> EncodeReliable(uint sequence, byte channel, ReadOnlySpan<byte> payload, byte kind)
        => payload.Length > FragmentSize ? EncodeFragments(sequence, channel, payload, kind) : new List<byte[]> { EncodeMessage(sequence, channel, payload, kind) };

    public static byte[] EncodeAck(uint sequence, byte channel)
    {
        var data = new byte[AckLength];
        data[0] = ControlTag;
        data[1] = AckSubtype;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), channel);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8, 4), sequence);
        return data;
    }

    private static SessionRecord Remainder(ReadOnlySpan<byte> tail) => new()
    {
        Kind = SessionRecordKind.Other,
        Raw = tail.ToArray()
    };
}
