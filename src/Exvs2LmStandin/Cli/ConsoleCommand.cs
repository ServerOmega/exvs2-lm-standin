namespace Exvs2LmStandin.Cli;

public enum CommandKind { None, Help, HelpAdvanced, Status, Cabs, Settings, Details, Log, LogLevel, Reload, Clear, Quit, Invalid }

/// <summary>One parsed prompt line. <see cref="Error"/> is set when <see cref="Kind"/> is Invalid.</summary>
public sealed record ConsoleCommand(CommandKind Kind, string? Arg = null, string? Error = null)
{
    /// <summary>Short help: the essentials only.</summary>
    public const string HelpText = """
        Commands:
          1 / cabs           list your cabs
          2 / settings       change the IP, seats and more
          3 / help           this list
          0 / quit           stop the stand-in
          status             quick summary
        More: help advanced
        """;

    /// <summary>Everything else.</summary>
    public const string HelpAdvancedText = """
        Advanced commands:
          details on|off     technical lines on the console
          log on|off         raw packet logging (log file only)
          loglevel LEVEL     error | warn | info | debug
          reload             re-read the config file (says what needs a restart)
          clear              redraw / clear the screen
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
            case "1": return NoArgs(CommandKind.Cabs);
            case "2": return NoArgs(CommandKind.Settings);
            case "3": return NoArgs(CommandKind.Help);
            case "0": return NoArgs(CommandKind.Quit);
            case "help": case "?": case "h":
                if (parts.Length == 1) return new(CommandKind.Help);
                if (parts.Length == 2 && arg is "advanced" or "adv" or "more" or "all") return new(CommandKind.HelpAdvanced);
                return new(CommandKind.Invalid, null, "usage: help  or  help advanced");
            case "settings": case "setting": case "options": case "setup": case "config": return NoArgs(CommandKind.Settings);
            case "details": case "verbose":
                if (parts.Length == 1) return new(CommandKind.Details);
                if (parts.Length == 2 && arg is "on" or "off") return new(CommandKind.Details, arg);
                return new(CommandKind.Invalid, null, "usage: details on|off");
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
