using System.Text;

namespace Exvs2LmStandin.Cli.Tui;

/// <summary>How much the terminal can show.</summary>
public enum ColorMode
{
    /// <summary>No colours, no cursor movement, ASCII only (redirected output, TERM=dumb, NO_COLOR, consoleColors=false).</summary>
    None,
    /// <summary>16 ANSI colours + box drawing.</summary>
    Basic16,
    /// <summary>24-bit colour + box drawing.</summary>
    TrueColor,
}

public readonly record struct Rgb(byte R, byte G, byte B);

/// <summary>Foreground/background colour, with the nearest 16-colour ANSI codes for the fallback.</summary>
public sealed record Style(Rgb? Fg, Rgb? Bg, int Fg16, int Bg16, bool Bold = false);

public readonly record struct Segment(string Text, Style? Style = null);

/// <summary>One screen line made of styled segments. Width is counted on the visible text only.</summary>
public sealed class Line
{
    public List<Segment> Segments { get; } = new();
    public Line() { }
    public Line(string text, Style? style = null) => Add(text, style);
    public Line Add(string text, Style? style = null) { if (text.Length > 0) Segments.Add(new Segment(text, style)); return this; }
    public int Width => Segments.Sum(s => s.Text.Length);
    public string Plain => string.Concat(Segments.Select(s => s.Text));
}

/// <summary>Zeon red theme: deep red and black, white text, gold accents.</summary>
public static class Theme
{
    public static readonly Rgb Black = new(10, 10, 10);
    public static readonly Rgb DeepRed = new(120, 0, 12);
    public static readonly Rgb Red = new(200, 16, 32);
    public static readonly Rgb Gold = new(212, 175, 55);
    public static readonly Rgb White = new(240, 240, 240);
    public static readonly Rgb Grey = new(140, 140, 140);
    public static readonly Rgb DarkGrey = new(55, 55, 60);
    public static readonly Rgb Amber = new(255, 170, 0);

    // 16-colour codes: fg 30-37/90-97, bg 40-47/100-107.
    public static readonly Style Title = new(Gold, DeepRed, 93, 41, true);
    public static readonly Style TitleBar = new(White, DeepRed, 97, 41);
    public static readonly Style Border = new(Red, null, 31, 0);
    public static readonly Style Accent = new(Gold, null, 33, 0, true);
    public static readonly Style Text = new(White, null, 97, 0);
    public static readonly Style Dim = new(Grey, null, 90, 0);
    public static readonly Style Warn = new(Amber, null, 93, 0, true);
    public static readonly Style Error = new(Red, null, 91, 0, true);
    public static readonly Style Key = new(Black, Gold, 30, 43, true);
    public static readonly Style BadgeReady = new(Black, Gold, 30, 43, true);
    public static readonly Style BadgeWaiting = new(White, DeepRed, 97, 41, true);
    public static readonly Style BadgeError = new(White, Red, 97, 101, true);
    public static readonly Style BadgeConnected = new(White, DarkGrey, 97, 100);
    public static readonly Style BadgeCard = new(Black, Gold, 30, 43, true);
    public static readonly Style BadgeSearching = new(Black, Amber, 30, 103, true);
    public static readonly Style BadgeBattle = new(White, Red, 97, 101, true);
    public static readonly Style BadgeMuted = new(Grey, Black, 90, 40);
    public static readonly Style Saved = new(Black, Gold, 30, 43, true);
}

/// <summary>Box-drawing set; ASCII when colours are off.</summary>
public sealed record BoxChars(char TL, char TR, char BL, char BR, char H, char V, string Sep)
{
    public static readonly BoxChars Unicode = new('╔', '╗', '╚', '╝', '═', '║', " │ ");
    public static readonly BoxChars Ascii = new('+', '+', '+', '+', '-', '|', " | ");
    public static BoxChars For(ColorMode m) => m == ColorMode.None ? Ascii : Unicode;
}

