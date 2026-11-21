using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Exvs2LmStandin.Discovery;
using Exvs2LmStandin.Lm;
using Exvs2LmStandin.Logging;

namespace Exvs2LmStandin.Config;

/// <summary>
/// Settings for the stand-in host. Loaded from <c>standin.json</c> (next to the exe unless
/// <c>--config</c> says otherwise), then overridden by command-line options. A missing file
/// means "all defaults", which matches the pre-config behaviour.
/// </summary>
public sealed class StandinConfig
{
    /// <summary>Hard cap. The real LM serves 16 terminals: discovery ports 49000-49015,
    /// terminal index 0-15, and the terminal table (ULG 9) carries 16 at +232/+244.</summary>
    public const int MaxSeats = 16;
    public const string AutoListen = "auto";
    public const string DefaultFileName = "standin.json";

    /// <summary>IPv4 to bind, or "auto" = this PC's primary LAN IPv4 (interface with a default gateway).</summary>
    public string Listen { get; set; } = AutoListen; // a settings file without "listen" means auto, never loopback
    public int Seats { get; set; } = MaxSeats;
    public int DiscoveryPort { get; set; } = DiscoveryPacket.DefaultPort;
    public int SessionPort { get; set; } = DiscoveryPacket.LmSessionPort;
    /// <summary>LM announce broadcast interval; 0 turns announces off.</summary>
    public int AnnounceIntervalMs { get; set; } = 5000;
    public uint Group { get; set; } = 3;
    /// <summary>"respond" (normal) or "off" (log only, never accept a session).</summary>
    public string SessionMode { get; set; } = "respond";
    /// <summary>Optional file holding the 12-digit LM serial. Never logged. Missing/null = blank serial.</summary>
    public string? LmSerialFile { get; set; }
    /// <summary>Cab IPv4s to serve. Empty = every cab.</summary>
    public List<string> AllowCabs { get; set; } = new();
    /// <summary>Second cab on a seat that a live cab holds: "keep" (ignore the newcomer, default) or "replace".</summary>
    public string SeatConflict { get; set; } = "keep";
    /// <summary>Log folder. Null/empty = the exe's folder.</summary>
    public string? LogDir { get; set; }
    public string LogLevel { get; set; } = "info";
    /// <summary>Log every datagram as hex (big: several MB per minute with 4 cabs).</summary>
    public bool RawPackets { get; set; }
    /// <summary>Start a new log file when the current one reaches this size.</summary>
    public int LogMaxSizeMb { get; set; } = 20;
    /// <summary>Keep at most this many log files; older ones are deleted.</summary>
    public int LogMaxFiles { get; set; } = 10;
    /// <summary>No banner prompt and no stdin commands (hidden/background runs).</summary>
    public bool Headless { get; set; }
    /// <summary>Colour console lines (errors red, warnings yellow). Off for plain text.</summary>
    public bool ConsoleColors { get; set; } = true;
    /// <summary>Show the technical event lines (ports, message ids, seats) on the console too.</summary>
    public bool Verbose { get; set; }
    /// <summary>LM operator settings sent to cabs in the boot info (free play, CPU/training mode, battle mode,
    /// connection counts). Null or empty = the bytes captured from a real LM. Applied at start; cabs pick them
    /// up when they boot (or reconnect). docs/PROTOCOL.md §5.</summary>
    public LmBootSettings? LmSettings { get; set; }

