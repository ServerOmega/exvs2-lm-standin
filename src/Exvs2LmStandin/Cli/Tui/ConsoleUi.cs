using System.Text;
using Exvs2LmStandin.Logging;

namespace Exvs2LmStandin.Cli.Tui;

/// <summary>Live data the host hands the UI for each frame.</summary>
public sealed class UiSource
{
    public string Version { get; init; } = "0.0.0";
    public required Func<string> Listen { get; init; }
    public required Func<int> Seats { get; init; }
    public required Func<IReadOnlyList<CabRow>> Cabs { get; init; }
    /// <summary>Technical status lines for 'status' / details view.</summary>
    public required Func<IReadOnlyList<string>> Info { get; init; }
    /// <summary>Host handling for log/loglevel/reload/details; returns a short message to show.</summary>
    public required Func<ConsoleCommand, string?> Command { get; init; }
    public Func<SettingsMenu>? NewSettingsMenu { get; init; }
}

/// <summary>
/// The arcade-style console. Full-screen mode redraws in place (only changed lines, so no
/// flicker) on the alternate screen; line mode prints one line per notice (redirected output,
/// no VT, or colours off). Thread-safe: notices come from network threads, input from the
/// prompt thread.
/// </summary>
public sealed class ConsoleUi : IDisposable
{
    private readonly TextWriter _out;
    private readonly UiSource _src;
    private readonly Func<(int Width, int Height)> _size;
    private readonly object _lock = new();
    private readonly List<Notice> _notices = new();
    private readonly List<string> _details = new();
    private string[] _last = Array.Empty<string>();
    private (int, int) _lastSize;
    private View _view = View.Main;
    private string? _message;
    private bool _messageIsError;
    private (string Text, DateTime Until)? _error;
    private SettingsMenu? _settings;
    private bool _quitPending;
    private Timer? _timer;
    private bool _started;

    public ColorMode Mode { get; private set; }
    public bool FullScreen { get; private set; }
    public bool Verbose { get; set; }
    /// <summary>No prompt (background run): the start text says how to stop instead.</summary>
    public bool Headless { get; init; }
    public Func<DateTime> Now { get; init; } = () => DateTime.Now;

    public ConsoleUi(TextWriter output, ColorMode mode, bool fullScreen, UiSource source, Func<(int, int)>? size = null)
    {
        _out = output; Mode = mode; FullScreen = fullScreen && mode != ColorMode.None; _src = source;
        _size = size ?? (() => (80, 25));
    }

    /// <summary>Colours setting changed at runtime.</summary>
    public void SetColors(ColorMode mode)
    {
        lock (_lock)
        {
            var wasFull = FullScreen;
            Mode = mode;
            if (wasFull && mode == ColorMode.None) { Write(Ansi.AltScreenOff); FullScreen = false; }
            _last = Array.Empty<string>();
        }
        Redraw(full: true);
    }

    public void Start()
    {
        lock (_lock)
        {
            _started = true;
            if (FullScreen) Write(Ansi.AltScreenOn + "\u001b[2J");
            else
            {
                WriteLine(new Line().Add("EXVS2 Stand-in LM", Theme.Accent).Add($" v{_src.Version}", Theme.Dim));
                WriteLine(new Line($"Ready on {_src.Listen()}. Start your game now.", Theme.Text));
                WriteLine(new Line(Headless ? "Running in the background (headless). Stop it with Ctrl+C or by ending the process." : "Type help for commands. Close this window to stop.", Theme.Dim));
            }
        }
        if (FullScreen)
        {
            Redraw(full: true);
            _timer = new Timer(_ => { try { Redraw(false); } catch { } }, null, 500, 500);
        }
    }

    /// <summary>Plain-English event (cab joined, card in, errors with a hint).</summary>
    public void Notify(string text, LogLevel level = LogLevel.Info)
    {
        var n = new Notice(Now(), text, level);
        lock (_lock)
        {
            _notices.Add(n);
            if (_notices.Count > 50) _notices.RemoveAt(0);
            if (!FullScreen && _started) WriteLine(Screens.NoticeLine(n));
        }
        if (FullScreen) Redraw(false);
    }

    /// <summary>An error that also turns the status badge to ERROR for a while.</summary>
    public void ShowError(string text, TimeSpan? howLong = null)
    {
        lock (_lock) _error = (text, Now() + (howLong ?? TimeSpan.FromSeconds(60)));
        Notify(text, LogLevel.Error);
    }

    /// <summary>Technical line (only shown with details on).</summary>
    public void Detail(string line)
    {
        lock (_lock)
        {
            _details.Add(line);
            if (_details.Count > 200) _details.RemoveAt(0);
            if (!FullScreen && Verbose && _started) WriteLine(new Line(line, Theme.Dim));
        }
        if (FullScreen && (Verbose || _view == View.Details)) Redraw(false);
    }

    public UiState Snapshot() { lock (_lock) return SnapshotUnlocked(); }

    /// <summary>Handles one typed line. Returns false when the user confirmed quit.</summary>
    public bool Input(string? line)
    {
        bool keepGoing;
        lock (_lock) keepGoing = HandleLocked(line);
        Redraw(full: true);
        return keepGoing;
    }

