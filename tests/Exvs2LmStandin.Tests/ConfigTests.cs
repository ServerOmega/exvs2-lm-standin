using System.Net;
using Exvs2LmStandin.Config;
using Exvs2LmStandin.Logging;

namespace Exvs2LmStandin.Tests;

public class ConfigTests
{
    [Fact]
    public void Defaults_MatchOldBehaviour_AndAreValid()
    {
        var c = new StandinConfig();
        Assert.Equal("auto", c.Listen);
        Assert.Equal(16, c.Seats);
        Assert.Equal(49000, c.DiscoveryPort);
        Assert.Equal(48000, c.SessionPort);
        Assert.Equal(5000, c.AnnounceIntervalMs);
        Assert.Equal(3u, c.Group);
        Assert.Equal("respond", c.SessionMode);
        Assert.False(c.RawPackets);        // beginner default: no hex in the log
        Assert.Equal("info", c.LogLevel);
        Assert.False(c.Headless);
        Assert.Empty(c.Validate());
    }

    [Fact]
    public void MissingFile_GivesDefaults()
    {
        var (c, found) = StandinConfig.Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"));
        Assert.False(found);
        Assert.Equal(16, c.Seats);
    }

    [Fact]
    public void ExampleFile_LoadsAndValidates()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "standin.example.json");
        var (c, found) = StandinConfig.Load(path);
        Assert.True(found);
        Assert.Empty(c.Validate());
        Assert.Equal("auto", c.Listen);
        Assert.False(c.RawPackets);
    }

    [Fact]
    public void AdvancedExampleFile_HasEverySetting()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "standin.advanced.example.json");
        var (c, found) = StandinConfig.Load(path);
        Assert.True(found);
        Assert.Empty(c.Validate());
        var keys = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path)).RootElement.EnumerateObject().Select(p => p.Name).OrderBy(k => k);
        var all = System.Text.Json.JsonDocument.Parse(new StandinConfig().ToJson()).RootElement.EnumerateObject().Select(p => p.Name).OrderBy(k => k);
        Assert.Equal(all, keys);
    }

    [Fact]
    public void UnknownKey_ReportsLineNumber()
    {
        var ex = Assert.Throws<ConfigException>(() => StandinConfig.FromJson("{\n  \"listen\": \"auto\",\n  \"seets\": 4\n}"));
        Assert.Contains("seets", ex.Message);
        Assert.Contains("line 3", ex.Message);
    }

    [Fact]
    public void Json_AllowsCommentsAndTrailingCommas_CaseInsensitive()
    {
        var c = StandinConfig.FromJson("""
            {
              // comment
              "Listen": "192.168.1.245",
              "seats": 4,
              "allowCabs": ["192.168.1.69", "192.168.1.73"],
              "logLevel": "info",
              "consoleColors": false,
            }
            """);
        Assert.Equal("192.168.1.245", c.Listen);
        Assert.Equal(4, c.Seats);
        Assert.Equal(2, c.AllowCabs.Count);
        Assert.False(c.ConsoleColors);
        Assert.Empty(c.Validate());
    }

    [Fact]
    public void Json_UnknownKey_IsClearError()
    {
        var ex = Assert.Throws<ConfigException>(() => StandinConfig.FromJson("""{ "sesionPort": 48000 }"""));
        Assert.Contains("unknown setting", ex.Message);
        Assert.Contains("sesionPort", ex.Message);
    }

    [Fact]
    public void Json_WrongType_IsClearError()
    {
        var ex = Assert.Throws<ConfigException>(() => StandinConfig.FromJson("""{ "seats": "many" }"""));
        Assert.Contains("seats", ex.Message);
    }

    [Theory]
    [InlineData("listen", "\"1.2.3\"", "listen")]
    [InlineData("listen", "\"999.1.1.1\"", "listen")]
    [InlineData("seats", "0", "seats")]
    [InlineData("seats", "17", "1-16")]
    [InlineData("discoveryPort", "70000", "discoveryPort")]
    [InlineData("sessionPort", "49003", "overlaps")]
    [InlineData("announceIntervalMs", "-1", "announceIntervalMs")]
    [InlineData("sessionMode", "\"maybe\"", "sessionMode")]
    [InlineData("allowCabs", "[\"cab1\"]", "allowCabs")]
    [InlineData("logLevel", "\"loud\"", "logLevel")]
    [InlineData("logMaxSizeMb", "0", "logMaxSizeMb")]
    [InlineData("logMaxFiles", "0", "logMaxFiles")]
    public void Validate_ReportsBadValues(string key, string value, string expected)
    {
        var c = StandinConfig.FromJson($"{{ \"{key}\": {value} }}");
        var errors = c.Validate();
        Assert.Contains(errors, e => e.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_AcceptsAuto()
    {
        Assert.Empty(StandinConfig.FromJson("""{ "listen": "AUTO" }""").Validate());
    }

    [Fact]
    public void CommandLine_OverridesFile()
    {
        var c = StandinConfig.FromJson("""{ "listen": "auto", "seats": 4, "rawPackets": true, "headless": false }""");
        var errors = CommandLine.Apply(c, new[] { "--config", "x.json", "--listen", "192.168.1.245", "--seats", "8", "--no-raw", "--headless", "--allow-cab", "192.168.1.69,192.168.1.73", "--log-level", "WARN", "--no-color" });
        Assert.Empty(errors);
        Assert.Equal("192.168.1.245", c.Listen);
        Assert.Equal(8, c.Seats);
        Assert.False(c.RawPackets);
        Assert.True(c.Headless);
        Assert.Equal(new[] { "192.168.1.69", "192.168.1.73" }, c.AllowCabs);
        Assert.Equal("warn", c.LogLevel);
        Assert.False(c.ConsoleColors);
        Assert.Equal("x.json", CommandLine.ConfigPath(new[] { "--config", "x.json" }));
    }

    [Fact]
    public void CommandLine_OldDeployArgs_StillWork()
    {
        var c = new StandinConfig();
        var errors = CommandLine.Apply(c, new[] { "--listen", "192.168.1.245", "--seats", "16", "--session-port", "48000", "--announce-ms", "5000", "--group", "3", "--session-mode", "respond", "--log", @"C:\x\capture.log" });
        Assert.Empty(errors);
        Assert.Equal(@"C:\x\capture.log", c.LogFile);
        Assert.Empty(c.Validate());
    }

    [Fact]
    public void CommandLine_BadValues_AreReported()
    {
        var c = new StandinConfig();
        var errors = CommandLine.Apply(c, new[] { "--seats", "abc", "--bogus", "--listen" });
        Assert.Contains(errors, e => e.Contains("--seats"));
        Assert.Contains(errors, e => e.Contains("--bogus"));
        Assert.Contains(errors, e => e.Contains("--listen: missing value"));
    }

    [Fact]
    public void Describe_NeverShowsSerial()
    {
        var f = Path.GetTempFileName();
        File.WriteAllText(f, "123456789012");
        try
        {
            var c = new StandinConfig { LmSerialFile = f };
            var text = string.Join("\n", c.Describe(IPAddress.Loopback, "test", "log.txt"));
            Assert.DoesNotContain("123456789012", text);
            Assert.Contains("contents not shown", text);
        }
        finally { File.Delete(f); }
    }

    [Fact]
    public void Reload_SplitsLiveAndRestartSettings()
    {
        var a = new StandinConfig();
        var b = a.Clone();
        b.LogLevel = "debug"; b.RawPackets = true; b.AllowCabs.Add("192.168.1.69"); b.Seats = 4; b.Listen = "192.168.1.50"; b.Group = 1;
        Assert.Equal(new[] { "listen", "seats", "group" }, StandinConfig.RestartRequired(a, b));
        var live = StandinConfig.LiveChanges(a, b);
        Assert.Contains("logLevel=debug", live);
        Assert.Contains("rawPackets=on", live);
        Assert.Contains(live, l => l.StartsWith("allowCabs="));
    }

    [Fact]
    public void LanAddress_PrefersGatewayInterfacePrimaryPrivateAddress()
    {
        LanAddress.Candidate C(string nic, string ip, bool gw, int order, bool up = true, bool skip = false) => new(nic, IPAddress.Parse(ip), gw, up, skip, order);
        var picked = LanAddress.Pick(new[]
        {
            C("lo", "127.0.0.1", false, 0, skip: true),
            C("n2n", "10.10.0.3", false, 1),
            C("Ethernet", "192.168.1.50", true, 2),
            C("Ethernet", "192.168.1.245", true, 3),   // extra alias for a real LM
            C("apipa", "169.254.3.4", false, 4),
            C("down", "192.168.5.5", true, 5, up: false),
        });
        Assert.Equal(IPAddress.Parse("192.168.1.50"), picked);
        Assert.Null(LanAddress.Pick(new[] { C("lo", "127.0.0.1", false, 0, skip: true) }));
    }

    [Fact]
    public void Log_RotatesAndKeepsMaxFiles()
    {
        var dir = Path.Combine(Path.GetTempPath(), "standin-logtest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            for (var i = 0; i < 3; i++) File.WriteAllText(Path.Combine(dir, $"standin-old{i}.log"), "x");
            using (var log = new StandinLog(Path.Combine(dir, "standin-run.log"), "standin-", LogLevel.Debug, raw: true, maxBytes: 2048, maxFiles: 3))
            {
                for (var i = 0; i < 400; i++) log.Raw(new string('a', 100));
            }

            var files = Directory.GetFiles(dir, "standin-*.log");
            Assert.True(files.Length <= 3, $"{files.Length} files kept");
            Assert.All(files, f => Assert.True(new FileInfo(f).Length < 2048 + 200));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Log_RawOnlyWhenEnabled_AndLevelFilters()
    {
        var dir = Path.Combine(Path.GetTempPath(), "standin-logtest-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "standin-a.log");
        var console = new List<string>();
        using (var log = new StandinLog(path, "standin-", LogLevel.Info, raw: false, maxBytes: 1 << 20, maxFiles: 5))
        {
            log.ConsoleSink = (_, l) => console.Add(l);
            log.Raw("RAWHEX");
            log.Debug("DETAIL");
            log.Event("Cab 1 connected");
            log.RawPackets = true;
            log.Raw("RAW2");
        }

        var text = File.ReadAllText(path);
        Assert.DoesNotContain("RAWHEX", text);
        Assert.DoesNotContain("DETAIL", text);
        Assert.Contains("Cab 1 connected", text);
        Assert.Contains("RAW2", text);
        Assert.Single(console);
        Assert.DoesNotContain(console, l => l.Contains("RAW"));
        Directory.Delete(dir, true);
    }
}
