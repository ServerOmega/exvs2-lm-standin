using System.Globalization;

namespace Exvs2LmStandin.Config;

/// <summary>Command-line options. Anything given here overrides standin.json.</summary>
public static class CommandLine
{
    /// <summary>Finds <c>--config PATH</c> (or null).</summary>
    public static string? ConfigPath(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count - 1; i++)
            if (args[i] == "--config") return args[i + 1];
        return null;
    }

    /// <summary>Command-line options that set each config key (for "the command line overrides this").</summary>
    public static readonly IReadOnlyDictionary<string, string[]> OptionsForKey = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["listen"] = new[] { "--listen" }, ["seats"] = new[] { "--seats" }, ["discoveryPort"] = new[] { "--port", "--discovery-port" },
        ["sessionPort"] = new[] { "--session-port" }, ["announceIntervalMs"] = new[] { "--announce-ms" }, ["group"] = new[] { "--group" },
        ["sessionMode"] = new[] { "--session-mode" }, ["lmSerialFile"] = new[] { "--lm-serial-file" }, ["allowCabs"] = new[] { "--allow-cab" }, ["seatConflict"] = new[] { "--seat-conflict" },
        ["logDir"] = new[] { "--log-dir", "--log" }, ["logLevel"] = new[] { "--log-level" }, ["rawPackets"] = new[] { "--raw", "--no-raw" },
        ["logMaxSizeMb"] = new[] { "--log-max-mb" }, ["logMaxFiles"] = new[] { "--log-max-files" }, ["headless"] = new[] { "--headless", "--interactive" },
        ["consoleColors"] = new[] { "--no-color", "--no-colors" }, ["verbose"] = new[] { "--verbose", "--details" },
        ["lmSettings"] = new[] { "--lm-total-connections", "--lm-connection-num", "--lm-battle-mode", "--lm-cpu-mode", "--lm-training-mode", "--lm-free-play", "--lm-time-rental", "--lm-peer-sync", "--lan-matching", "--lm-live-monitor", "--lm-keep-names" },
    };

    /// <summary>True when <paramref name="args"/> sets <paramref name="key"/>.</summary>
    public static bool Overrides(IReadOnlyList<string> args, string key) =>
        OptionsForKey.TryGetValue(key, out var opts) && args.Any(a => opts.Contains(a));

    public static bool WantsHelp(IReadOnlyList<string> args) => args.Any(a => a is "-h" or "--help" or "/?");

    /// <summary>Applies overrides to <paramref name="c"/>; returns errors (unknown option, bad number, missing value).</summary>
    public static List<string> Apply(StandinConfig c, IReadOnlyList<string> args)
    {
        var errors = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            string? Next()
            {
                if (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) return args[++i];
                errors.Add($"{a}: missing value");
                return null;
            }
            bool? OnOff()
            {
                var v = Next();
                switch (v?.Trim().ToLowerInvariant())
                {
                    case null: return null;
                    case "on" or "true" or "yes" or "1": return true;
                    case "off" or "false" or "no" or "0": return false;
                    default: errors.Add($"{a}: '{v}' must be on or off"); return null;
                }
            }
            int? Int() { var v = Next(); if (v is null) return null; if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return n; errors.Add($"{a}: '{v}' is not a whole number"); return null; }

            switch (a)
            {
                case "--config": Next(); break;
                case "--listen": if (Next() is { } l) c.Listen = l; break;
                case "--port": case "--discovery-port": if (Int() is { } dp) c.DiscoveryPort = dp; break;
                case "--seats": if (Int() is { } s) c.Seats = s; break;
                case "--session-port": if (Int() is { } sp) c.SessionPort = sp; break;
                case "--announce-ms": if (Int() is { } am) c.AnnounceIntervalMs = am; break;
                case "--group":
                    if (Next() is { } g) { if (uint.TryParse(g, NumberStyles.Integer, CultureInfo.InvariantCulture, out var gv)) c.Group = gv; else errors.Add($"--group: '{g}' is not a whole number"); }
                    break;
                case "--session-mode": if (Next() is { } sm) c.SessionMode = sm.ToLowerInvariant(); break;
                case "--lm-serial-file": if (Next() is { } sf) c.LmSerialFile = sf; break;
                case "--allow-cab":
                    if (Next() is { } ac) c.AllowCabs = ac.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                    break;
                case "--seat-conflict": if (Next() is { } sc) c.SeatConflict = sc.ToLowerInvariant(); break;
                case "--log": if (Next() is { } lf) c.LogFile = lf; break;
                case "--log-dir": if (Next() is { } ld) c.LogDir = ld; break;
                case "--log-level": if (Next() is { } lv) c.LogLevel = lv.ToLowerInvariant(); break;
                case "--raw": c.RawPackets = true; break;
                case "--no-raw": c.RawPackets = false; break;
                case "--log-max-mb": if (Int() is { } mb) c.LogMaxSizeMb = mb; break;
                case "--log-max-files": if (Int() is { } mf) c.LogMaxFiles = mf; break;
                case "--headless": c.Headless = true; break;
                case "--no-color": case "--no-colors": c.ConsoleColors = false; break;
                case "--interactive": c.Headless = false; break;
                case "--verbose": case "--details": c.Verbose = true; break;
                case "--tick-ms":
                    if (Next() is { } t) { if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var tv)) c.TickMs = tv; else errors.Add($"--tick-ms: '{t}' is not a number"); }
                    break;
                case "--lm-total-connections": if (Int() is { } tc) (c.LmSettings ??= new()).TotalConnectionNum = tc; break;
                case "--lm-connection-num": if (Int() is { } cn) (c.LmSettings ??= new()).Group(0).ConnectionNum = cn; break;
                case "--lm-battle-mode": if (Int() is { } bm) (c.LmSettings ??= new()).Group(0).BattleMode = bm; break;
                case "--lm-cpu-mode": if (Int() is { } cm) (c.LmSettings ??= new()).Group(0).CpuMode = cm; break;
                case "--lm-training-mode": if (Int() is { } tm) (c.LmSettings ??= new()).Group(0).TrainingMode = tm; break;
                case "--lm-free-play": if (Int() is { } fp) (c.LmSettings ??= new()).Group(0).FreePlay = fp; break;
                case "--lm-time-rental": if (Int() is { } trn) (c.LmSettings ??= new()).Group(0).TimeRental = trn; break;
                case "--lm-peer-sync": if (OnOff() is bool ps) (c.LmSettings ??= new()).PeerSync = ps; break;
                case "--lan-matching": if (OnOff() is bool lan) (c.LmSettings ??= new()).LanMatching = lan; break;
                case "--lm-live-monitor": if (OnOff() is bool lmon) (c.LmSettings ??= new()).LiveMonitor = lmon; break;
                case "--lm-keep-names": if (OnOff() is bool lkn) (c.LmSettings ??= new()).KeepNamesOnLeave = lkn; break;
                case "--no-respond": c.Respond = false; break;
                case "--no-session-request": c.SessionRequestOnHello = false; break;
                case "--session-request-on-hello": c.SessionRequestOnHello = true; break;
                case "--periodic-control": c.PeriodicControl = true; break;
                case "-h": case "--help": case "/?": break;
                default: errors.Add($"unknown option '{a}' (see --help)"); break;
            }
        }

        return errors;
    }

    public const string Usage = """
        Usage: Exvs2LmStandin.Host [options]
          --config PATH            settings file (default: standin.json next to the exe)
          --verbose                show technical details on the console ("verbose": true)
          --listen IP|auto         IPv4 to bind; auto = this PC's primary LAN IPv4
          --seats N                1-16
          --port N                 discovery base port (default 49000)
          --session-port N         LM session port (default 48000)
          --announce-ms N          announce interval, 0 = off
          --group N                LM group (fallback until a cab announces its own)
          --session-mode respond|off
          --lm-serial-file PATH    file holding the LM serial (never logged)
          --allow-cab IP[,IP...]   only serve these cabs
          --seat-conflict keep|replace  second cab on a taken seat: ignore it (default) or let it take over
          --log FILE               exact log file (rotates to FILE.1.log, ...)
          --log-dir DIR            log folder (default: exe folder)
          --log-level error|warn|info|debug
          --raw / --no-raw         raw packet hex logging on/off
          --log-max-mb N           rotate at N MB
          --log-max-files N        keep N log files
          --headless               no command prompt (hidden/background runs)
          --interactive            force the command prompt even if the file says headless
          --no-color               plain text screen (no colours, no full-screen menu)
        LM settings sent to cabs at boot (override "lmSettings"; restart + cab reboot; docs/PROTOCOL.md §5):
          --lm-free-play 0|1       group 0 free play
          --lm-time-rental 0|1     group 0 time rental (CREDIT MODE SELECT; default 1 = on)
          --lm-battle-mode 0-6     group 0 battle mode (0 = online; keep 0 for online play)
          --lm-cpu-mode 0|1        group 0 CPU mode
          --lm-training-mode 0-2   group 0 training mode
          --lm-connection-num N    group 0 cab count, 1-16
          --lm-total-connections N totalConnectionNum, 1-16
          --lm-peer-sync on|off    store terminal sync like the official LM: peer list to every cab, live
                                   terminal table, cab-left notice, clock mesh (default on; "lmSettings.peerSync"). Off sends the one-cab replies
          --lan-matching on|off    EXPERIMENTAL, reserved for in-store (LAN) matching; no effect yet, the clock mesh comes with peer sync (default off; "lmSettings.lanMatching").
          --lm-live-monitor on|off Answer the cab's live-monitor check (ULG 27) with the id 28 broadcast like the official LM (default on; "lmSettings.liveMonitor").
          --lm-keep-names on|off   Keep a player's name when a cab leaves its seat but plays on (free play that never ends: after a loss or a dropped match). Default off, like the official LM ("lmSettings.keepNamesOnLeave").
                                   Use with --lm-battle-mode 1-6
        Advanced: --tick-ms N, --no-respond, --session-request-on-hello, --periodic-control
        Command-line options override standin.json.
        Other commands: replay-watch --help  (watch-only LM, EXV-51; no hub or matchmaking)
        """;
}
