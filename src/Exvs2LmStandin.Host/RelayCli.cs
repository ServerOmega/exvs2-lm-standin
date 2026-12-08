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
public static class RelayCli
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
              --max-pending N        sign-ins in progress at once, all addresses (default 128)
              --max-pending-per-ip N sign-ins in progress at once from one address (default 8)
              --connects-per-ip N    new connections per address per minute (default 60; 0 = no limit)
              --log-full-ips         log whole remote addresses (default: public ones masked to a.b.x.x)
              --seat-state-file FILE who sits where, kept across hub restarts so playing cabs get their seats
                                     back first (default hub-seats.json in the working folder; "none" = off)
              --lm-serial-file FILE  LM serial to send (never logged)
              --control-token-file FILE  turns on web seat changes: the card server connects with this token
                                     (make it with relay-token; it must differ from the relay token)
              --seat-hold-s N        after a web seat change, keep that seat for the relay N s (default 120)
              --card-signin FILE     players may join with their card instead of the token (JSON, docs/CARD-SIGNIN.md):
                                     {"issuers":[{"iss":"srv-a","publicKey":"..."},{"url":"http://127.0.0.1:28080/hub/pass-key"}],
                                      "maxCabsPerCard":2,"maxCardsPerIp":4,"maxCardRelays":32,"bannedCards":[]}
              --hub-key-file FILE    the hub's identity key for card sign-in (made on first start, owner-only;
                                     default hub-identity.key next to the --card-signin file)

          Exvs2LmStandin.Host relay --hub HOST[:PORT] --token-file FILE [options]
              --listen IP|auto       LAN IP the cabs use as the LM (default auto)
              --lm ID                named LM to join (default: the hub's default LM)
              --lm-code-file FILE    join code for a private LM (never printed)
              --relay-id NAME        this relay's name at the hub (default: the PC name); shown as
                                     the "home" next to taken seats, so pick a name you don't mind others seeing
              --seats N              1-16 (default 16)
              --idle-s N             drop a cab after N s with no packets (default 15); its seat is held
                                     60 s for the same cab, then freed
              --seat-conflict keep|replace   second cab on a taken seat: ignore it (default) or take over
              --no-fallback          don't answer cabs locally while the hub is unreachable
              --lm-settings-file FILE  LM settings the local fallback sends at cab boot (JSON, the "lmSettings"
                                     object from standin.json; docs/PROTOCOL.md §5). Hub LMs use "lmSettings" in --lms-file
              --lm-peer-sync on|off  store terminal sync like the official LM (peer list to every cab, live
                                     terminal table, cab-left notice); default on. Off sends the one-cab replies (da595d9). Overrides the settings file
              --lan-matching on|off  EXPERIMENTAL, reserved for in-store (LAN) matching; no effect yet (the clock
                                     mesh comes with --lm-peer-sync). Default off. Overrides the settings file
              --lm-live-monitor on|off  answer a cab's live-monitor check (ULG 27) with the id 28 broadcast like the
                                     official LM. Default on. Overrides the settings file
              --remote-clock         send clock sync to the hub too (default: answered here)
              --allow-seat-change    let the web UI (through the hub) change this cab's terminal number;
                                     off by default. Only the terminal number, only while the cab is closed,
                                     backup first (testmode_pcb.json.bak-seat-*)
              --no-seat-change       force it off (overrides the config file)
              --pcb-config PATH      the cab's 29\testmode_pcb.json, or its game folder
              --relay-config FILE    JSON {"allowSeatChange":true,"pcbConfigPath":"...","pairCodeFile":"..."}; flags win
              --seat-pair-code-file FILE  this relay's pair code (made on first start; default seat-pair.code
                                     next to the token file). Enter it on the web page when pairing your card
              --link-status-file FILE  write connection/quality badges for the card server player list
                                     (default: relay-link.json next to --token-file, or the working folder)


          Exvs2LmStandin.Host relay list-lms --hub HOST[:PORT] --token-file FILE [--relay-id NAME] [--json]
              The LM browser: public LMs with cabs, free seats and taken seat numbers.
          Exvs2LmStandin.Host relay seats --hub HOST[:PORT] --token-file FILE [--lm ID] [--lm-code-file FILE] [--json]
              Seat map of one LM (default: the hub's default): which seats are taken, by which home, since when.
              --json prints one JSON line (for the launcher): {"v":1,"ok":true,"relayId":..,"lms":[..]}
              or {"v":1,"ok":false,"error":"auth|timeout|unreachable","message":..}. Never contains codes or IPs.

          Exvs2LmStandin.Host relay seat-control --hub HOST[:PORT] --control-token-file FILE --target RELAY
                                 (--status | --lm ID --set SEAT) [--pair-code-file FILE] [--json]
              For the card server: ask RELAY (by its --relay-id) for its cab's seat, or set it. --json prints one
              line {"v":1,"ok":..,"status":..,"message":..,"cabSeat":..,..}. Never contains tokens, paths or IPs.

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
                _ when args.Length > 1 && args[1] == "seat-control" => await SeatControl(args),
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

    static async Task<int> SeatControl(string[] a)
    {
        var hubText = Opt(a, "--hub") ?? throw new ArgumentException("--hub HOST[:PORT] is required");
        var (host, port) = SplitHostPort(hubText);
        var tf = Opt(a, "--control-token-file") ?? throw new ArgumentException("--control-token-file FILE is required");
        var token = TunnelCrypto.TokenBytes(File.ReadAllText(tf));
        var target = Opt(a, "--target") ?? throw new ArgumentException("--target RELAY is required");
        var status = a.Contains("--status");
        var setText = Opt(a, "--set");
        if (status == (setText is not null)) throw new ArgumentException("give exactly one of --status or --set SEAT");
        int? seat = null;
        if (setText is not null) { if (!int.TryParse(setText, out var n) || n is < 1 or > 16) throw new ArgumentException("--set must be 1-16"); seat = n; }
        var lm = Opt(a, "--lm");
        var code = Opt(a, "--pair-code-file") is { } pcf ? File.ReadAllText(pcf).Trim() : null;
        if (!status && lm is null) throw new ArgumentException("--set needs --lm ID (the LM the web showed)");
        var json = a.Contains("--json");
        using var cts = new CancellationTokenSource(15_000);
        SeatControlResult r;
        try { r = await RelayNode.SeatControlAsync(host, port, token, new SeatControlRequest(status ? "status" : "set", target, lm, seat, code), cts.Token); }
        catch (Exception ex) when (ex is TunnelAuthException or System.Net.Sockets.SocketException or OperationCanceledException or IOException)
        {
            var why = ex is OperationCanceledException ? "timed out" : ex.Message;
            if (json) Console.WriteLine(LmBrowser.JsonError(ex is TunnelAuthException ? "auth" : ex is OperationCanceledException ? "timeout" : "unreachable", why));
            else Console.Error.WriteLine($"Can't reach the hub {host}:{port}: {why}");
            return 1;
        }
        if (json)
        {
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
            {
                v = 1, ok = r.Ok, status = r.Status, message = r.Message, relayLm = r.RelayLm, allow = r.Allow,
                configured = r.Configured, cabSeat = r.CabSeat, cabRunning = r.CabRunning, holdSeconds = r.HoldSeconds,
            }));
        }
        else Console.WriteLine($"{r.Status}: {r.Message}{(r.CabSeat is int cs ? $" (cab seat {cs})" : "")}");
        return r.Ok ? 0 : 3;
    }

    /// <summary>Relay seat-change settings: --relay-config JSON, then --allow-seat-change / --no-seat-change / --pcb-config.</summary>
    internal static Exvs2LmStandin.Seat.SeatChangeOptions SeatOptions(string[] a)
    {
        string? json = null;
        if (Opt(a, "--relay-config") is { } cf)
        {
            if (!File.Exists(cf)) throw new ArgumentException($"--relay-config {cf} not found");
            json = File.ReadAllText(cf);
        }
        bool? allow = a.Contains("--no-seat-change") ? false : a.Contains("--allow-seat-change") ? true : null;
        Exvs2LmStandin.Seat.SeatChangeOptions o;
        try { o = Exvs2LmStandin.Seat.SeatChangeOptions.From(json, allow, Opt(a, "--pcb-config")); }
        catch (System.Text.Json.JsonException) { throw new ArgumentException("--relay-config is not valid JSON"); }
        if (!o.AllowSeatChange) return o;
        var tokenDir = Opt(a, "--token-file") is { } tf ? Path.GetDirectoryName(Path.GetFullPath(tf)) : null;
        var codeFile = Opt(a, "--seat-pair-code-file") ?? o.PairCodeFile ?? Path.Combine(tokenDir ?? Environment.CurrentDirectory, "seat-pair.code");
        return o.WithPairCode(Exvs2LmStandin.Seat.SeatPairCode.LoadOrCreate(codeFile));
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
        byte[]? controlToken = null;
        if (Opt(a, "--control-token-file") is { } ctf)
        {
            controlToken = TunnelCrypto.TokenBytes(File.ReadAllText(ctf));
            var probe = tokens(HubServer.ControlId + "-probe");
            if (probe is not null && probe.AsSpan().SequenceEqual(controlToken)) throw new ArgumentException("--control-token-file must be a different token from the relay token (make one with relay-token)");
        }
        var lmsFile = Opt(a, "--lms-file");
        var catalog = lmsFile is null ? LmCatalog.Single() : LmCatalog.Load(lmsFile);
        var serialFile = Opt(a, "--lm-serial-file");
        var serial = serialFile is not null && File.Exists(serialFile) ? File.ReadAllText(serialFile).Trim() : null;
        var (log, info, warn, debug) = Logging(a, "hub-");
        using var cardStop = new CancellationTokenSource();
        var card = CardSigninCli.FromArgs(Opt(a, "--card-signin"), Opt(a, "--hub-key-file"), info, warn, cardStop.Token);
        await using var hub = new HubServer(new HubOptions
        {
            Card = card,
            Listen = listen,
            TokenFor = tokens,
            AllowedLmsFor = allowedLms,
            Catalog = catalog,
            MaxRelays = IntOpt(a, "--max-relays", 64, 1, 4096),
            MaxPendingHandshakes = IntOpt(a, "--max-pending", 128, 1, 4096),
            MaxPendingPerIp = IntOpt(a, "--max-pending-per-ip", 8, 1, 1024),
            ConnectsPerIpPerMinute = IntOpt(a, "--connects-per-ip", 60, 0, 100_000),
            LogFullAddresses = a.Contains("--log-full-ips"),
            InjectRttMs = IntOpt(a, "--inject-rtt-ms", 0, 0, 5000),
            InjectJitterMs = IntOpt(a, "--inject-jitter-ms", 0, 0, 5000),
            Serial = serial,
            ControlToken = controlToken,
            SeatChangeHoldMs = IntOpt(a, "--seat-hold-s", 120, 0, 3600) * 1000,
            SeatStateFile = (Opt(a, "--seat-state-file") ?? "hub-seats.json") is var ssf && ssf.Equals("none", StringComparison.OrdinalIgnoreCase) ? null : Path.GetFullPath(ssf),
            Info = info,
            Debug = debug,
        });
        hub.Start();
        info($"EXVS2 LM relay hub (EXPERIMENTAL) listening on TCP {listen.Address}:{hub.Port}. Stop with Ctrl+C.");
        foreach (var d in catalog.Lms)
        {
            info($"  LM '{d.Id}' ({d.Name}): {(d.Public ? "public" : "private, join code")}, up to {d.MaxCabs} cabs{(d.Sharing == LmSharing.SharedExperimental ? ", SHARED (experimental)" : "")}{(d.Id == catalog.DefaultId ? ", default" : "")}");
            info($"    LM settings sent at cab boot: {(d.LmSettings ?? new Exvs2LmStandin.Lm.LmBootSettings()).Summary()}");
            if (d.LmSettings?.Raw is { Count: > 0 }) warn($"LM '{d.Id}': lmSettings.raw writes UNVERIFIED bytes; cabs may misbehave");
        }
        if (card is null) info("  card sign-in: off (no --card-signin)");
        info(controlToken is null ? "  web seat changes: off (no --control-token-file)" : $"  web seat changes: on (seat held {IntOpt(a, "--seat-hold-s", 120, 0, 3600)} s after a change)");
        if (a.Contains("--inject-rtt-ms")) warn($"TEST: adding {IntOpt(a, "--inject-rtt-ms", 0, 0, 5000)} ms round trip");
        await WaitForStop();
        info("hub stopped");
        log.Dispose();
        return 0;
    }

    static Exvs2LmStandin.Lm.LmBootSettings? ReadLmSettings(string? file)
    {
        if (file is null) return null;
        Exvs2LmStandin.Lm.LmBootSettings? s;
        try
        {
            s = System.Text.Json.JsonSerializer.Deserialize<Exvs2LmStandin.Lm.LmBootSettings>(File.ReadAllText(file), new System.Text.Json.JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true, UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
                ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true,
            });
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException) { throw new ArgumentException($"--lm-settings-file {file}: {ex.Message}"); }
        if (s is null) return null;
        if (s.Validate() is { Count: > 0 } errs) throw new ArgumentException($"--lm-settings-file {file}: " + string.Join("; ", errs));
        return s.IsEmpty ? null : s;
    }

    /// <summary>--lm-settings-file plus --lm-peer-sync / --lan-matching (the flags win).</summary>
    static Exvs2LmStandin.Lm.LmBootSettings? RelayLmSettings(string[] a)
    {
        var s = ReadLmSettings(Opt(a, "--lm-settings-file"));
        bool? Flag(string name)
        {
            if (Opt(a, name) is not { } v) return null;
            return v.Trim().ToLowerInvariant() switch
            {
                "on" or "true" or "1" or "yes" => true,
                "off" or "false" or "0" or "no" => false,
                _ => throw new ArgumentException($"{name}: '{v}' must be on or off"),
            };
        }
        if (Flag("--lm-peer-sync") is bool ps) (s ??= new()).PeerSync = ps;
        if (Flag("--lan-matching") is bool lan) (s ??= new()).LanMatching = lan;
        if (Flag("--lm-live-monitor") is bool lmon) (s ??= new()).LiveMonitor = lmon;
        if (Flag("--lm-keep-names") is bool lkn) (s ??= new()).KeepNamesOnLeave = lkn;
        return s is { IsEmpty: false } ? s : null;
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
        var seatOpts = SeatOptions(a);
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
            IdleSeconds = IntOpt(a, "--idle-s", RelayDefaults.IdleSeconds, 1, 3600),
            Lm = Opt(a, "--lm"),
            LmCode = ReadCode(a),
            SeatConflict = Exvs2LmStandin.Session.SeatGuard.Parse(Opt(a, "--seat-conflict")),
            LocalFallback = !a.Contains("--no-fallback"),
            LmSettings = RelayLmSettings(a),
            LocalClock = !a.Contains("--remote-clock"),
            SeatChange = seatOpts,
            InjectRttMs = inject,
            InjectJitterMs = IntOpt(a, "--inject-jitter-ms", 0, 0, 5000),
            LinkStatusFile = Opt(a, "--link-status-file")
                ?? Path.Combine(
                    Opt(a, "--token-file") is { } tf ? (Path.GetDirectoryName(Path.GetFullPath(tf)) ?? Directory.GetCurrentDirectory())
                        : Directory.GetCurrentDirectory(),
                    "relay-link.json"),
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
        var idle = IntOpt(a, "--idle-s", RelayDefaults.IdleSeconds, 1, 3600);
        info($"EXVS2 LM relay (EXPERIMENTAL) ready on {lan}, hub {host}:{port}, LM {(Opt(a, "--lm") is { } l ? $"'{l}'" : "(hub default)")}. Cabs with no packets for {idle} s are dropped (seat held {RelayDefaults.SeatHoldMs / 1000} s for the same cab). Start your game now. Stop with Ctrl+C.");
        if (Opt(a, "--lm-settings-file") is not null)
            info($"Local fallback LM settings at cab boot: {(RelayLmSettings(a) ?? new()).Summary()} (the hub's LM sends its own while connected)");
        else if (RelayLmSettings(a) is { } flags)
            info($"Local LM: {flags.Summary()}");
        if (inject > 0) warn($"TEST: adding {inject} ms round trip to the hub");
        info(SeatStatusLine(relay.SeatChanger));
        await WaitForStop();
        info("relay stopped");
        log.Dispose();
        return 0;
    }

    static string SeatStatusLine(Exvs2LmStandin.Seat.SeatChanger c)
    {
        if (!c.Options.AllowSeatChange) return "web seat change: off (--allow-seat-change to let the web UI set this cab's terminal number)";
        var pair = c.Options.PairCode is { } pc ? $". Pair code for the web page: {Exvs2LmStandin.Seat.SeatPairCode.Show(pc)}" : "";
        if (c.PcbFile is null) return "web seat change: ON but no --pcb-config: requests will be refused (not configured)" + pair;
        var st = c.Status();
        return (st.Configured ? $"web seat change: ON for {c.PcbFile} (cab is set to seat {st.CabSeat})" : $"web seat change: ON but {c.PcbFile}: {st.Message}") + pair;
    }

    static (string Host, int Port) SplitHostPort(string s)
    {
        var i = s.LastIndexOf(':');
        if (i > 0 && int.TryParse(s[(i + 1)..], out var p) && p is > 0 and < 65536) return (s[..i], p);
        return (s, RelayDefaults.HubPort);
    }
}
