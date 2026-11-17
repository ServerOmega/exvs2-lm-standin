using Exvs2LmStandin.Ulg;

namespace Exvs2LmStandin.Replay;

/// <summary>
/// Walks a sanitized catalog (ids, flags, lengths, directions only) and checks
/// that the stand-in has a reply for every cab→LM control message.
/// </summary>
public sealed class ReplayHarness
{
    private readonly MinimalUlgHandler _handler;

    public ReplayHarness(MinimalUlgHandler? handler = null)
    {
        _handler = handler ?? new MinimalUlgHandler();
    }

    public ReplayReport Run(CaptureCatalog catalog)
    {
        var report = new ReplayReport();
        foreach (var ev in catalog.Events)
        {
            if (!ev.FromCabinet)
            {
                report.LmNotices.Add(ev);
                continue;
            }

            var incoming = new UlgMessage
            {
                Id = ev.Id,
                Flag = ev.Flag,
                Body = new byte[Math.Max(0, ev.Length - 4)]
            };
            if (incoming.Id == UlgIds.NoticeTournamentState)
            {
                continue; // cab app-level ack (id 31, flag 1): the real LM does not answer it
            }

            var reply = _handler.TryReply(incoming);
            if (reply is null)
            {
                report.Unhandled.Add(ev);
            }
            else
            {
                report.Handled.Add((ev, reply));
            }
        }

        return report;
    }
}

public sealed class ReplayReport
{
    public List<(CatalogEvent Incoming, UlgMessage Reply)> Handled { get; } = new();
    public List<CatalogEvent> Unhandled { get; } = new();
    public List<CatalogEvent> LmNotices { get; } = new();
    public bool Ok => Unhandled.Count == 0;
}
