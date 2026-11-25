using System.Net;
using Exvs2LmStandin.Discovery;
using Exvs2LmStandin.Lm;
using Exvs2LmStandin.Logging;
using Exvs2LmStandin.Relay;
using Exvs2LmStandin.Replays;

/// <summary>
/// Watch-only LM (EXV-51, research prototype). Starts a local-only stand-in that answers discovery
/// and boot, offers one replay (ULG 24 role 2) after a cab comes up, and serves it if the cab asks.
/// It does not start a hub, matchmaking or a rental timer of its own. The cab still has to reach
/// the game's Replay menu; this does not skip those screens.
/// </summary>
static class ReplayWatchCli
{
    public static bool IsCommand(string[] args) => args.Length > 0 && args[0] is "replay-watch";

    public const string Usage = """
        Usage: Exvs2LmStandin.Host replay-watch --file REPLAY.bin --listen IP [options]

        Starts a stripped local LM that only answers cab discovery and boot, and offers one
        replay. Use this from the Client later (a Play button on the Replays page). For a live
        test, start the Client's card server as usual, then this, then one cab.

          --file PATH            the replay .bin (or an svd1 body) to offer
          --listen IP            IPv4 the cab can reach (this PC's LAN address, or an address
                                 on a loopback adapter). A plain 127.x address is unproven:
                                 cabs find the LM by UDP broadcast, and the official LM
                                 refuses 127.x because no adapter owns it.
          --allow-cab IP[,IP...] only answer these cabs (recommended for a one-cab watch)
          --game-folder DIR      folder that receives 29/replay_store with only this replay
                                 (default: a fresh temp folder)
          --offer-ms N           wait after the cab's session is up before offering (default 5000)
          --seats N              1-16 (default 1)
          --lm-free-play 0|1     default 1, so you can reach the menu without spending credits
          --lm-time-rental 0|1   default 0 (time rental is not required to watch)
          --log-dir DIR          log folder (default: the program's folder)
          --headless             no extra prompts

        The game still shows its own Replay > Local list. Offering a single entry is the
        non-hook way to make the chosen match the only one there, once the cab has the file
        (by pulling the offer, or — later, in the Client — by writing it into the cab folder).
        """;

    public static async Task<int> Run(string[] args)
    {
        if (args.Length >= 2 && args[1] is "-h" or "--help") { Console.WriteLine(Usage); return 0; }
        try
        {
            string? Opt(string name)
            {
                for (var i = 1; i < args.Length - 1; i++) if (args[i] == name) return args[i + 1];
                return null;
            }
            int IntOpt(string name, int def, int lo, int hi)
            {
                var s = Opt(name);
                if (s is null) return def;
                if (!int.TryParse(s, out var n) || n < lo || n > hi) throw new ArgumentException($"{name} must be {lo}..{hi}");
                return n;
            }

            var file = Opt("--file") ?? throw new ArgumentException("--file PATH is required");
            if (!File.Exists(file)) throw new ArgumentException($"replay file not found: {file}");
            var listenText = Opt("--listen") ?? throw new ArgumentException("--listen IP is required");
            if (!IPAddress.TryParse(listenText, out var lan) || lan.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                throw new ArgumentException("--listen must be an IPv4 address");

            var gameFolder = Opt("--game-folder") ?? WatchStore.NewTempFolder();
            var prepared = WatchStore.Prepare(gameFolder, file);
            var offerMs = IntOpt("--offer-ms", ReplayWatch.DefaultOfferAfterMs, 0, 60_000);
            var seats = IntOpt("--seats", 1, 1, 16);
            var freePlay = IntOpt("--lm-free-play", 1, 0, 1);
            var timeRental = IntOpt("--lm-time-rental", 0, 0, 1);
            var allow = Opt("--allow-cab");
            var logDir = Opt("--log-dir") ?? AppContext.BaseDirectory;
            Directory.CreateDirectory(logDir);
            var log = new StandinLog(Path.Combine(logDir, "replay-watch" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log"), "replay-watch", LogLevel.Info, false, 20L * 1024 * 1024, 10);
            void info(string s) { Console.WriteLine(s); log.Always(s); }
            void warn(string s) { Console.Error.WriteLine(s); log.Warn(s); }

            var settings = new LmBootSettings();
            settings.Group(0).FreePlay = freePlay;
            settings.Group(0).TimeRental = timeRental;
            settings.Group(0).ConnectionNum = seats;
            settings.TotalConnectionNum = seats;

            await using var relay = new RelayNode(new RelayOptions
            {
                LanIp = lan,
                HubHost = "",
                RelayId = "replay-watch",
                Discovery = true,
                Seats = seats,
                LmSettings = settings,
                LocalFallback = true,
                ReplayFolder = gameFolder,
                WatchReplayBody = prepared.Body,
                WatchOfferAfterMs = offerMs,
                AllowedCabs = allow is { } a ? CabAllowList.Parse(a) : new CabAllowList(),
                Info = info,
                Warn = warn,
                Debug = _ => { },
            });
            try { relay.Start(); }
            catch (System.Net.Sockets.SocketException ex)
            {
                Console.Error.WriteLine($"Can't start: {lan} ports 48000/49000 not available ({ex.SocketErrorCode}). Is another LM running on this address?");
                log.Dispose();
                return 2;
            }

            info($"Watch-only LM ready on {lan}. Offering {prepared.FileName} ({prepared.Size} B) from {Path.Combine(gameFolder, ReplayStoreWriter.RelativeDir)}.");
            info("Start one cab pointed at this address. After it boots, use free play (if needed), then the game's Replay > Local menu and play the single entry.");
            info("This does not skip the game's menus, and it does not start matchmaking. Stop with Ctrl+C.");
            if (IPAddress.IsLoopback(lan))
                warn("Listen is a loopback address: the cab may not hear discovery broadcasts. Prefer the cab's LAN address or a loopback-adapter address.");

            var stop = new TaskCompletionSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.TrySetResult(); };
            await stop.Task;
            info("watch-only LM stopped");
            log.Dispose();
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Svd1Exception)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine();
            Console.Error.WriteLine(Usage);
            return 2;
        }
    }
}
