using System.Net;
using Exvs2LmStandin.Session;
using Exvs2LmStandin.Ulg;

namespace Exvs2LmStandin.Tests;

public class HandshakeTests
{
    // Responder's answer to a c1 02 connect request, from our own p2p capture (2026-11-15):
    // ack(ch2, 0) + accept(peer 192.168.1.73:48015, tail 2) + ping(0).
    private const string RealAccept72 = "c10100000200000000000000c10300000200000000000000c0a801490000000000000000000000008fbb000002000000c10500000200000000000000000000000100000000000000";

    [Fact]
    public void ConnectReply_MatchesRealCapture()
    {
        var reply = LinkFrames.EncodeConnectReply(2, IPAddress.Parse("192.168.1.73"), 48015, 2);
        Assert.Equal(Convert.FromHexString(RealAccept72), reply);
    }

    [Fact]
    public void Decode_RealAcceptFrame()
    {
        var records = SessionFraming.Decode(Convert.FromHexString(RealAccept72));
        Assert.Equal(new[] { SessionRecordKind.Ack, SessionRecordKind.Accept, SessionRecordKind.Ping }, records.Select(r => r.Kind));
        Assert.All(records, r => Assert.Equal((byte)2, r.Channel));
    }

    [Fact]
    public void Decode_ConnectRequest()
    {
        var rec = Assert.Single(SessionFraming.Decode(Convert.FromHexString("c102000001000000")));
        Assert.Equal(SessionRecordKind.Connect, rec.Kind);
        Assert.Equal((byte)1, rec.Channel);
        Assert.Equal(Convert.FromHexString("c102000001000000"), LinkFrames.EncodeConnect(1));
    }

    [Fact]
    public void Decode_C4HeaderIs20BytesPlusLength()
    {
        // Structure of a real cab->LM frame (body zeroed): c4 seq=0x0f ch=1 kind=2 len=0x38,
        // payload starts with its own size and ULG id 8, followed by a ping record.
        var payload = new byte[0x38];
        BitConverter.GetBytes(0x38u).CopyTo(payload, 0);
        payload[4] = 8;
        var frame = LinkFrames.Concat(SessionFraming.EncodeMessage(0x0f, 1, payload), LinkFrames.EncodePing(0x494, 1));
        Assert.Equal("C40000000F0000000102000038000000010000003800000008000000", Convert.ToHexString(frame, 0, 28));
        var records = SessionFraming.Decode(frame);
        Assert.Equal(new[] { SessionRecordKind.Message, SessionRecordKind.Ping }, records.Select(r => r.Kind));
        Assert.True(UlgEnvelope.TryUnwrap(records[0].Payload, out var ulg));
        Assert.Equal((ushort)8, ulg.Id);
    }

    [Fact]
    public void Envelope_RoundTrip()
    {
        var msg = new UlgMessage { Id = 4, Flag = 0, Body = new byte[52] };
        var wrapped = UlgEnvelope.Wrap(msg);
        Assert.Equal(60, wrapped.Length);
        Assert.True(UlgEnvelope.TryUnwrap(wrapped, out var back));
        Assert.Equal((ushort)4, back.Id);
        Assert.Equal(52, back.Body.Length);
    }
}
