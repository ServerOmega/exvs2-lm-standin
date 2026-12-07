using System.Buffers.Binary;
using System.Net;
using Xunit;

namespace Exvs2LmStandin.Tests;

public partial class RelayEndToEndTests
{
    /// <summary>[2026-12-07] A cab behind a relay that names a partner (ULG 13, decide team: the Route Battle partner pick)
    /// gets its answer from the hub. Hubs built before the decide-team handler logged "cab N ULG 13 not answered" and sent
    /// nothing back.</summary>
    [Fact]
    public async Task DecideTeam_ThroughRelayAndHub_IsAnsweredByTheHub()
    {
        var (hub, relay, log) = await Start(0);
        await using var _h = hub; await using var _r = relay;
        await using var cab = new SimCab(new IPEndPoint(RelayLan, relay.SessionPort));
        await cab.ConnectAsync();
        var n = await RegisterAsync(cab);

        var req = new byte[56];
        BinaryPrimitives.WriteUInt32LittleEndian(req, 56);
        BinaryPrimitives.WriteUInt16LittleEndian(req.AsSpan(4), 13);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(24), 0);              // terminal 0 = this cab
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(28), 0);              // seat group 0
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(32), uint.MaxValue);  // partner: anyone
        var hubBefore = relay.HubAnswers;
        await cab.SendAsync(2, req);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var got = await cab.WaitFor(n);
        do { got = await cab.WaitFor(n + 1, 200); } while (sw.ElapsedMilliseconds < 5000 && !got.Skip(n).Any(g => Id(g.M) == (13, 1)));
        var ids = got.Skip(n).Select(g => Id(g.M)).ToList();
        string logText; lock (log) logText = string.Join("\n", log);
        Assert.Contains((13, 1), ids);
        Assert.DoesNotContain("ULG 13 not answered", logText);
        Assert.True(relay.HubAnswers > hubBefore, "the answer should come from the hub");
        Assert.Equal(0, relay.LocalAnswers);
    }
}
