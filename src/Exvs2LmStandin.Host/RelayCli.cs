using System.Net;
using Exvs2LmStandin.Config;
using Exvs2LmStandin.Discovery;
using Exvs2LmStandin.Logging;
using Exvs2LmStandin.Relay;

/// <summary>
/// EXPERIMENTAL LM relay modes:
///   relay        local half on the player's LAN (answers discovery, runs the cab links, tunnels LM messages)
///   hub          remote half (runs the LM for every connected relay)
///   relay-token  write a new random token file
/// </summary>
static class RelayCli
{
    public const string Usage = """
        EXPERIMENTAL LM relay (see docs/RELAY.md)

          Exvs2LmStandin.Host relay-token FILE
              Write a new random token to FILE (never printed). Give the same file to the hub.

          Exvs2LmStandin.Host hub --token-file FILE [options]
              --listen IP:PORT       TCP address for relays (default 0.0.0.0:48100)
              --lms-file FILE        named LMs (JSON, see docs/RELAY.md); default one public LM "main"
              --relays-file FILE     one "relayId token [lm1,lm2]" per line, instead of one shared --token-file
                                     (the optional list limits which LMs that relay may list and join)
              --max-relays N         default 64
              --seat-state-file FILE who sits where, kept across hub restarts so playing cabs get their seats
                                     back first (default hub-seats.json in the working folder; "none" = off)
              --lm-serial-file FILE  LM serial to send (never logged)

          Exvs2LmStandin.Host relay --hub HOST[:PORT] --token-file FILE [options]
              --listen IP|auto       LAN IP the cabs use as the LM (default auto)
              --lm ID                named LM to join (default: the hub's default LM)
              --lm-code-file FILE    join code for a private LM (never printed)
              --relay-id NAME        this relay's name at the hub (default: the PC name); shown as
                                     the "home" next to taken seats, so pick a name you don't mind others seeing
              --seats N              1-16 (default 16)
              --seat-conflict keep|replace   second cab on a taken seat: ignore it (default) or take over
              --no-fallback          don't answer cabs locally while the hub is unreachable
              --remote-clock         send clock sync to the hub too (default: answered here)

          Exvs2LmStandin.Host relay list-lms --hub HOST[:PORT] --token-file FILE [--relay-id NAME] [--json]
              The LM browser: public LMs with cabs, free seats and taken seat numbers.
          Exvs2LmStandin.Host relay seats --hub HOST[:PORT] --token-file FILE [--lm ID] [--lm-code-file FILE] [--json]
              Seat map of one LM (default: the hub's default): which seats are taken, by which home, since when.
              --json prints one JSON line (for the launcher): {"v":1,"ok":true,"relayId":..,"lms":[..]}
              or {"v":1,"ok":false,"error":"auth|timeout|unreachable","message":..}. Never contains codes or IPs.

          Both:
              --inject-rtt-ms N      TEST: add N ms of round-trip time to the tunnel
              --inject-jitter-ms N   TEST: plus up to N ms of random extra delay
              --log-dir DIR          log folder (default: the program's folder)
              --verbose              debug lines on the console
          The token can also come from the EXVS2_RELAY_TOKEN environment variable.
        """;

    public static bool IsRelayCommand(string[] args) => args.Length > 0 && args[0] is "relay" or "hub" or "relay-token";