public static class Ansi
{
    public const string Esc = "\u001b[";
    public const string Reset = "\u001b[0m";
    public const string ClearEol = "\u001b[K";
    public const string ClearBelow = "\u001b[J";
    public const string Home = "\u001b[H";
    public const string SaveCursor = "\u001b7";
    public const string RestoreCursor = "\u001b8";
    public const string AltScreenOn = "\u001b[?1049h";
    public const string AltScreenOff = "\u001b[?1049l";
    public static string MoveTo(int row1, int col1) => $"\u001b[{row1};{col1}H";

    /// <summary>
    /// Picks the colour mode. Order: consoleColors=false, redirected output, NO_COLOR or TERM=dumb give None;
    /// COLORTERM=truecolor/24bit, Windows Terminal (WT_SESSION), VS Code, or Windows with VT enabled give
    /// TrueColor; any other terminal gives Basic16.
    /// </summary>
    public static ColorMode Detect(bool consoleColors, bool outputRedirected, Func<string, string?> env, bool isWindows, bool windowsVtEnabled)
    {
        if (!consoleColors || outputRedirected) return ColorMode.None;
        if (env("NO_COLOR") is { Length: > 0 }) return ColorMode.None;
        var term = env("TERM") ?? "";
        if (term == "dumb") return ColorMode.None;
        if (isWindows) return windowsVtEnabled ? ColorMode.TrueColor : ColorMode.None;
        var ct = (env("COLORTERM") ?? "").ToLowerInvariant();
        if (ct is "truecolor" or "24bit" || env("WT_SESSION") is { Length: > 0 } || env("TERM_PROGRAM") is "vscode" or "iTerm.app" || term.Contains("direct", StringComparison.Ordinal))
            return ColorMode.TrueColor;
        return ColorMode.Basic16;
    }

    public static string Sgr(Style s, ColorMode mode)
    {
        if (mode == ColorMode.None) return "";
        var parts = new List<string>();
        if (s.Bold) parts.Add("1");
        if (mode == ColorMode.TrueColor)
        {
            if (s.Fg is { } f) parts.Add($"38;2;{f.R};{f.G};{f.B}");
            if (s.Bg is { } b) parts.Add($"48;2;{b.R};{b.G};{b.B}");
        }
        else
        {
            if (s.Fg16 != 0) parts.Add(s.Fg16.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (s.Bg16 != 0) parts.Add(s.Bg16.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        return parts.Count == 0 ? "" : Esc + string.Join(';', parts) + "m";
    }

    /// <summary>Renders a line, cut to <paramref name="width"/> visible characters and padded with spaces when <paramref name="pad"/>.</summary>
    public static string Render(Line line, ColorMode mode, int width, bool pad = false)
    {
        var sb = new StringBuilder();
        var left = width;
        foreach (var seg in line.Segments)
        {
            if (left <= 0) break;
            var t = seg.Text.Length > left ? seg.Text[..left] : seg.Text;
            if (mode == ColorMode.None) t = ToAscii(t);
            left -= t.Length;
            if (seg.Style is { } st && mode != ColorMode.None) sb.Append(Sgr(st, mode)).Append(t).Append(Reset);
            else sb.Append(t);
        }
        if (pad && left > 0) sb.Append(' ', left);
        return sb.ToString();
    }

    /// <summary>Replaces the few non-ASCII glyphs the UI uses.</summary>
    public static string ToAscii(string s)
    {
        if (s.All(c => c < 128)) return s;
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            sb.Append(c switch
            {
                '╔' or '╗' or '╚' or '╝' or '┼' => '+',
                '═' or '─' => '-',
                '║' or '│' => '|',
                '◄' => '<',
                '►' or '▸' => '>',
                '•' or '·' => '*',
                '…' => '.',
                _ => c < 128 ? c : '?',
            });
        return sb.ToString();
    }
}
