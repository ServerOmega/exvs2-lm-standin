using Exvs2LmStandin.Replay;

var path = args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "fixtures", "sanitized-catalog.json");
path = Path.GetFullPath(path);
if (!File.Exists(path))
{
    // fallback when running from repo root: fixtures/sanitized-catalog.json
    var alt = Path.GetFullPath("fixtures/sanitized-catalog.json");
    if (File.Exists(alt)) path = alt;
}

Console.WriteLine($"Replay catalog: {path}");
var catalog = CaptureCatalog.Load(path);
var report = new ReplayHarness().Run(catalog);
Console.WriteLine($"handled={report.Handled.Count} unhandled={report.Unhandled.Count} lm-notices={report.LmNotices.Count}");
foreach (var ev in report.Unhandled)
{
    Console.WriteLine($"UNHANDLED id={ev.Id} {ev.Name} {ev.Direction}");
}
foreach (var (ev, reply) in report.Handled)
{
    Console.WriteLine($"OK cab id={ev.Id} {ev.Name} -> reply id={reply.Id} flag={reply.Flag}");
}
return report.Ok ? 0 : 2;