    private bool HandleLocked(string? line)
    {
        _message = null; _messageIsError = false;
        if (_view == View.Settings && _settings is not null)
        {
            if (!_settings.Handle(line)) { _settings = null; _view = View.Main; _message = "Back to the main screen."; }
            if (!FullScreen) PrintView();
            return true;
        }

        var c = ConsoleCommand.Parse(line);
        if (_quitPending)
        {
            _quitPending = false;
            if (c.Kind == CommandKind.Quit) { _message = "Stopping..."; if (!FullScreen) WriteLine(new Line("Stopping...", Theme.Accent)); return false; }
        }

        switch (c.Kind)
        {
            case CommandKind.None:
                _view = View.Main; break;
            case CommandKind.Cabs: _view = View.Cabs; break;
            case CommandKind.Help: _view = View.Help; break;
            case CommandKind.HelpAdvanced: _view = View.HelpAdvanced; break;
            case CommandKind.Clear: _last = Array.Empty<string>(); _view = View.Main; if (FullScreen) Write("\u001b[2J"); break;
            case CommandKind.Status:
                _view = View.Main;
                var cabs = _src.Cabs();
                _message = $"Running on {_src.Listen()}. {cabs.Count(x => x.Linked)} of {_src.Seats()} seats in use.";
                if (Verbose) _view = View.Details;
                break;
            case CommandKind.Settings:
                if (_src.NewSettingsMenu is null) { _message = "Settings are not available here."; _messageIsError = true; break; }
                _settings = _src.NewSettingsMenu(); _view = View.Settings; break;
            case CommandKind.Details:
                Verbose = c.Arg switch { "on" => true, "off" => false, _ => !Verbose };
                _message = (_src.Command(c) ?? "") is { Length: > 0 } dm ? dm : $"Details {(Verbose ? "on" : "off")}.";
                _view = Verbose ? View.Details : View.Main;
                break;
            case CommandKind.Quit:
                _quitPending = true;
                _message = "Quit? Press 0 (or type quit) again to stop. Anything else cancels.";
                break;
            case CommandKind.Invalid:
                _message = c.Error; _messageIsError = true; break;
            default:
                _message = _src.Command(c); break;
        }
        if (!FullScreen) PrintView();
        return true;
    }

    /// <summary>Line mode: print what the full screen would show for the current view.</summary>
    private void PrintView()
    {
        var s = SnapshotUnlocked();
        var (w, _) = _size();
        var width = Math.Clamp(w - 1, Screens.MinWidth, 100);
        var box = BoxChars.For(Mode);
        IEnumerable<Line> lines = _view switch
        {
            View.Cabs => Screens.CabsPanel(s, box, width),
            View.Help => Screens.Help(false),
            View.HelpAdvanced => Screens.Help(true),
            View.Settings when _settings is not null => _settings.Render(width).Append(new Line(_settings.Hint, Theme.Dim)),
            View.Details => s.Info.Select(i => new Line(i)),
            _ => Array.Empty<Line>(),
        };
        foreach (var l in lines) WriteLine(l);
        if (_message is { } m) WriteLine(new Line(m, _messageIsError ? Theme.Error : Theme.Accent));
        if (_view is View.Cabs or View.Help or View.HelpAdvanced or View.Details) _view = View.Main;
    }

    private UiState SnapshotUnlocked()
    {
        var err = _error is { } e && e.Until > Now() ? e.Text : null;
        return new UiState
        {
            Version = _src.Version, Listen = _src.Listen(), Cabs = _src.Cabs(), Seats = _src.Seats(), Error = err,
            Notices = _notices.ToList(), DetailLines = _details.ToList(), Verbose = Verbose, View = _view,
            Message = _message, MessageIsError = _messageIsError, Settings = _settings,
            Info = _view == View.Details ? _src.Info() : Array.Empty<string>(),
        };
    }

    /// <summary>Full-screen redraw. Only changed lines are written, so there is no flicker.</summary>
    public void Redraw(bool full)
    {
        if (!FullScreen || !_started) return;
        lock (_lock)
        {
            var (w, h) = _size();
            var width = Math.Clamp(w - 1, Screens.MinWidth, 160);
            var height = Math.Clamp(h - 1, 12, 60);
            if ((w, h) != _lastSize) { full = true; _lastSize = (w, h); Write("\u001b[2J"); _last = Array.Empty<string>(); }
            var frame = Screens.Render(SnapshotUnlocked(), Mode, width, height).Select(l => Ansi.Render(l, Mode, width, pad: true)).ToArray();
            var sb = new StringBuilder();
            if (!full) sb.Append(Ansi.SaveCursor);
            for (var i = 0; i < frame.Length; i++)
            {
                if (!full && i < _last.Length && _last[i] == frame[i]) continue;
                sb.Append(Ansi.MoveTo(i + 1, 1)).Append(frame[i]).Append(Ansi.ClearEol);
            }
            if (full) sb.Append(Ansi.MoveTo(frame.Length + 1, 1)).Append(Ansi.ClearBelow).Append(Ansi.Render(new Line("> ", Theme.Accent), Mode, 2));
            else sb.Append(Ansi.RestoreCursor);
            _last = frame;
            Write(sb.ToString());
        }
    }

    /// <summary>Leaves the alternate screen so messages after exit stay visible.</summary>
    public void Stop()
    {
        _timer?.Dispose(); _timer = null;
        lock (_lock)
        {
            if (FullScreen && _started) Write(Ansi.AltScreenOff);
            _started = false;
        }
    }

    public void Dispose() => Stop();

    private void Write(string s) { try { _out.Write(s); _out.Flush(); } catch { } }
    // Line mode never cuts text: the terminal (or log viewer) wraps long lines itself.
    private void WriteLine(Line l) { var (w, _) = _size(); Write(Ansi.Render(l, Mode, FullScreen ? Math.Max(Screens.MinWidth, w - 1) : 4096) + Environment.NewLine); }
}
