using System.Globalization;
using Exvs2LmStandin.Logging;

namespace Exvs2LmStandin.Cli.Tui;

/// <summary>
/// Builds the arcade-style screen as styled lines. Pure: no console access, so it is unit tested.
/// Layout (80x25): 3-line title box, a hint line, the view body, a menu bar. The prompt line
/// below it belongs to the console controller.
/// </summary>
public static class Screens
{
    public const int MinWidth = 60;
    public const string MenuBarText = "[1] CABS  [2] SETTINGS  [3] HELP  [0] QUIT";

    public static List<Line> Render(UiState s, ColorMode mode, int width, int height)
    {
        width = Math.Max(MinWidth, width);
        var box = BoxChars.For(mode);
        var lines = new List<Line>();
        lines.AddRange(Header(s, box, width));
        lines.Add(HintLine(s, width));

        var bodyHeight = Math.Max(3, height - lines.Count - 1);
        var body = s.View switch
        {
            View.Cabs => CabsDetail(s, box, width),
            View.Help => Help(false),
            View.HelpAdvanced => Help(true),
            View.Settings when s.Settings is not null => s.Settings.Render(width, includeMessage: false),
            View.Details => Details(s, bodyHeight),
            _ => MainBody(s, box, width, bodyHeight),
        };
        if (body.Count > bodyHeight) body = body.Take(bodyHeight).ToList();
        while (body.Count < bodyHeight) body.Add(new Line());
        lines.AddRange(body);
        lines.Add(MenuBar(s.View == View.Settings && s.Settings is not null ? s.Settings.Hint : null));
        return lines;
    }

    public static IEnumerable<Line> Header(UiState s, BoxChars box, int width)
    {
        var inner = width - 2;
        yield return new Line().Add(box.TL + new string(box.H, inner) + box.TR, Theme.Border);
        var title = new Line().Add(box.V.ToString(), Theme.Border).Add("  EXVS2 STAND-IN LM ", Theme.Title).Add($" v{s.Version}", Theme.Dim);
        var (badgeText, badgeStyle) = StatusBadge(s);
        var right = new Line().Add($"[ {badgeText} ]", badgeStyle).Add("  " + s.Listen + " ", Theme.Accent);
        var gap = width - 1 - title.Width - right.Width;
        title.Add(new string(' ', Math.Max(1, gap)));
        foreach (var seg in right.Segments) title.Add(seg.Text, seg.Style);
        title.Add(box.V.ToString(), Theme.Border);
        yield return title;
        yield return new Line().Add(box.BL + new string(box.H, inner) + box.BR, Theme.Border);
    }

    public static (string Text, Style Style) StatusBadge(UiState s) => s.Status switch
    {
        OverallStatus.Error => ("ERROR", Theme.BadgeError),
        OverallStatus.Ready => ("READY", Theme.BadgeReady),
        _ => ("WAITING FOR CABS", Theme.BadgeWaiting),
    };

    static Line HintLine(UiState s, int width)
    {
        if (s.View == View.Settings && s.Settings?.MessageLine() is { } sm) return sm;
        if (s.Message is { } m) return new Line(" " + m, s.MessageIsError ? Theme.Error : Theme.Accent);
        if (s.Error is { } e) return new Line(" " + e, Theme.Error);
        return s.Status == OverallStatus.Waiting
            ? new Line(" Ready on " + s.Listen + ". Start your game now.", Theme.Text)
            : new Line($" {Plural(s.Cabs.Count(c => c.Linked), "cab")} connected. Good luck out there!", Theme.Text);
    }

    public static List<Line> CabsPanel(UiState s, BoxChars box, int width)
    {
        var inner = width - 2;
        var lines = new List<Line>();
        var title = $" CABS {s.Cabs.Count(c => c.Linked)}/{s.Seats} ";
        lines.Add(new Line().Add(box.TL.ToString() + box.H, Theme.Border).Add(title, Theme.Accent)
            .Add(new string(box.H, Math.Max(0, inner - 1 - title.Length)) + box.TR, Theme.Border));
        if (s.Cabs.Count == 0)
            lines.Add(Row(box, width, new Line(" Waiting for cabs... start your game on this network.", Theme.Dim)));
        else
            lines.Add(Row(box, width, SeatMap(s.Cabs, s.Seats, box)));
        foreach (var c in s.Cabs.OrderBy(c => c.Number).Take(16))
            lines.Add(Row(box, width, CabLine(c, box)));
        lines.Add(new Line().Add(box.BL + new string(box.H, inner) + box.BR, Theme.Border));
        return lines;
    }

    /// <summary>Which seats (1-16) are taken: the number in a bright box when taken, a dot when free.</summary>
    public static Line SeatMap(IReadOnlyList<CabRow> cabs, int seats, BoxChars box)
    {
        var taken = cabs.Where(c => c.Linked && c.Seat is not null).Select(c => c.Seat!.Value).ToHashSet();
        var l = new Line().Add(" SEATS ", Theme.Dim);
        for (var i = 1; i <= Math.Clamp(seats, 1, 16); i++)
            l = taken.Contains(i) ? l.Add($"[{i}]", Theme.Accent) : l.Add($" {(box.H == '-' ? "." : "·")}{(i >= 10 ? " " : "")} ", Theme.Dim);
        return l;
    }

