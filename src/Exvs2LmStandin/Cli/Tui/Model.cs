using System.Globalization;
using Exvs2LmStandin.Logging;

namespace Exvs2LmStandin.Cli.Tui;

public enum CabPhase { Connecting, Connected, CardIn, Searching, InBattle, TestMenu }

/// <summary>One cab as shown in the CABS panel.</summary>
public sealed record CabRow(int Number, string Ip, int? Seat, bool Linked, byte? State, int Cards, TimeSpan? Online)
{
    /// <summary>Cab status byte (ULG 8) to a plain phase. 2 idle, 5 match, 6/8 card session, 10 online search, 11 test menu.</summary>
    public CabPhase Phase => !Linked ? CabPhase.Connecting : State switch
    {
        5 => CabPhase.InBattle,
        10 => CabPhase.Searching,
        11 => CabPhase.TestMenu,
        6 or 8 => CabPhase.CardIn,
        _ => CabPhase.Connected,
    };

    public bool CardIn => Phase is CabPhase.CardIn or CabPhase.Searching or CabPhase.InBattle;

    /// <summary>Badges shown after the IP, left to right.</summary>
    public IReadOnlyList<(string Text, Style Style)> Badges()
    {
        var b = new List<(string, Style)>();
        switch (Phase)
        {
            case CabPhase.Connecting: b.Add(("CONNECTING", Theme.BadgeMuted)); break;
            case CabPhase.TestMenu: b.Add(("TEST MENU", Theme.BadgeMuted)); break;
            case CabPhase.Connected: b.Add(("CONNECTED", Theme.BadgeConnected)); break;
            default:
                b.Add(("CARD IN", Theme.BadgeCard));
                if (Phase == CabPhase.Searching) b.Add(("SEARCHING", Theme.BadgeSearching));
                if (Phase == CabPhase.InBattle) b.Add(("IN BATTLE", Theme.BadgeBattle));
                break;
        }
        return b;
    }

    /// <summary>Plain words for line mode and notices.</summary>
    public string PhaseWords => Phase switch
    {
        CabPhase.Connecting => "Connecting",
        CabPhase.Connected => "Connected",
        CabPhase.CardIn => "Card in",
        CabPhase.Searching => "Searching",
        CabPhase.InBattle => "In battle",
        CabPhase.TestMenu => "Test menu",
        _ => "",
    };
}

public enum OverallStatus { Waiting, Ready, Error }

public enum View { Main, Cabs, Help, HelpAdvanced, Settings, Details }

public sealed record Notice(DateTime Local, string Text, LogLevel Level)
{
    public string Time => Local.ToString("HH:mm", CultureInfo.InvariantCulture);
}

/// <summary>Everything one frame needs. Built fresh for each redraw.</summary>
public sealed class UiState
{
    public string Version { get; init; } = "0.0.0";
    public string Listen { get; init; } = "";
    public IReadOnlyList<CabRow> Cabs { get; init; } = Array.Empty<CabRow>();
    public int Seats { get; init; } = 16;
    public string? Error { get; init; }
    public IReadOnlyList<Notice> Notices { get; init; } = Array.Empty<Notice>();
    public IReadOnlyList<string> DetailLines { get; init; } = Array.Empty<string>();
    public bool Verbose { get; init; }
    public View View { get; init; } = View.Main;
    public string? Message { get; init; }
    public bool MessageIsError { get; init; }
    public SettingsMenu? Settings { get; init; }
    public IReadOnlyList<string> Info { get; init; } = Array.Empty<string>();

    public OverallStatus Status => Error is not null ? OverallStatus.Error : Cabs.Any(c => c.Linked) ? OverallStatus.Ready : OverallStatus.Waiting;
}
