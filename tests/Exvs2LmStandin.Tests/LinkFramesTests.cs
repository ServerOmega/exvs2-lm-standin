using Exvs2LmStandin.Session;

namespace Exvs2LmStandin.Tests;

public class LinkFramesTests
{
    // Real LM -> cab frames from the 2026-11-14 capture.
    private const string Lm36 = "c10100000100000015000000c10500000100000071090000000000000100000000000000";
    private const string Lm60 = "c10100000100000015000000c1050000010000006e090000000000000100000000000000c105000001000000fb090000000000000000000000000000";

    [Fact]
    public void Tick_MatchesReal36ByteFrame()
    {
        Assert.Equal(Convert.FromHexString(Lm36), LinkFrames.EncodeTick(0x15, 0x971, null));
    }

    [Fact]
    public void Tick_WithPong_MatchesReal60ByteFrame()
    {
        Assert.Equal(Convert.FromHexString(Lm60), LinkFrames.EncodeTick(0x15, 0x96e, 0x9fb));
    }

    [Fact]
    public void PeerPingCounters_FindsPingNotPong()
    {
        var cab = Convert.FromHexString("c10100000100000014000000c105000001000000fb090000000000000100000000000000c1050000010000006d090000000000000000000000000000");
        var records = SessionFraming.Decode(cab);
        Assert.Equal(new uint[] { 0x9fb }, LinkFrames.PeerPingCounters(records).ToArray());
    }

    [Fact]
    public void IsHello_DetectsCabC102()
    {
        Assert.True(LinkFrames.IsHello(Convert.FromHexString("c102000001000000")));
        Assert.False(LinkFrames.IsHello(Convert.FromHexString(Lm36)));
    }
}
