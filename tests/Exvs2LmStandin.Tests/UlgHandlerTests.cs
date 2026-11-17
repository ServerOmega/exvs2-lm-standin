using Exvs2LmStandin.Ulg;

namespace Exvs2LmStandin.Tests;

public class UlgHandlerTests
{
    private readonly MinimalUlgHandler _handler = new(new TestModeSettings { BattleMode = 0, TotalConnectionNum = 1 });

    [Theory]
    [InlineData(UlgIds.Keepalive, UlgIds.KeepaliveReply, 0, 56)]
    [InlineData(UlgIds.BootInfoRequest, UlgIds.BootInfoReply, 0, 240)]
    [InlineData(UlgIds.ReportSoftwareVersion, UlgIds.ReportSoftwareVersion, 1, 88)]
    [InlineData(UlgIds.EntryCard, UlgIds.EntryCardReply, 0, 80)]
    [InlineData(UlgIds.EntryPrepare, UlgIds.EntryPrepareReply, 0, 160)]
    public void Replies_MatchObservedLengths(ushort requestId, ushort replyId, ushort flag, int totalLen)
    {
        var incoming = new UlgMessage { Id = requestId, Flag = 0, Body = new byte[Math.Max(0, totalLen - 4)] };
        var reply = _handler.TryReply(incoming);
        Assert.NotNull(reply);
        Assert.Equal(replyId, reply!.Id);
        Assert.Equal(flag, reply.Flag);
        Assert.Equal(totalLen, UlgEnvelope.Wrap(reply).Length); // observed c4 payload length
    }

    [Fact]
    public void TestModeReply_SetsBattleModeZero()
    {
        var reply = _handler.BuildTestModeReply();
        Assert.Equal(UlgIds.NoticeTestModeData, reply.Id);
        Assert.Equal((ushort)1, reply.Flag);
        Assert.Equal(0, reply.Body[4]);
        Assert.Equal((byte)'T', reply.Body[0]);
        Assert.Equal((byte)'M', reply.Body[1]);
    }

    [Fact]
    public void EntryCardReply_DoesNotEchoBody()
    {
        var tainted = new byte[76];
        for (var i = 0; i < tainted.Length; i++) tainted[i] = 0x41;
        var incoming = new UlgMessage { Id = UlgIds.EntryCard, Flag = 0, Body = tainted };
        var reply = _handler.TryReply(incoming);
        Assert.NotNull(reply);
        Assert.All(reply!.Body, b => Assert.Equal(0, b));
    }

    [Fact]
    public void TournamentStateFromCab_IsNotAnswered()
    {
        var incoming = new UlgMessage { Id = UlgIds.NoticeTournamentState, Flag = 1, Body = new byte[24] };
        Assert.Empty(_handler.Replies(incoming));
    }

    [Theory]
    [InlineData(11, 3)]
    [InlineData(2, 2)]
    [InlineData(6, 11)]
    public void Keepalive_GetsStateReplyEchoingCabIdPlusAppAck(byte cabState, byte lmState)
    {
        var body = new byte[48];
        body[16] = 0x44; body[17] = 0x64; body[18] = 0x02; body[19] = 0x45; // payload +24 cab id
        body[20] = cabState;                                               // payload +28 state
        var replies = _handler.Replies(new UlgMessage { Id = UlgIds.Keepalive, Flag = 0, Body = body });
        Assert.Equal(2, replies.Count);
        var p = UlgEnvelope.Wrap(replies[0]);
        Assert.Equal(56, p.Length);
        Assert.Equal((ushort)4, BitConverter.ToUInt16(p, 4));
        Assert.Equal(0x006D6A80u, BitConverter.ToUInt32(p, 16));
        Assert.Equal(new byte[] { 0x44, 0x64, 0x02, 0x45 }, p[24..28]);
        Assert.Equal(lmState, p[28]);
        Assert.NotEqual(0u, BitConverter.ToUInt32(p, 40));
        Assert.Equal(UlgIds.NoticeTournamentState, replies[1].Id);
        Assert.Equal((ushort)1, replies[1].Flag);
        Assert.Equal(32, UlgEnvelope.Wrap(replies[1]).Length);
    }

    [Fact]
    public void UnknownId_ReturnsNull()
    {
        var incoming = new UlgMessage { Id = 999, Flag = 0, Body = Array.Empty<byte>() };
        Assert.Null(_handler.TryReply(incoming));
        Assert.False(_handler.NeedsReply(incoming));
    }

    [Fact]
    public void ParseAndWrite_RoundTrip()
    {
        var original = new UlgMessage { Id = 22, Flag = 1, Body = new byte[] { 1, 2, 3, 4 } };
        Assert.True(UlgMessage.TryParse(original.ToPayload(), out var parsed));
        Assert.Equal(original.Id, parsed.Id);
        Assert.Equal(original.Flag, parsed.Flag);
        Assert.Equal(original.Body, parsed.Body);
    }

    [Fact]
    public void TryParse_RejectsShortPayload()
    {
        Assert.False(UlgMessage.TryParse(new byte[] { 1, 2 }, out _));
    }
}
