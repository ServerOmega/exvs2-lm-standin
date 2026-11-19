using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json.Serialization;

namespace Exvs2LmStandin.Seat;

/// <summary>Relay settings for "let my matchmaking server change my terminal number". Off unless turned on.</summary>
public sealed class SeatChangeOptions
{
    /// <summary>Off (default): every seat change request is refused and nothing is read beyond the status.</summary>
    public bool AllowSeatChange { get; init; }
    /// <summary>The cab's testmode_pcb.json, its game folder, or null (not configured).</summary>
    public string? PcbConfigPath { get; init; }
    /// <summary>Pair code: proves a web request comes from a card paired with THIS relay (the code is shown only on this
    /// relay's console / in its file). Null: every set and status is refused. Never logged by the hub.</summary>
    public string? PairCode { get; init; }
    /// <summary>Where the pair code is kept (from the config file), or null for the default next to the token file.</summary>
    public string? PairCodeFile { get; init; }

    /// <summary>Relay config JSON <c>{"allowSeatChange":true,"pcbConfigPath":"..."}</c> (null = none), then the flags win.</summary>
    public static SeatChangeOptions From(string? configJson, bool? allowFlag, string? pcbFlag)
    {
        bool allow = false; string? pcb = null, pairFile = null;
        if (configJson is not null)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(configJson, new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) throw new ArgumentException("relay config must be a JSON object");
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Name.Equals("allowSeatChange", StringComparison.OrdinalIgnoreCase)) allow = p.Value.ValueKind == System.Text.Json.JsonValueKind.True;
                else if (p.Name.Equals("pcbConfigPath", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == System.Text.Json.JsonValueKind.String) pcb = p.Value.GetString();
                else if (p.Name.Equals("pairCodeFile", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == System.Text.Json.JsonValueKind.String) pairFile = p.Value.GetString();
            }
        }
        if (allowFlag is bool f) allow = f;
        if (pcbFlag is not null) pcb = pcbFlag;
        return new SeatChangeOptions { AllowSeatChange = allow, PcbConfigPath = string.IsNullOrWhiteSpace(pcb) ? null : pcb, PairCodeFile = string.IsNullOrWhiteSpace(pairFile) ? null : pairFile };
    }

    public SeatChangeOptions WithPairCode(string? code) => new() { AllowSeatChange = AllowSeatChange, PcbConfigPath = PcbConfigPath, PairCodeFile = PairCodeFile, PairCode = code };
}

/// <summary>The relay's pair code: 8 characters (no 0/O/1/I), shown as XXXX-XXXX, kept in a user-only file.</summary>
public static class SeatPairCode
{
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    public static string New()
    {
        var b = System.Security.Cryptography.RandomNumberGenerator.GetBytes(8);
        var c = new char[8];
        for (var i = 0; i < 8; i++) c[i] = Alphabet[b[i] % Alphabet.Length];
        return new string(c);
    }

    /// <summary>Upper case, no spaces or dashes: "k7m2-q9xd" and "K7M2Q9XD" are the same code.</summary>
    public static string Normalize(string? s) => new((s ?? "").Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    public static string Show(string code) => code.Length == 8 ? code[..4] + "-" + code[4..] : code;

    public static bool Matches(string? expected, string? given)
    {
        if (string.IsNullOrEmpty(expected)) return false;
        var a = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Normalize(expected)));
        var b = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Normalize(given)));
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(a, b) && Normalize(given).Length > 0;
    }

    /// <summary>Reads the code from <paramref name="path"/>, or makes a new one there (user-only on Linux).</summary>
    public static string LoadOrCreate(string path)
    {
        if (File.Exists(path))
        {
            var t = Normalize(File.ReadAllText(path));
            if (t.Length >= 6) return t;
        }
        var code = New();
        File.WriteAllText(path, Show(code) + Environment.NewLine);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return code;
    }
}

/// <summary>What the relay tells the hub: a status, or the answer to one request (Id).</summary>
public sealed record SeatReport(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("allow")] bool Allow,
    [property: JsonPropertyName("configured")] bool Configured,
    [property: JsonPropertyName("cabSeat")] int? CabSeat,
    [property: JsonPropertyName("cabRunning")] bool CabRunning);

/// <summary>Hub to relay: report status, or set the terminal number.</summary>
public sealed record SeatCommand(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("op")] string Op,
    [property: JsonPropertyName("seat")] int? Seat,
    [property: JsonPropertyName("code")] string? Code = null);

