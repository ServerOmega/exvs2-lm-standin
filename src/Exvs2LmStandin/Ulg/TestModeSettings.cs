namespace Exvs2LmStandin.Ulg;

/// <summary>
/// The subset of TestMode the online-only stand-in cares about.
/// This is our own model, not a dump of a game JSON file.
/// </summary>
public sealed class TestModeSettings
{
    /// <summary>0 = online / WAN matching.</summary>
    public int BattleMode { get; init; } = 0;

    public int TotalConnectionNum { get; init; } = 1;
}
