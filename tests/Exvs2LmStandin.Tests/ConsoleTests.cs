using System.Net;
using Exvs2LmStandin.Cli;
using Exvs2LmStandin.Logging;

namespace Exvs2LmStandin.Tests;

public class ConsoleTests
{
    [Theory]
    [InlineData("help", CommandKind.Help, null)]
    [InlineData("  HELP ", CommandKind.Help, null)]
    [InlineData("?", CommandKind.Help, null)]
    [InlineData("status", CommandKind.Status, null)]
    [InlineData("cabs", CommandKind.Cabs, null)]
    [InlineData("log on", CommandKind.Log, "on")]
    [InlineData("log OFF", CommandKind.Log, "off")]
    [InlineData("loglevel debug", CommandKind.LogLevel, "debug")]
    [InlineData("loglevel Warning", CommandKind.LogLevel, "warn")]
    [InlineData("reload", CommandKind.Reload, null)]
    [InlineData("clear", CommandKind.Clear, null)]
    [InlineData("cls", CommandKind.Clear, null)]
    [InlineData("quit", CommandKind.Quit, null)]
    [InlineData("exit", CommandKind.Quit, null)]
    [InlineData("", CommandKind.None, null)]
    [InlineData("   ", CommandKind.None, null)]
    [InlineData(null, CommandKind.None, null)]
    public void Parse_Valid(string? line, CommandKind kind, string? arg)
    {
        var c = ConsoleCommand.Parse(line);
        Assert.Equal(kind, c.Kind);
        Assert.Equal(arg, c.Arg);
        Assert.Null(c.Error);
    }

    [Theory]
    [InlineData("log", "log on|off")]
    [InlineData("log maybe", "log on|off")]
    [InlineData("loglevel", "loglevel")]
    [InlineData("loglevel loud", "loglevel")]
    [InlineData("status now", "takes no arguments")]
    [InlineData("frobnicate", "unknown command 'frobnicate'")]
    public void Parse_Invalid_HasHelpfulError(string line, string expected)
    {
        var c = ConsoleCommand.Parse(line);
        Assert.Equal(CommandKind.Invalid, c.Kind);
        Assert.Contains(expected, c.Error);
    }

    [Fact]
    public void HelpText_ListsEveryCommand()
    {
        foreach (var w in new[] { "help", "status", "cabs", "settings", "quit", "help advanced" })
            Assert.Contains(w, ConsoleCommand.HelpText);
        foreach (var w in new[] { "details on|off", "log on|off", "loglevel", "reload", "clear" })
            Assert.Contains(w, ConsoleCommand.HelpAdvancedText);
        // The short help stays short.
        Assert.DoesNotContain("loglevel", ConsoleCommand.HelpText);
    }

    [Fact]
    public void EventText_IsShortAndHasNoHex()
    {
        var ip = IPAddress.Parse("192.168.1.73");
        var lines = new[]
        {
            EventText.Discovery("Cab 2", ip, 3, 48003),
            EventText.Connected("Cab 2", 2, ip),
            EventText.CardInserted("Cab 1"),
            EventText.Status("Cab 1", 5),
            EventText.Disconnected("Cab 3", "timeout"),
            EventText.ExitSave("Cab 1"),
            EventText.Unanswered("Cab 1", 77, 56),
        };
        Assert.Equal("Discovery from Cab 2 (192.168.1.73) group 3 port 48003", lines[0]);
        Assert.Equal("Cab 2 connected (seat 2, 192.168.1.73)", lines[1]);
        Assert.Equal("Cab 1: card inserted", lines[2]);
        Assert.Equal("Cab 1 status: in match", lines[3]);
        Assert.Equal("Cab 3 disconnected (timeout)", lines[4]);
        Assert.Equal("Exit & Save on Cab 1", lines[5]);
        Assert.Equal("Cab 1: unknown msg id 77 (56 B), not answered", lines[6]);
        Assert.All(lines, l => Assert.True(l.Length < 80));
        Assert.All(lines, l => Assert.DoesNotMatch("[0-9A-F]{16}", l));
    }

    [Fact]
    public void EventText_FriendlyNames()
    {
        Assert.Equal("card inserted", EventText.MessageName(11));
        Assert.Equal("status report", EventText.MessageName(8));
        Assert.Equal("unknown msg id 99", EventText.MessageName(99));
        Assert.Equal("Cab 1: post-result report (id 24, 64 B) not answered yet", EventText.Unanswered("Cab 1", 24, 64));
        Assert.Equal("idle", EventText.StatusName(2));
        Assert.Equal("online / searching", EventText.StatusName(10));
        Assert.Equal("state 42", EventText.StatusName(42));
        Assert.Equal(4, EventText.Seat(new IPEndPoint(IPAddress.Loopback, 48004))); // seat N = port 48000 + N
        Assert.Null(EventText.Seat(new IPEndPoint(IPAddress.Loopback, 50000)));
    }

    [Fact]
    public void CabNames_NumberInFirstSeenOrder()
    {
        var n = new CabNames();
        var a = new IPEndPoint(IPAddress.Parse("192.168.1.69"), 48004);
        var b = new IPEndPoint(IPAddress.Parse("192.168.1.73"), 48015);
        Assert.Equal("Cab 1", n.Name(a));
        Assert.Equal("Cab 2", n.Name(b));
        Assert.Equal("Cab 1", n.Name(new IPEndPoint(IPAddress.Parse("192.168.1.69").MapToIPv6(), 48004)));
    }

    [Fact]
    public void Throttle_HidesRepeatsWithinWindow_AndCountsThem()
    {
        var now = new DateTime(2026, 11, 17, 22, 0, 0, DateTimeKind.Utc);
        var t = new EventThrottle(TimeSpan.FromSeconds(30), () => now);
        Assert.True(t.Allow("k", out var h0)); Assert.Equal(0, h0);
        Assert.False(t.Allow("k", out _));
        Assert.False(t.Allow("k", out _));
        Assert.True(t.Allow("other", out _));
        now = now.AddSeconds(31);
        Assert.True(t.Allow("k", out var h1)); Assert.Equal(2, h1);
        Assert.Equal("x (+2 similar hidden)", EventThrottle.WithSuppressed("x", 2));
        Assert.Equal("x", EventThrottle.WithSuppressed("x", 0));
    }

    [Fact]
    public void ConsoleLine_HasLocalTimeAndLevelTag()
    {
        var t = new DateTime(2026, 11, 17, 14, 35, 9);
        Assert.Equal("14:35:09 Cab 1: card inserted", StandinLog.ConsoleLine(LogLevel.Info, "Cab 1: card inserted", t));
        Assert.Equal("14:35:09 WARN  x", StandinLog.ConsoleLine(LogLevel.Warn, "x", t));
        Assert.Equal("14:35:09 ERROR x", StandinLog.ConsoleLine(LogLevel.Error, "x", t));
    }
}