    // ---- command-line only (advanced / experiments); never read from the file ----
    [JsonIgnore] public string? LogFile { get; set; }
    [JsonIgnore] public double TickMs { get; set; } = 1000.0 / 60.0;
    [JsonIgnore] public bool Respond { get; set; } = true;
    [JsonIgnore] public bool SessionRequestOnHello { get; set; }
    [JsonIgnore] public bool PeriodicControl { get; set; }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
    };

    public StandinConfig Clone()
    {
        var c = (StandinConfig)MemberwiseClone();
        c.AllowCabs = new List<string>(AllowCabs);
        c.LmSettings = LmSettings?.Clone();
        return c;
    }

    /// <summary>Parses JSON text. Throws <see cref="ConfigException"/> with a readable message.</summary>
    public static StandinConfig FromJson(string json, string source = DefaultFileName)
    {
        try
        {
            var c = JsonSerializer.Deserialize<StandinConfig>(json, JsonOptions) ?? new StandinConfig();
            c.AllowCabs ??= new List<string>();
            return c;
        }
        catch (JsonException ex)
        {
            var where = ex.Path is { Length: > 0 } p ? $" at {p}" : "";
            var line = ex.LineNumber is long l ? $" (line {l + 1})" : "";
            var msg = ex.Message.Contains("could not be mapped", StringComparison.Ordinal)
                ? $"unknown setting{where}{line}; check the spelling against standin.advanced.example.json"
                : $"invalid JSON or wrong value type{where}{line}: {FirstSentence(ex.Message)}";
            throw new ConfigException($"{source}: {msg}");
        }
    }

    /// <summary>Loads <paramref name="path"/>; a missing file gives defaults.</summary>
    public static (StandinConfig Config, bool Found) Load(string path)
    {
        if (!File.Exists(path)) return (new StandinConfig(), false);
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception ex) { throw new ConfigException($"{path}: cannot read ({ex.Message})"); }
        return (FromJson(text, path), true);
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    private static string FirstSentence(string s)
    {
        var i = s.IndexOf(". ", StringComparison.Ordinal);
        return i > 0 ? s[..i] : s;
    }

    /// <summary>Returns every problem found (empty = valid).</summary>
    public List<string> Validate()
    {
        var e = new List<string>();
        if (!string.Equals(Listen, AutoListen, StringComparison.OrdinalIgnoreCase) && !IsIPv4(Listen))
            e.Add($"listen: '{Listen}' is not an IPv4 address (use e.g. 192.168.1.50, or \"auto\")");
        if (Seats < 1 || Seats > MaxSeats)
            e.Add($"seats: {Seats} is out of range; must be 1-{MaxSeats} (the LM protocol has 16 terminal slots)");
        if (DiscoveryPort < 1 || DiscoveryPort > 65535) e.Add($"discoveryPort: {DiscoveryPort} is not a valid UDP port (1-65535)");
        else if (DiscoveryPort + Math.Clamp(Seats, 1, MaxSeats) - 1 > 65535) e.Add($"discoveryPort: {DiscoveryPort} + seats runs past port 65535");
        if (SessionPort < 1 || SessionPort > 65535) e.Add($"sessionPort: {SessionPort} is not a valid UDP port (1-65535)");
        else if (SessionPort >= DiscoveryPort && SessionPort < DiscoveryPort + Math.Clamp(Seats, 1, MaxSeats))
            e.Add($"sessionPort: {SessionPort} overlaps the discovery ports {DiscoveryPort}-{DiscoveryPort + Seats - 1}");
        if (AnnounceIntervalMs < 0 || AnnounceIntervalMs > 600_000) e.Add($"announceIntervalMs: {AnnounceIntervalMs} must be 0 (off) to 600000");
        if (SeatConflict is not ("keep" or "replace")) e.Add($"seatConflict: '{SeatConflict}' must be \"keep\" or \"replace\"");
        if (SessionMode is not ("respond" or "off")) e.Add($"sessionMode: '{SessionMode}' must be \"respond\" or \"off\"");
        foreach (var cab in AllowCabs)
            if (!IsIPv4(cab)) e.Add($"allowCabs: '{cab}' is not an IPv4 address");
        if (!LogLevels.TryParse(LogLevel, out _)) e.Add($"logLevel: '{LogLevel}' must be one of {string.Join(", ", LogLevels.Names)}");
        if (LogMaxSizeMb < 1 || LogMaxSizeMb > 2048) e.Add($"logMaxSizeMb: {LogMaxSizeMb} must be 1-2048");
        if (LogMaxFiles < 1 || LogMaxFiles > 1000) e.Add($"logMaxFiles: {LogMaxFiles} must be 1-1000");
        if (TickMs < 1 || TickMs > 1000) e.Add($"--tick-ms: {TickMs} must be 1-1000");
        if (LmSettings is not null) e.AddRange(LmSettings.Validate());
        return e;
    }

    public static bool IsIPv4(string? s) =>
        s is not null && s.Split('.').Length == 4 && IPAddress.TryParse(s, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork;

    public CabAllowList BuildAllowList() => new(AllowCabs.Select(IPAddress.Parse));

    /// <summary>Human-readable effective settings. Never includes the serial itself.</summary>
    public IEnumerable<string> Describe(IPAddress? resolvedListen, string configSource, string logPath)
    {
        var listen = string.Equals(Listen, AutoListen, StringComparison.OrdinalIgnoreCase)
            ? $"auto -> {resolvedListen?.ToString() ?? "(none found)"}"
            : Listen;
        string serial;
        if (string.IsNullOrWhiteSpace(LmSerialFile)) serial = "(none: blank serial)";
        else serial = File.Exists(LmSerialFile) ? $"{LmSerialFile} (found; contents not shown)" : $"{LmSerialFile} (NOT FOUND: blank serial)";
        yield return $"config        : {configSource}";
        yield return $"listen        : {listen}";
        yield return $"seats         : {Seats}";
        yield return $"ports         : discovery {DiscoveryPort}-{DiscoveryPort + Seats - 1}, session {SessionPort}";
        yield return $"announce      : {(AnnounceIntervalMs == 0 ? "off" : AnnounceIntervalMs.ToString(CultureInfo.InvariantCulture) + " ms")}, group {Group}";
        yield return $"sessionMode   : {SessionMode}{(Respond ? "" : " (--no-respond)")}";
        yield return $"lmSerialFile  : {serial}";
        yield return $"allowCabs     : {(AllowCabs.Count == 0 ? "any" : string.Join(", ", AllowCabs))}";
        yield return $"seatConflict  : {SeatConflict} ({(SeatConflict == "replace" ? "a second cab on a taken seat takes it over" : "a second cab on a taken seat is ignored")})";
        yield return $"log           : {logPath}";
        yield return $"logLevel      : {LogLevel}, rawPackets {(RawPackets ? "on" : "off")}, rotate at {LogMaxSizeMb} MB, keep {LogMaxFiles} files";
        yield return $"lmSettings    : {(LmSettings ?? new LmBootSettings()).Summary()}";
        yield return $"mode          : {(Headless ? "headless (no command prompt)" : "interactive")}, colours {(ConsoleColors ? "on" : "off")}, details {(Verbose ? "on" : "off")}";
    }

    /// <summary>Settings that differ and can only take effect after a restart.</summary>
    public static List<string> RestartRequired(StandinConfig now, StandinConfig next)
    {
        var r = new List<string>();
        if (!string.Equals(now.Listen, next.Listen, StringComparison.OrdinalIgnoreCase)) r.Add("listen");
        if (now.Seats != next.Seats) r.Add("seats");
        if (now.DiscoveryPort != next.DiscoveryPort) r.Add("discoveryPort");
        if (now.SessionPort != next.SessionPort) r.Add("sessionPort");
        if (now.Group != next.Group) r.Add("group");
        if (now.SessionMode != next.SessionMode) r.Add("sessionMode");
        if (now.LmSerialFile != next.LmSerialFile) r.Add("lmSerialFile");
        if (now.LogDir != next.LogDir) r.Add("logDir");
        if (now.Headless != next.Headless) r.Add("headless");
        if (LmSettingsJson(now.LmSettings) != LmSettingsJson(next.LmSettings)) r.Add("lmSettings");
        return r;
    }

    /// <summary>Settings that differ and are applied live by <c>reload</c>.</summary>
    public static List<string> LiveChanges(StandinConfig now, StandinConfig next)
    {
        var r = new List<string>();
        if (!string.Equals(now.LogLevel, next.LogLevel, StringComparison.OrdinalIgnoreCase)) r.Add($"logLevel={next.LogLevel}");
        if (now.RawPackets != next.RawPackets) r.Add($"rawPackets={(next.RawPackets ? "on" : "off")}");
        if (!now.AllowCabs.SequenceEqual(next.AllowCabs)) r.Add($"allowCabs={(next.AllowCabs.Count == 0 ? "any" : string.Join(",", next.AllowCabs))}");
        if (now.SeatConflict != next.SeatConflict) r.Add($"seatConflict={next.SeatConflict}");
        if (now.AnnounceIntervalMs != next.AnnounceIntervalMs) r.Add($"announceIntervalMs={next.AnnounceIntervalMs}");
        if (now.LogMaxSizeMb != next.LogMaxSizeMb) r.Add($"logMaxSizeMb={next.LogMaxSizeMb}");
        if (now.LogMaxFiles != next.LogMaxFiles) r.Add($"logMaxFiles={next.LogMaxFiles}");
        if (now.ConsoleColors != next.ConsoleColors) r.Add($"consoleColors={(next.ConsoleColors ? "on" : "off")}");
        if (now.Verbose != next.Verbose) r.Add($"verbose={(next.Verbose ? "on" : "off")}");
        return r;
    }

    private static readonly JsonSerializerOptions CompactOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Compact JSON of <paramref name="s"/> (nulls left out); "" when null or empty.</summary>
    public static string LmSettingsJson(LmBootSettings? s) => s is null || s.IsEmpty ? "" : JsonSerializer.Serialize(s, CompactOptions);
}

public sealed class ConfigException(string message) : Exception(message);
