using System.Text.Json;
using Exvs2LmStandin.Relay;
using Xunit;

namespace Exvs2LmStandin.Tests;

public class LinkQualityTests
{
    [Fact]
    public void TooFewSamplesAreUnknown()
    {
        var q = new LinkQuality();
        for (var i = 0; i < LinkQuality.MinSamples - 1; i++) q.Pong(5);
        Assert.Equal("unknown", q.Badge());
    }

    [Fact]
    public void SteadyPongsAreStable()
    {
        var q = new LinkQuality();
        for (var i = 0; i < 10; i++) q.Pong(8);
        Assert.Equal("stable", q.Badge());
    }

    [Fact]
    public void HighJitterIsUnstable()
    {
        var q = new LinkQuality(jitterMs: 10);
        foreach (var rtt in new[] { 5, 80, 6, 90, 5, 85, 7, 95 })
            q.Pong(rtt);
        Assert.Equal("unstable", q.Badge());
    }

    [Fact]
    public void MissedPongsCountAsLoss()
    {
        var q = new LinkQuality(loss: 0.2);
        q.Pong(5); q.Sent(); q.Sent(); // first Sent arms, second Sent records a miss
        q.Pong(5); q.Sent(); q.Sent();
        q.Pong(5); q.Sent(); q.Sent();
        q.Pong(5);
        Assert.Equal("unstable", q.Badge());
    }

    [Fact]
    public void WriteFileContainsOnlyBadges()
    {
        var path = Path.Combine(Path.GetTempPath(), "link-" + Guid.NewGuid().ToString("n") + ".json");
        try
        {
            LinkQuality.WriteFile(path, "wifi", "unstable");
            var json = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(json);
            var names = doc.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray();
            Assert.Equal(new[] { "connection", "quality" }, names);
            Assert.Equal("wifi", doc.RootElement.GetProperty("connection").GetString());
            Assert.Equal("unstable", doc.RootElement.GetProperty("quality").GetString());
            Assert.DoesNotContain("rtt", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ip", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("adapter", json, StringComparison.OrdinalIgnoreCase);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void WriteFileNormalizesUnknownValues()
    {
        var path = Path.Combine(Path.GetTempPath(), "link-" + Guid.NewGuid().ToString("n") + ".json");
        try
        {
            LinkQuality.WriteFile(path, "fiber", "good");
            var json = File.ReadAllText(path);
            Assert.Contains("unknown", json);
            Assert.DoesNotContain("fiber", json);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SysfsHelperRejectsUnsafeNames()
    {
        Assert.False(ConnectionKind.HasWirelessSysfs("../etc"));
        Assert.False(ConnectionKind.HasWirelessSysfs("wlan0/x"));
        Assert.False(ConnectionKind.HasWirelessSysfs(""));
    }
}
