using System.Globalization;
using Exvs2LmStandin.Logging;

namespace Exvs2LmStandin.Config;

public enum SettingPage { Basic, Advanced }

/// <summary>One editable setting: its JSON key, page, description, and how to read/write it.</summary>
public sealed class SettingDef
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public required string Help { get; init; }
    public required SettingPage Page { get; init; }
    /// <summary>True = applied while running; false = needs a restart.</summary>
    public required bool Live { get; init; }
    /// <summary>Fixed choices (cycled with ◄ ►). Null = free text.</summary>
    public string[]? Choices { get; init; }
    public required Func<StandinConfig, string> Get { get; init; }
    /// <summary>Parses text into the config. Returns an error or null.</summary>
    public required Func<StandinConfig, string, string?> Set { get; init; }
    /// <summary>Value written to the file.</summary>
    public required Func<StandinConfig, object?> FileValue { get; init; }
}

/// <summary>Every setting in standin.json, for the console settings menu. Nothing is left out.</summary>
public static class SettingsCatalog
{
    static string? Int(string v, Action<int> set) { if (int.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) { set(n); return null; } return $"'{v}' is not a whole number"; }
    static string? Bool(string v, Action<bool> set)
    {
        switch (v.Trim().ToLowerInvariant())
        {
            case "on" or "true" or "yes" or "y" or "1": set(true); return null;
            case "off" or "false" or "no" or "n" or "0": set(false); return null;
            default: return $"'{v}' must be on or off";
        }
    }
    static string OnOff(bool b) => b ? "on" : "off";
    static string? NullIfEmpty(string v) => string.IsNullOrWhiteSpace(v) || v.Trim() is "-" or "none" ? null : v.Trim();