    public static async Task<int> Run(string[] args)
    {
        if (args.Contains("--help") || args.Contains("-h")) { Console.WriteLine(Usage); return 0; }
        try
        {
            return args[0] switch
            {
                "relay-token" => WriteToken(args),
                "hub" => await RunHub(args),
                _ when args.Length > 1 && args[1] == "list-lms" => await ListLms(args, seatsOnly: false),
                _ when args.Length > 1 && args[1] == "seats" => await ListLms(args, seatsOnly: true),
                _ => await RunRelay(args),
            };
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"Can't start: {ex.Message}");
            Console.Error.WriteLine("Run with --help for the options.");
            return 2;
        }
    }

    static string? Opt(string[] a, string name)
    {
        var i = Array.IndexOf(a, name);
        if (i < 0) return null;
        if (i + 1 >= a.Length || a[i + 1].StartsWith("--")) throw new ArgumentException($"{name} needs a value");
        return a[i + 1];
    }

    static int IntOpt(string[] a, string name, int def, int min, int max)
    {
        var v = Opt(a, name);
        if (v is null) return def;
        if (!int.TryParse(v, out var n) || n < min || n > max) throw new ArgumentException($"{name} must be a number from {min} to {max}");
        return n;
    }

    static int WriteToken(string[] a)
    {
        var path = RelaysFile.TokenOutputPath(a);
        if (File.Exists(path)) throw new ArgumentException($"{path} already exists; delete it first if you want a new token");
        File.WriteAllText(path, TunnelCrypto.NewToken() + Environment.NewLine);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Console.WriteLine($"Wrote a new relay token to {path}. Keep it private; copy it to the hub and the relay.");
        return 0;
    }

    static byte[] ReadToken(string[] a)
    {
        var file = Opt(a, "--token-file");
        string? t = file is not null ? File.ReadAllText(file) : Environment.GetEnvironmentVariable("EXVS2_RELAY_TOKEN");
        if (string.IsNullOrWhiteSpace(t)) throw new ArgumentException("no token: use --token-file FILE (make one with relay-token) or set EXVS2_RELAY_TOKEN");
        return TunnelCrypto.TokenBytes(t);
    }

    static (Func<string, byte[]?> Tokens, Func<string, IReadOnlySet<string>?> Allowed) HubTokens(string[] a)
    {
        var relays = Opt(a, "--relays-file");
        if (relays is null) { var shared = ReadToken(a); return (_ => shared, _ => null); }
        var (tokens, allowed) = RelaysFile.Parse(File.ReadAllLines(relays), relays);
        return (id => tokens.TryGetValue(id, out var t) ? t : null, id => allowed.TryGetValue(id, out var l) ? l : null);
    }

    static string? ReadCode(string[] a)
    {
        var f = Opt(a, "--lm-code-file");
        if (f is null) return null;
        var code = File.ReadAllText(f).Trim();
        if (code.Length == 0) throw new ArgumentException("--lm-code-file is empty");
        return code;
    }

    static async Task<int> ListLms(string[] a, bool seatsOnly)
    {
        var hubText = Opt(a, "--hub") ?? throw new ArgumentException("--hub HOST[:PORT] is required");
        var (host, port) = SplitHostPort(hubText);
        var token = ReadToken(a);
        var relayId = Opt(a, "--relay-id") ?? Environment.MachineName;
        var lm = Opt(a, "--lm");
        var json = a.Contains("--json");
        using var cts = new CancellationTokenSource(15_000);
        List<LmListing> list;
        try { list = await RelayNode.ListLmsAsync(host, port, relayId, token, cts.Token, seatsOnly ? new JoinRequest(lm ?? "", ReadCode(a)) : null); }
        catch (Exception ex) when (ex is TunnelAuthException or System.Net.Sockets.SocketException or OperationCanceledException or IOException)
        {
            var why = ex is OperationCanceledException ? "timed out" : ex.Message;
            // --json: one line for the launcher; no host or port in it (the caller knows its own hub).
            if (json) Console.WriteLine(LmBrowser.JsonError(ex is TunnelAuthException ? "auth" : ex is OperationCanceledException ? "timeout" : "unreachable", why));
            else Console.Error.WriteLine($"Can't reach the hub {host}:{port}: {why}");
            return 1;
        }
        if (json) { Console.WriteLine(LmBrowser.Json(list, relayId)); return 0; }
        foreach (var line in seatsOnly ? LmBrowser.SeatMap(list, lm) : LmBrowser.Table(list)) Console.WriteLine(line);
        return 0;
    }

    static (StandinLog Log, Action<string> Info, Action<string> Warn, Action<string> Debug) Logging(string[] a, string family)
    {
        var dir = Opt(a, "--log-dir") ?? AppContext.BaseDirectory;
        var verbose = a.Contains("--verbose");
        var log = new StandinLog(Path.Combine(dir, $"{family}{DateTime.Now:yyyyMMdd-HHmmss}.log"), family, LogLevel.Debug, false, 20L * 1024 * 1024, 10);
        var gate = new object();
        void Con(string level, string s) { lock (gate) Console.WriteLine($"{DateTime.Now:HH:mm:ss} {level}{s}"); }
        return (log,
            s => { log.Event(s); Con("", s); },
            s => { log.Warn(s); Con("WARN  ", s); },
            s => { log.Debug(s); if (verbose) Con("      ", s); });
    }

    static async Task WaitForStop()
    {
        var done = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.TrySetResult(); };
        using var term = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, c => { c.Cancel = true; done.TrySetResult(); });
        await done.Task;
    }

    static async Task<int> RunHub(string[] a)
    {
        var listenText = Opt(a, "--listen") ?? $"0.0.0.0:{RelayDefaults.HubPort}";
        if (!IPEndPoint.TryParse(listenText, out var listen)) throw new ArgumentException($"--listen '{listenText}' is not IP:PORT");
        if (listen.Port == 0) listen.Port = RelayDefaults.HubPort;
        var (tokens, allowedLms) = HubTokens(a);
        var lmsFile = Opt(a, "--lms-file");
        var catalog = lmsFile is null ? LmCatalog.Single() : LmCatalog.Load(lmsFile);
        var serialFile = Opt(a, "--lm-serial-file");
        var serial = serialFile is not null && File.Exists(serialFile) ? File.ReadAllText(serialFile).Trim() : null;
        var (log, info, warn, debug) = Logging(a, "hub-");
        await using var hub = new HubServer(new HubOptions
        {
            Listen = listen,
            TokenFor = tokens,
            AllowedLmsFor = allowedLms,
            Catalog = catalog,
            MaxRelays = IntOpt(a, "--max-relays", 64, 1, 4096),
            InjectRttMs = IntOpt(a, "--inject-rtt-ms", 0, 0, 5000),
            InjectJitterMs = IntOpt(a, "--inject-jitter-ms", 0, 0, 5000),
            Serial = serial,
            SeatStateFile = (Opt(a, "--seat-state-file") ?? "hub-seats.json") is var ssf && ssf.Equals("none", StringComparison.OrdinalIgnoreCase) ? null : Path.GetFullPath(ssf),
            Info = info,
            Debug = debug,
        });
        hub.Start();
        info($"EXVS2 LM relay hub (EXPERIMENTAL) listening on TCP {listen.Address}:{hub.Port}. Stop with Ctrl+C.");
        foreach (var d in catalog.Lms)
            info($"  LM '{d.Id}' ({d.Name}): {(d.Public ? "public" : "private, join code")}, up to {d.MaxCabs} cabs{(d.Sharing == LmSharing.SharedExperimental ? ", SHARED (experimental)" : "")}{(d.Id == catalog.DefaultId ? ", default" : "")}");
        if (a.Contains("--inject-rtt-ms")) warn($"TEST: adding {IntOpt(a, "--inject-rtt-ms", 0, 0, 5000)} ms round trip");
        await WaitForStop();
        info("hub stopped");
        log.Dispose();
        return 0;
    }

    static async Task<int> RunRelay(string[] a)
    {
        var hubText = Opt(a, "--hub") ?? throw new ArgumentException("--hub HOST[:PORT] is required");
        var (host, port) = SplitHostPort(hubText);
        var token = ReadToken(a);
        var listenText = Opt(a, "--listen") ?? "auto";
        IPAddress lan;
        if (listenText.Equals("auto", StringComparison.OrdinalIgnoreCase))
            lan = LanAddress.PickPrimary() ?? throw new ArgumentException("no LAN address found; use --listen with this PC's LAN IP");
        else if (!IPAddress.TryParse(listenText, out lan!) || lan.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            throw new ArgumentException($"--listen '{listenText}' is not an IPv4 address");
        // Same per-IP lock as the stand-in: a relay and a stand-in on one IP would share the ports silently.
        FileStream instanceLock;
        try
        {
            instanceLock = new FileStream(Path.Combine(Path.GetTempPath(), Exvs2LmStandin.Cli.FriendlyText.InstanceLockName(lan.ToString()) + ".lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            Console.Error.WriteLine($"Can't start: a stand-in LM or relay is already running on {lan}. Close it first.");
            return 2;
        }
        using var _lock = instanceLock;
        var (log, info, warn, debug) = Logging(a, "relay-");
        var inject = IntOpt(a, "--inject-rtt-ms", 0, 0, 5000);
        await using var relay = new RelayNode(new RelayOptions
        {
            LanIp = lan,
            HubHost = host,
            HubPort = port,
            RelayId = Opt(a, "--relay-id") ?? Environment.MachineName,
            Token = token,
            Seats = IntOpt(a, "--seats", 16, 1, 16),
            Lm = Opt(a, "--lm"),
            LmCode = ReadCode(a),
            SeatConflict = Exvs2LmStandin.Session.SeatGuard.Parse(Opt(a, "--seat-conflict")),
            LocalFallback = !a.Contains("--no-fallback"),
            LocalClock = !a.Contains("--remote-clock"),
            InjectRttMs = inject,
            InjectJitterMs = IntOpt(a, "--inject-jitter-ms", 0, 0, 5000),
            Info = info,
            Warn = warn,
            Debug = debug,
        });
        try { relay.Start(); }
        catch (System.Net.Sockets.SocketException ex)
        {
            Console.Error.WriteLine($"Can't start: {lan} ports 48000/49000 not available ({ex.SocketErrorCode}). Is a stand-in or real LM running on this PC?");
            return 2;
        }
        info($"EXVS2 LM relay (EXPERIMENTAL) ready on {lan}, hub {host}:{port}, LM {(Opt(a, "--lm") is { } l ? $"'{l}'" : "(hub default)")}. Start your game now. Stop with Ctrl+C.");
        if (inject > 0) warn($"TEST: adding {inject} ms round trip to the hub");
        await WaitForStop();
        info("relay stopped");
        log.Dispose();
        return 0;
    }

    static (string Host, int Port) SplitHostPort(string s)
    {
        var i = s.LastIndexOf(':');
        if (i > 0 && int.TryParse(s[(i + 1)..], out var p) && p is > 0 and < 65536) return (s[..i], p);
        return (s, RelayDefaults.HubPort);
    }
}
