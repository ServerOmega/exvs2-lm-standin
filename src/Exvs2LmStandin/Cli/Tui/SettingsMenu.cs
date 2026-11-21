using System.Net;
using Exvs2LmStandin.Config;

namespace Exvs2LmStandin.Cli.Tui;

/// <summary>Result of saving one setting: shown as the confirmation line.</summary>
public sealed record SaveResult(bool Ok, string Text);

/// <summary>
/// Options-menu state machine for the console: Basic page (IP with an adapter picker, seats),
/// Advanced page (every other key). Feed it typed lines; it never touches the console itself.
/// </summary>
public sealed class SettingsMenu(
    Func<StandinConfig> current,
    Func<IReadOnlyList<(string Interface, IPAddress Address)>> adapters,
    Func<SettingDef, StandinConfig, SaveResult> save,
    string? configPath = null)
{
    public enum Page { Basic, Advanced, AdapterPick, Edit, Lm }

    public Page CurrentPage { get; private set; } = Page.Basic;
    public SettingDef? Editing { get; private set; }
    public string? Message { get; private set; }
    public bool MessageOk { get; private set; }
    public bool Done { get; private set; }
    private Page _returnTo = Page.Basic;

    public string Hint => CurrentPage switch
    {
        Page.Basic => "Number = change it   A = advanced   L = LM settings   B = back to main screen",
        Page.Advanced => "Number = change (choices cycle ◄ ►)   L = LM settings   B = basic page   0 = main screen",
        Page.Lm => "Number = change (choices cycle ◄ ►)   B = basic page   0 = main screen",
        Page.AdapterPick => "Number = pick adapter   A = auto   or type an IP   B = cancel",
        _ => "Type the new value and press Enter   (empty = cancel)",
    };

    /// <summary>Handles one typed line. Returns false when the menu closed.</summary>
    public bool Handle(string? line)
    {
        var t = (line ?? "").Trim();
        Message = null;
        switch (CurrentPage)
        {
            case Page.Basic:
                if (t is "" ) return true;
                if (Is(t, "b", "back", "0", "q", "quit", "exit")) { Done = true; return false; }
                if (Is(t, "a", "advanced")) { CurrentPage = Page.Advanced; return true; }
                if (Is(t, "l", "lm")) { CurrentPage = Page.Lm; return true; }
                if (int.TryParse(t, out var bi) && Pick(SettingPage.Basic, bi) is { } bs)
                {
                    if (bs.Key == "listen") { CurrentPage = Page.AdapterPick; return true; }
                    StartEdit(bs, Page.Basic); return true;
                }
                return Bad(t);
            case Page.Advanced:
            case Page.Lm:
                if (t is "") return true;
                if (Is(t, "b", "back", "basic")) { CurrentPage = Page.Basic; return true; }
                if (Is(t, "0", "q", "quit", "exit")) { Done = true; return false; }
                if (CurrentPage == Page.Advanced && Is(t, "l", "lm")) { CurrentPage = Page.Lm; return true; }
                var sp = CurrentPage == Page.Lm ? SettingPage.Lm : SettingPage.Advanced;
                if (int.TryParse(t, out var ai) && Pick(sp, ai) is { } a)
                {
                    if (a.Choices is not null) Apply(a, SettingsCatalog.Cycle(a, a.Get(current())));
                    else StartEdit(a, CurrentPage);
                    return true;
                }
                return Bad(t);
            case Page.AdapterPick:
                if (Is(t, "b", "back", "")) { CurrentPage = Page.Basic; return true; }
                var listen = SettingsCatalog.All.First(s => s.Key == "listen");
                var list = adapters();
                if (Is(t, "a", "auto")) { Apply(listen, StandinConfig.AutoListen); CurrentPage = Page.Basic; return true; }
                if (int.TryParse(t, out var n) && n >= 1 && n <= list.Count) { Apply(listen, list[n - 1].Address.ToString()); CurrentPage = Page.Basic; return true; }
                if (StandinConfig.IsIPv4(t)) { Apply(listen, t); CurrentPage = Page.Basic; return true; }
                return Bad(t);
            default:
                var s = Editing!;
                CurrentPage = _returnTo; Editing = null;
                if (t.Length == 0) { Message = "Cancelled."; MessageOk = true; return true; }
                Apply(s, t);
                return true;
        }
    }

    static bool Is(string t, params string[] words) => words.Any(w => string.Equals(t, w, StringComparison.OrdinalIgnoreCase));

    bool Bad(string t) { Message = $"'{t}' isn't an option here. {Hint}"; MessageOk = false; return true; }

    static SettingDef? Pick(SettingPage p, int n) { var list = SettingsCatalog.Page(p); return n >= 1 && n <= list.Count ? list[n - 1] : null; }

    void StartEdit(SettingDef s, Page back) { Editing = s; _returnTo = back; CurrentPage = Page.Edit; }

    void Apply(SettingDef s, string text)
    {
        var (next, err) = SettingsCatalog.TryChange(current(), s, text);
        if (next is null) { Message = $"Not saved: {StripKey(err!, s.Key)}"; MessageOk = false; return; }
        var r = save(s, next);
        Message = r.Text; MessageOk = r.Ok;
    }

    public List<Line> Render(int width, bool includeMessage = true)
    {
        var cfg = current();
        var l = new List<Line>();
        var crumb = CurrentPage switch { Page.Advanced => "ADVANCED", Page.Lm => "LM SETTINGS", Page.AdapterPick => "BASIC ▸ IP ADDRESS", Page.Edit => (_returnTo switch { Page.Advanced => "ADVANCED", Page.Lm => "LM SETTINGS", _ => "BASIC" }) + " ▸ " + Editing!.Label.ToUpperInvariant(), _ => "BASIC" };
        l.Add(new Line().Add(" OPTIONS ", Theme.Title).Add(" ▸ " + crumb, Theme.Accent));
        l.Add(new Line());
        switch (CurrentPage)
        {
            case Page.Basic:
            case Page.Advanced:
            case Page.Lm:
                var page = CurrentPage switch { Page.Basic => SettingPage.Basic, Page.Lm => SettingPage.Lm, _ => SettingPage.Advanced };
                var i = 0;
                foreach (var s in SettingsCatalog.Page(page))
                {
                    i++;
                    var v = s.Get(cfg);
                    var shown = s.Choices is not null ? $"◄ {v} ►" : v;
                    l.Add(new Line().Add($"[{i,2}]", Theme.Key).Add($" {s.Label,-20}", Theme.Text).Add($"{Trim(shown, 22),-23}", Theme.Accent)
                        .Add(page != SettingPage.Basic ? Trim(s.Help, Math.Max(10, width - 50)) : (s.Live ? "" : "restart to apply"), Theme.Dim));
                    if (page == SettingPage.Basic) l.Add(new Line("      " + s.Help, Theme.Dim));
                }
                l.Add(new Line());
                if (page == SettingPage.Basic) l.Add(new Line().Add("[ A]", Theme.Key).Add("  Advanced settings (ports, logging, colours ...)", Theme.Text));
                if (page == SettingPage.Basic) l.Add(new Line().Add("[ L]", Theme.Key).Add("  LM settings sent to cabs (free play, CPU, training ...)", Theme.Text));
                if (page == SettingPage.Lm)
                {
                    l.Add(new Line("  template = as captured from a real LM. Restart, then reboot the cabs.", Theme.Dim));
                    l.Add(new Line("  Checked against a real LM's settings; not yet tested on a real cab.", Theme.Dim));
                }
                if (configPath is not null) l.Add(new Line("  Saved in " + configPath, Theme.Dim));
                break;
            case Page.AdapterPick:
                var list = adapters();
                for (var k = 0; k < list.Count; k++)
                    l.Add(new Line().Add($"[{k + 1,2}]", Theme.Key).Add($" {list[k].Address,-16}", Theme.Accent).Add(list[k].Interface, Theme.Text));
                if (list.Count == 0) l.Add(new Line("  No network adapters found.", Theme.Dim));
                l.Add(new Line().Add("[ A]", Theme.Key).Add("  auto (pick the main LAN IP each time)", Theme.Text));
                l.Add(new Line());
                l.Add(new Line("  Current: " + cfg.Listen, Theme.Dim));
                break;
            case Page.Edit:
                var e = Editing!;
                l.Add(new Line().Add("  " + e.Label + ": ", Theme.Text).Add(e.Get(cfg), Theme.Accent));
                l.Add(new Line("  " + e.Help, Theme.Dim));
                l.Add(new Line("  " + (e.Live ? "Applies right away." : "Takes effect after a restart."), Theme.Dim));
                break;
        }
        if (includeMessage && MessageLine() is { } ml) { l.Add(new Line()); l.Add(ml); }
        return l;
    }

    /// <summary>The confirmation or error from the last input, e.g. "SAVED! Applied now.".</summary>
    public Line? MessageLine()
    {
        if (Message is not { } m) return null;
        if (!MessageOk) return new Line(" " + m, Theme.Error);
        if (m == "Cancelled.") return new Line(" " + m, Theme.Dim);
        return new Line().Add(" SAVED! ", Theme.Saved).Add(" " + m, Theme.Accent);
    }

    static string StripKey(string err, string key) => err.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase) ? err[(key.Length + 1)..].Trim() : err;

    static string Trim(string s, int max) => s.Length <= max ? s : s[..Math.Max(0, max - 1)] + "…";
}