/// <summary>Status words shared by relay, hub, CLI and web.</summary>
public static class SeatStatus
{
    public const string Ok = "Ok";               // set (or already set)
    public const string Status = "Status";       // answer to a status op
    public const string Off = "SeatChangeOff";   // relay setting is off
    public const string NotConfigured = "NotConfigured";
    public const string PairCodeWrong = "PairCodeWrong"; // the web pairing's code is not this relay's
    public const string CabRunning = "CabRunning";
    public const string BadFile = "BadFile";
    public const string BadSeat = "BadSeat";
    public const string WriteFailed = "WriteFailed";
    // hub side
    public const string RelayOffline = "RelayOffline";
    public const string Unsupported = "Unsupported";
    public const string WrongLm = "WrongLm";
    public const string SeatTaken = "SeatTaken";
    public const string SeatHeld = "SeatHeld";
    public const string LmFull = "LmFull";
    public const string Timeout = "Timeout";
    public const string NotAllowed = "NotAllowed";
    public const string Invalid = "Invalid";
}

/// <summary>Is the cab of this game folder running? A game process from that folder, or a live link from this PC on its seat.</summary>
public interface ICabRunningCheck
{
    /// <summary>Null = not running; otherwise why it counts as running.</summary>
    string? Running(string? gameRoot, int? seat);
}

/// <summary>
/// Default check. A cab counts as running when:
/// <list type="bullet">
/// <item>a process whose name starts with "vsac" (vsac29_Release, vsac29_Release_LM, ...) runs from the cab's game
/// folder; if that process's path can't be read, it counts as running too (safe side). On Linux, Wine/Proton
/// processes are matched by "vsac" in the command line.</item>
/// <item>or this relay has a live session link on the cab's current seat from an address of this PC.</item>
/// </list>
/// </summary>
public sealed class DefaultCabRunningCheck(Func<int, IReadOnlyList<IPAddress>> liveLinksOnSeat) : ICabRunningCheck
{
    public string? Running(string? gameRoot, int? seat)
    {
        if (GameProcess(gameRoot) is { } p) return p;
        if (seat is int s)
        {
            var local = LocalAddresses();
            if (liveLinksOnSeat(s).Any(a => local.Contains(a))) return $"a cab on seat {s} from this PC is connected";
        }
        return null;
    }

    public static string? GameProcess(string? gameRoot)
    {
        var root = gameRoot is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameRoot));
        if (OperatingSystem.IsWindows())
        {
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    string name;
                    try { name = p.ProcessName; } catch { continue; }
                    if (!name.StartsWith("vsac", StringComparison.OrdinalIgnoreCase)) continue;
                    string? path = null;
                    try { path = p.MainModule?.FileName; } catch { }
                    if (path is null || root is null) return $"the game ({name}) is running";
                    if (IsFromGameRoot(path, root)) return $"the game ({name}) is running from this cab's folder";
                }
            }
            return null;
        }
        try
        {
            foreach (var d in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(d), out _)) continue;
                string cmd;
                try { cmd = File.ReadAllText(Path.Combine(d, "cmdline")).Replace('\0', ' '); } catch { continue; }
                if (cmd.Contains("vsac", StringComparison.OrdinalIgnoreCase)) return "the game (vsac) is running";
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// True when the game exe at <paramref name="exePath"/> runs from <paramref name="gameRoot"/>:
    /// the exe's folder is that folder, or a real subdirectory of it (a path segment, not a name
    /// prefix: <c>EXVS2IB_V29_P2</c> is not under <c>EXVS2IB_V29</c>). Trailing separators are
    /// ignored. On Windows the comparison is case-insensitive.
    /// </summary>
    public static bool IsFromGameRoot(string exePath, string? gameRoot)
        => IsFromGameRoot(exePath, gameRoot, OperatingSystem.IsWindows());

    /// <summary>As <see cref="IsFromGameRoot(string,string?)"/>, with an explicit case-sensitivity flag (for tests).</summary>
    public static bool IsFromGameRoot(string exePath, string? gameRoot, bool ignoreCase)
    {
        if (string.IsNullOrWhiteSpace(exePath) || string.IsNullOrWhiteSpace(gameRoot)) return false;
        string dir, root;
        try
        {
            dir = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(Path.GetFullPath(exePath)) ?? "");
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameRoot));
        }
        catch (ArgumentException) { return false; }
        catch (PathTooLongException) { return false; }
        catch (NotSupportedException) { return false; }
        if (dir.Length == 0 || root.Length == 0) return false;
        var cmp = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (dir.Equals(root, cmp)) return true;
        return dir.StartsWith(root + Path.DirectorySeparatorChar, cmp);
    }

    private static HashSet<IPAddress> LocalAddresses()
    {
        var set = new HashSet<IPAddress> { IPAddress.Loopback };
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                foreach (var u in ni.GetIPProperties().UnicastAddresses)
                    set.Add(u.Address.IsIPv4MappedToIPv6 ? u.Address.MapToIPv4() : u.Address);
        }
        catch { }
        return set;
    }
}