    public static readonly IReadOnlyList<SettingDef> All = new List<SettingDef>
    {
        new() { Key = "listen", Label = "IP address", Page = SettingPage.Basic, Live = false,
            Help = "The IP your cabs use for the LM. auto = this PC's main LAN IP.",
            Get = c => c.Listen, Set = (c, v) => { c.Listen = v.Trim(); return null; }, FileValue = c => c.Listen },
        new() { Key = "seats", Label = "Seats", Page = SettingPage.Basic, Live = false,
            Help = "How many cabs can join (1-16).",
            Get = c => c.Seats.ToString(CultureInfo.InvariantCulture), Set = (c, v) => Int(v, n => c.Seats = n), FileValue = c => c.Seats },

        new() { Key = "discoveryPort", Label = "Discovery port", Page = SettingPage.Advanced, Live = false,
            Help = "First UDP port cabs search on (49000).",
            Get = c => c.DiscoveryPort.ToString(CultureInfo.InvariantCulture), Set = (c, v) => Int(v, n => c.DiscoveryPort = n), FileValue = c => c.DiscoveryPort },
        new() { Key = "sessionPort", Label = "Session port", Page = SettingPage.Advanced, Live = false,
            Help = "LM session UDP port (48000).",
            Get = c => c.SessionPort.ToString(CultureInfo.InvariantCulture), Set = (c, v) => Int(v, n => c.SessionPort = n), FileValue = c => c.SessionPort },
        new() { Key = "announceIntervalMs", Label = "Announce every (ms)", Page = SettingPage.Advanced, Live = true,
            Help = "How often the LM broadcasts itself; 0 = off.",
            Get = c => c.AnnounceIntervalMs.ToString(CultureInfo.InvariantCulture), Set = (c, v) => Int(v, n => c.AnnounceIntervalMs = n), FileValue = c => c.AnnounceIntervalMs },
        new() { Key = "group", Label = "LM group", Page = SettingPage.Advanced, Live = false,
            Help = "Fallback group until a cab announces its own (3).",
            Get = c => c.Group.ToString(CultureInfo.InvariantCulture),
            Set = (c, v) => uint.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var g) ? Do(() => c.Group = g) : $"'{v}' is not a whole number",
            FileValue = c => c.Group },
        new() { Key = "sessionMode", Label = "Session mode", Page = SettingPage.Advanced, Live = false, Choices = new[] { "respond", "off" },
            Help = "respond = normal; off = listen only, never accept cabs.",
            Get = c => c.SessionMode, Set = (c, v) => { c.SessionMode = v.Trim().ToLowerInvariant(); return null; }, FileValue = c => c.SessionMode },
        new() { Key = "lmSerialFile", Label = "LM serial file", Page = SettingPage.Advanced, Live = false,
            Help = "File with a 12-digit LM serial; none = blank. Never shown or logged.",
            Get = c => c.LmSerialFile ?? "none", Set = (c, v) => { c.LmSerialFile = NullIfEmpty(v); return null; }, FileValue = c => c.LmSerialFile },
        new() { Key = "allowCabs", Label = "Allowed cabs", Page = SettingPage.Advanced, Live = true,
            Help = "Only serve these cab IPs (comma list); none = all.",
            Get = c => c.AllowCabs.Count == 0 ? "all" : string.Join(",", c.AllowCabs),
            Set = (c, v) => { c.AllowCabs = v.Trim().ToLowerInvariant() is "" or "all" or "none" or "-" ? new() : v.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(); return null; },
            FileValue = c => c.AllowCabs },
        new() { Key = "seatConflict", Label = "Seat already taken", Page = SettingPage.Advanced, Live = true, Choices = new[] { "keep", "replace" },
            Help = "Second cab on a taken seat: keep = ignore it; replace = it takes over.",
            Get = c => c.SeatConflict, Set = (c, v) => { c.SeatConflict = v.Trim().ToLowerInvariant(); return null; }, FileValue = c => c.SeatConflict },
        new() { Key = "logDir", Label = "Log folder", Page = SettingPage.Advanced, Live = false,
            Help = "Where log files go (relative to standin.json).",
            Get = c => c.LogDir ?? "(exe folder)", Set = (c, v) => { c.LogDir = NullIfEmpty(v); return null; }, FileValue = c => c.LogDir },
        new() { Key = "logLevel", Label = "Log detail", Page = SettingPage.Advanced, Live = true, Choices = LogLevels.Names,
            Help = "How much goes into the log file.",
            Get = c => c.LogLevel, Set = (c, v) => { c.LogLevel = v.Trim().ToLowerInvariant(); return null; }, FileValue = c => c.LogLevel },
        new() { Key = "rawPackets", Label = "Raw packet log", Page = SettingPage.Advanced, Live = true, Choices = new[] { "on", "off" },
            Help = "Hex of every packet in the log file (big files).",
            Get = c => OnOff(c.RawPackets), Set = (c, v) => Bool(v, b => c.RawPackets = b), FileValue = c => c.RawPackets },
        new() { Key = "logMaxSizeMb", Label = "Log file size (MB)", Page = SettingPage.Advanced, Live = true,
            Help = "Start a new log file at this size.",
            Get = c => c.LogMaxSizeMb.ToString(CultureInfo.InvariantCulture), Set = (c, v) => Int(v, n => c.LogMaxSizeMb = n), FileValue = c => c.LogMaxSizeMb },
        new() { Key = "logMaxFiles", Label = "Log files kept", Page = SettingPage.Advanced, Live = true,
            Help = "Older log files are deleted.",
            Get = c => c.LogMaxFiles.ToString(CultureInfo.InvariantCulture), Set = (c, v) => Int(v, n => c.LogMaxFiles = n), FileValue = c => c.LogMaxFiles },
        new() { Key = "headless", Label = "Headless", Page = SettingPage.Advanced, Live = false, Choices = new[] { "off", "on" },
            Help = "on = no screen or prompt (background service).",
            Get = c => OnOff(c.Headless), Set = (c, v) => Bool(v, b => c.Headless = b), FileValue = c => c.Headless },
        new() { Key = "consoleColors", Label = "Colours", Page = SettingPage.Advanced, Live = true, Choices = new[] { "on", "off" },
            Help = "off = plain text screen (no colours or box lines).",
            Get = c => OnOff(c.ConsoleColors), Set = (c, v) => Bool(v, b => c.ConsoleColors = b), FileValue = c => c.ConsoleColors },
        new() { Key = "verbose", Label = "Details", Page = SettingPage.Advanced, Live = true, Choices = new[] { "off", "on" },
            Help = "on = show technical event lines too.",
            Get = c => OnOff(c.Verbose), Set = (c, v) => Bool(v, b => c.Verbose = b), FileValue = c => c.Verbose },
    };

    static string? Do(Action a) { a(); return null; }

    public static IReadOnlyList<SettingDef> Page(SettingPage p) => All.Where(s => s.Page == p).ToList();

    /// <summary>Next value for a choice setting (wraps around).</summary>
    public static string Cycle(SettingDef s, string current, int step = 1)
    {
        if (s.Choices is not { Length: > 0 } ch) return current;
        var i = Array.FindIndex(ch, x => string.Equals(x, current, StringComparison.OrdinalIgnoreCase));
        return ch[((i < 0 ? 0 : i) + step + ch.Length * 4) % ch.Length];
    }

    /// <summary>Applies <paramref name="text"/> to a copy of <paramref name="cfg"/> and validates the whole config.</summary>
    public static (StandinConfig? Next, string? Error) TryChange(StandinConfig cfg, SettingDef s, string text)
    {
        var next = cfg.Clone();
        if (s.Set(next, text) is { } err) return (null, err);
        var key = s.Key + ":";
        var errs = next.Validate().Where(e => e.StartsWith(key, StringComparison.OrdinalIgnoreCase) || e.Contains(s.Key, StringComparison.OrdinalIgnoreCase)).ToList();
        if (errs.Count == 0) errs = next.Validate();
        return errs.Count > 0 ? (null, errs[0]) : (next, null);
    }
}
