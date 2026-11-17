using Exvs2LmStandin.Session;

namespace Exvs2LmStandin.Tests;

public class FramingTests
{
    [Fact]
    public void Message_RoundTrip()
    {
        var payload = new byte[] { 0x08, 0x00, 0x00, 0x00, 0xAA, 0xBB };
        var encoded = SessionFraming.EncodeMessage(34, 1, payload);
        var records = SessionFraming.Decode(encoded);
        var msg = Assert.Single(records);
        Assert.Equal(SessionRecordKind.Message, msg.Kind);
        Assert.Equal(34u, msg.Sequence);
        Assert.Equal((byte)1, msg.Channel);
        Assert.Equal(payload, msg.Payload);
    }

    [Fact]
    public void Ack_RoundTrip()
    {
        var encoded = SessionFraming.EncodeAck(12, 1);
        var records = SessionFraming.Decode(encoded);
        var ack = Assert.Single(records);
        Assert.Equal(SessionRecordKind.Ack, ack.Kind);
        Assert.Equal(12u, ack.Sequence);
        Assert.Equal((byte)1, ack.Channel);
    }

    [Fact]
    public void Decode_TwoRecordsInOneDatagram()
    {
        var a = SessionFraming.EncodeAck(1, 1);
        var b = SessionFraming.EncodeMessage(2, 1, new byte[] { 0x16, 0x00, 0x00, 0x00 });
        var joined = a.Concat(b).ToArray();
        var records = SessionFraming.Decode(joined);
        Assert.Equal(2, records.Count);
        Assert.Equal(SessionRecordKind.Ack, records[0].Kind);
        Assert.Equal(SessionRecordKind.Message, records[1].Kind);
        Assert.Equal((ushort)0x16, records[1].Payload[0]);
    }

    [Fact]
    public void Decode_EmptyBuffer()
    {
        Assert.Empty(SessionFraming.Decode(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void Decode_TruncatedMessageIsOther()
    {
        var records = SessionFraming.Decode(new byte[] { 0xC4, 0x00, 0x00 });
        var rec = Assert.Single(records);
        Assert.Equal(SessionRecordKind.Other, rec.Kind);
    }
}