    public static Line CabLine(CabRow c, BoxChars box)
    {
        var l = new Line().Add($" CAB {c.Number,-2}", Theme.Accent).Add(box.Sep, Theme.Border).Add($"{c.Ip,-15}", Theme.Text).Add(box.Sep, Theme.Border);
        foreach (var (t, st) in c.Badges()) l.Add($"[{t}]", st).Add(" ");
        return l;
    }

    static Line Row(BoxChars box, int width, Line content)
    {
        var l = new Line().Add(box.V.ToString(), Theme.Border);
        var room = width - 2;
        foreach (var seg in content.Segments)
        {
            if (room <= 0) break;
            var t = seg.Text.Length > room ? seg.Text[..room] : seg.Text;
            l.Add(t, seg.Style); room -= t.Length;
        }
        if (room > 0) l.Add(new string(' ', room));
        return l.Add(box.V.ToString(), Theme.Border);
    }

    static List<Line> MainBody(UiState s, BoxChars box, int width, int height)
    {
        var lines = CabsPanel(s, box, width);
        var room = height - lines.Count;
        var notes = s.Verbose ? s.DetailLines.Select(d => new Line(" " + d, Theme.Dim)).ToList()
                              : s.Notices.Select(NoticeLine).ToList();
        if (room > 0) lines.AddRange(notes.Skip(Math.Max(0, notes.Count - room)));
        return lines;
    }

    public static Line NoticeLine(Notice n)
    {
        var style = n.Level == LogLevel.Error ? Theme.Error : n.Level == LogLevel.Warn ? Theme.Warn : Theme.Text;
        return new Line().Add($" {n.Time} ", Theme.Dim).Add(n.Text, style);
    }

    static List<Line> CabsDetail(UiState s, BoxChars box, int width)
    {
        var l = new List<Line> { new Line(" CABS", Theme.Accent), new Line($" {"CAB",-5}{"IP",-16}{"SEAT",-6}{"CARDS",-7}{"STATUS",-12}ONLINE", Theme.Dim) };
        if (s.Cabs.Count == 0) l.Add(new Line(" No cabs yet. Start your game on this network.", Theme.Dim));
        foreach (var c in s.Cabs.OrderBy(c => c.Number))
            l.Add(new Line().Add($" {c.Number,-5}", Theme.Accent).Add($"{c.Ip,-16}{(c.Seat?.ToString(CultureInfo.InvariantCulture) ?? "-"),-6}{c.Cards,-7}", Theme.Text)
                .Add($"{c.PhaseWords,-12}", Theme.Accent).Add(Age(c.Online), Theme.Text));
        l.Add(new Line());
        l.Add(new Line(" Type 1 again to refresh, or press Enter for the main screen.", Theme.Dim));
        return l;
    }

    public static string Plural(int n, string word) => n == 1 ? $"1 {word}" : $"{n} {word}s";

    public static string Age(TimeSpan? t) => t is not { } v ? "-" : v.TotalMinutes < 1 ? $"{(int)v.TotalSeconds}s" : v.TotalHours < 1 ? $"{(int)v.TotalMinutes}m" : $"{(int)v.TotalHours}h{v.Minutes:D2}m";

    public static List<Line> Help(bool advanced)
    {
        var l = new List<Line> { new Line(advanced ? " HELP: ADVANCED" : " HELP", Theme.Accent), new Line() };
        void Cmd(string k, string d) => l.Add(new Line().Add($"  {k,-18}", Theme.Accent).Add(d, Theme.Text));
        if (!advanced)
        {
            Cmd("1  or  cabs", "list your cabs");
            Cmd("2  or  settings", "change the IP, seats and more");
            Cmd("3  or  help", "this screen");
            Cmd("0  or  quit", "stop the stand-in (closing the window works too)");
            Cmd("status", "quick summary");
            l.Add(new Line());
            l.Add(new Line("  Start order: card server, then this, then your game.", Theme.Text));
            l.Add(new Line("  Only one LM per network, or cabs show error 21-11.", Theme.Text));
            l.Add(new Line());
            l.Add(new Line("  More commands: type  help advanced", Theme.Dim));
        }
        else
        {
            Cmd("details on|off", "show technical lines on the main screen");
            Cmd("log on|off", "raw packet hex in the log file");
            Cmd("loglevel LEVEL", "error | warn | info | debug (log file)");
            Cmd("reload", "re-read standin.json");
            Cmd("status", "summary plus technical status");
            Cmd("clear", "redraw the screen");
            l.Add(new Line());
            l.Add(new Line("  Everything technical always goes to the log file.", Theme.Dim));
        }
        return l;
    }

    static List<Line> Details(UiState s, int height)
    {
        var l = new List<Line> { new Line(" DETAILS (technical)", Theme.Accent) };
        foreach (var i in s.Info) l.Add(new Line(" " + i, Theme.Text));
        var room = height - l.Count;
        l.AddRange(s.DetailLines.Skip(Math.Max(0, s.DetailLines.Count - room)).Select(d => new Line(" " + d, Theme.Dim)));
        return l;
    }

    public static Line MenuBar(string? hint)
    {
        if (hint is not null) return new Line(" " + hint, Theme.Dim);
        var l = new Line(" ");
        foreach (var (k, label) in new[] { ("1", "CABS"), ("2", "SETTINGS"), ("3", "HELP"), ("0", "QUIT") })
            l.Add($"[{k}]", Theme.Key).Add($" {label}   ", Theme.Text);
        return l;
    }

    /// <summary>One notice as a plain line for line mode (redirected output or no VT).</summary>
    public static Line PlainNotice(Notice n) => NoticeLine(n);
}