/// <summary>
/// The relay's half of a web seat change. Changes exactly one thing, the terminal number in the configured
/// testmode_pcb.json, and only when allowed, configured, and the cab is closed. Runs nothing.
/// </summary>
public sealed class SeatChanger(SeatChangeOptions options, ICabRunningCheck running, Func<DateTime>? now = null)
{
    public SeatChangeOptions Options { get; } = options;
    private readonly object _gate = new();

    public string? PcbFile => Options.PcbConfigPath is { Length: > 0 } p ? PcbSeatFile.Resolve(p) : null;

    public SeatReport Handle(SeatCommand cmd)
    {
        lock (_gate)
        {
            // Off: say so (no code needed to learn that). On: nothing about the cab without this relay's pair code.
            if (Options.AllowSeatChange && !SeatPairCode.Matches(Options.PairCode, cmd.Code))
                return new(cmd.Id, SeatStatus.PairCodeWrong, "the pair code doesn't match this relay's; pair again with the code shown in the relay", true, false, null, false);
            if (!Options.AllowSeatChange && cmd.Op != "set")
                return new(cmd.Id, SeatStatus.Status, "seat change is off in this relay", false, false, null, false);
            return cmd.Op == "set" ? Set(cmd.Id, cmd.Seat) : Status(cmd.Id);
        }
    }

    public SeatReport Status(string? id = null)
    {
        var file = PcbFile;
        if (file is null) return new(id, SeatStatus.Status, "no pcbConfigPath", Options.AllowSeatChange, false, null, false);
        var read = PcbSeatFile.Read(file);
        if (!read.Ok) return new(id, SeatStatus.Status, read.Message, Options.AllowSeatChange, false, null, false);
        var run = running.Running(PcbSeatFile.GameRoot(file), read.Seat);
        return new(id, SeatStatus.Status, run, Options.AllowSeatChange, true, read.Seat, run is not null);
    }

    private SeatReport Set(string id, int? seat)
    {
        SeatReport R(string status, string msg, int? cabSeat = null, bool configured = true, bool run = false) =>
            new(id, status, msg, Options.AllowSeatChange, configured, cabSeat, run);
        if (!Options.AllowSeatChange) return R(SeatStatus.Off, "seat change is off in this relay", configured: PcbFile is not null);
        if (seat is not int s || s is < PcbSeatFile.MinSeat or > PcbSeatFile.MaxSeat) return R(SeatStatus.BadSeat, "seat must be 1-16");
        var file = PcbFile;
        if (file is null) return R(SeatStatus.NotConfigured, "no pcbConfigPath set in this relay", configured: false);
        var read = PcbSeatFile.Read(file);
        if (read.Status == PcbSeatStatus.NotFound) return R(SeatStatus.NotConfigured, read.Message, configured: false);
        if (!read.Ok) return R(SeatStatus.BadFile, read.Message);
        var run = running.Running(PcbSeatFile.GameRoot(file), read.Seat);
        if (read.Seat == s) return R(SeatStatus.Ok, $"the cab is already set to seat {s}", s, run: run is not null);
        if (run is not null) return R(SeatStatus.CabRunning, run, read.Seat, run: true);
        var w = PcbSeatFile.Write(file, s, now?.Invoke());
        return w.Status switch
        {
            PcbSeatStatus.Ok or PcbSeatStatus.Unchanged => R(SeatStatus.Ok, w.Message, s),
            PcbSeatStatus.BadFormat => R(SeatStatus.BadFile, w.Message, read.Seat),
            PcbSeatStatus.BadSeat => R(SeatStatus.BadSeat, w.Message, read.Seat),
            _ => R(SeatStatus.WriteFailed, w.Message, read.Seat),
        };
    }
}
