using Exvs2LmStandin.Session;

namespace Exvs2LmStandin.Tests;

public class ControlMessagesTests
{
    // p2p capture 2026-11-15 (channel 2, connParam 0x190); pointer-like fields zeroed,
    // sender-id fields replaced with 0x11223344.
    private const string P2pHelloRequest = "300000000200000000000000000200009037200000000000000000004433221190010000020000000000000000000000";
    private const string P2pHelloReply = "28000000020001000000000000000000900100000200000002000000000000000000000000000000";
    private const string P2pType13Reply = "200000000d00010000000000900100000200000000000000" + "0000000000000000";
    private const string LmType3Reply = "2000000003000100000000000000000001000000000000000000000000000000";

    [Fact]
    public void HelloReply_MatchesP2pCaptureFields()
    {
        Assert.True(ControlMessages.TryParse(Convert.FromHexString(P2pHelloRequest), out var req));
        Assert.Equal((ushort)2, req.Type);
        var reply = ControlMessages.ReplyTo(req, 0, 2);
        Assert.Equal(Convert.FromHexString(P2pHelloReply), reply);
    }

    [Fact]
    public void GenericReply_MatchesType13AndLmType3()
    {
        Assert.Equal(Convert.FromHexString(P2pType13Reply), ControlMessages.GenericReply(13, 0x190, 2));
        Assert.Equal(Convert.FromHexString(LmType3Reply), ControlMessages.GenericReply(3, 0, 1));
    }

    [Fact]
    public void HelloReply_ForLmChannel1()
    {
        // Today's cab hello on the LM link: connParam 0, channel 1.
        var req = new byte[48];
        req[0] = 0x30; req[4] = 2; req[36] = 1;
        Assert.True(ControlMessages.TryParse(req, out var c));
        var reply = ControlMessages.ReplyTo(c, 0, 1)!;
        Assert.Equal(40, reply.Length);
        Assert.Equal("280000000200010000000000000000000000000001000000010000000000000000000000" + "00000000", Convert.ToHexString(reply).ToLowerInvariant());
    }

    [Fact]
    public void Replies_AreNotAnswered()
    {
        Assert.True(ControlMessages.TryParse(Convert.FromHexString(P2pHelloReply), out var c));
        Assert.Null(ControlMessages.ReplyTo(c, 0, 2));
    }
}
