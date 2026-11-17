using System.Runtime.InteropServices;

namespace Exvs2LmStandin.Cli.Tui;

/// <summary>Turns on ANSI/VT processing in the Windows console (conhost). Windows Terminal has it on already.</summary>
public static class WindowsConsole
{
    const int StdOutputHandle = -11;
    const uint EnableVirtualTerminalProcessing = 0x0004;

    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr GetStdHandle(int nStdHandle);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

    /// <summary>True when VT sequences will work. Always false off Windows (not needed there).</summary>
    public static bool TryEnableVt()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var h = GetStdHandle(StdOutputHandle);
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return false;
            if (!GetConsoleMode(h, out var mode)) return false;
            if ((mode & EnableVirtualTerminalProcessing) != 0) return true;
            return SetConsoleMode(h, mode | EnableVirtualTerminalProcessing);
        }
        catch { return false; }
    }
}
