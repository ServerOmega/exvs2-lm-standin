using Exvs2LmStandin.Replay;

namespace Exvs2LmStandin.Tests;

public class ReplayHarnessTests
{
    private static string CatalogPath()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8; i++)
        {
            var candidate = Path.Combine(dir, "fixtures", "sanitized-catalog.json");
            if (File.Exists(candidate)) return candidate;
            dir = Path.GetFullPath(Path.Combine(dir, ".."));
        }

        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "fixtures", "sanitized-catalog.json"));
    }

    [Fact]
    public void Catalog_HandlesEveryCabinetMessage()
    {
        var path = CatalogPath();
        Assert.True(File.Exists(path), $"missing catalog at {path}");
        var catalog = CaptureCatalog.Load(path);
        Assert.True(catalog.Events.Count >= 8);
        var report = new ReplayHarness().Run(catalog);
        Assert.True(report.Ok, "unhandled: " + string.Join(",", report.Unhandled.Select(e => e.Id)));
        Assert.Contains(report.Handled, h => h.Incoming.Id == 8 && h.Reply.Id == 4);
        Assert.Contains(report.Handled, h => h.Incoming.Id == 11 && h.Reply.Id == 5);
        Assert.Contains(report.Handled, h => h.Incoming.Id == 12 && h.Reply.Id == 6);
        Assert.Contains(report.Handled, h => h.Incoming.Id == 22 && h.Reply.Flag == 1);
        Assert.Contains(report.Handled, h => h.Incoming.Id == 10 && h.Reply.Id == 3);
    }

    [Fact]
    public void Catalog_IgnoresLmToCabNotices()
    {
        var catalog = new CaptureCatalog
        {
            Events =
            {
                new CatalogEvent { Direction = "lm>cab", Id = 15, Name = "LGNoticeBlackListRequest", Flag = 0, Length = 456 }
            }
        };
        var report = new ReplayHarness().Run(catalog);
        Assert.True(report.Ok);
        Assert.Empty(report.Handled);
        Assert.Single(report.LmNotices);
    }

    [Fact]
    public void Catalog_ReportsUnhandled()
    {
        var catalog = new CaptureCatalog
        {
            Events =
            {
                new CatalogEvent { Direction = "cab>lm", Id = 14, Name = "LGEntryMatchingRequest", Flag = 0, Length = 16 }
            }
        };
        var report = new ReplayHarness().Run(catalog);
        Assert.False(report.Ok);
        Assert.Single(report.Unhandled);
    }
}
