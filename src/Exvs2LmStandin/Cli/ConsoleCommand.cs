namespace Exvs2LmStandin.Cli;

public enum CommandKind { None, Help, Status, Cabs, Log, LogLevel, Reload, Clear, Quit, Invalid }

/// <summary>One parsed prompt line. <see cref="Error"/> is set when <see cref="Kind"/> is Invalid.</summary>
public sealed record ConsoleCommand(CommandKind Kind, string? Arg = null, string? Error = null)
{
    public const string HelpText = """
        Commands:
          help               this list
          status             uptime, IP/ports, seats used, link state per cab
          cabs               connected cabs: seat, IP, link age, last message
          log on|off         raw packet logging (log file only)
          loglevel LEVEL     error | warn | info | debug
          reload             re-read the config file (says what needs a restart)
          clear              clear the screen
          quit | exit        stop the stand-in cleanly
        """;

    public static ConsoleCommand Parse(string? line)
    {
        if (line is null) return new(CommandKind.None);
        var parts = line.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return new(CommandKind.None);
        var cmd = parts[0].ToLowerInvariant();
        var arg = parts.Length > 1 ? parts[1].ToLowerInvariant() : null;
        ConsoleCommand NoArgs(CommandKind k) => parts.Length == 1 ? new(k) : new(CommandKind.Invalid, null, $"'{cmd}' takes no arguments");

        switch (cmd)
        {
            case "help": case "?": case "h": return NoArgs(CommandKind.Help);
            case "status": case "st": return NoArgs(CommandKind.Status);
            case "cabs": case "cab": return NoArgs(CommandKind.Cabs);
            case "reload": return NoArgs(CommandKind.Reload);
            case "clear": case "cls": return NoArgs(CommandKind.Clear);
            case "quit": case "exit": case "q": return NoArgs(CommandKind.Quit);
            case "log":
                if (parts.Length == 2 && arg is "on" or "off") return new(CommandKind.Log, arg);
                return new(CommandKind.Invalid, null, "usage: log on|off");
            case "loglevel": case "level":
                if (parts.Length == 2 && Logging.LogLevels.TryParse(arg, out var lv)) return new(CommandKind.LogLevel, Logging.LogLevels.Names[(int)lv]);
                return new(CommandKind.Invalid, null, $"usage: loglevel {string.Join("|", Logging.LogLevels.Names)}");
            default:
                return new(CommandKind.Invalid, null, $"unknown command '{cmd}' (type help)");
        }
    }
}
