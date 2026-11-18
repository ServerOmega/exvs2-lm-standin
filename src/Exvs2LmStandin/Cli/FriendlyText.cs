using System.Net.Sockets;

namespace Exvs2LmStandin.Cli;

/// <summary>Plain-English messages for the main screen: no ports, ids or hex, and a fix where one helps.</summary>
public static class FriendlyText
{
    public static string Cab(int n) => $"CAB {n}";
    public static string Joined(int n, string ip) => $"{Cab(n)} joined ({ip})";
    public static string Left(int n, int seconds) => $"{Cab(n)} left (no response for {(seconds >= 120 && seconds % 60 == 0 ? $"{seconds / 60} minutes" : $"{seconds} seconds")})";
    public static string Reconnecting(int n) => $"{Cab(n)} is reconnecting";
    public static string CardIn(int n) => $"{Cab(n)}: card inserted";
    public static string ExitSave(int n) => $"{Cab(n)}: test menu closed (Exit & Save)";
    public static string AnotherLm(string ip) => $"Another LM was found at {ip}. Close it or you'll get error 21-11.";
    public static string SeatTaken(int seat, int holder, string newcomerIp) => $"Seat {seat} is already used by {Cab(holder)}. Ignoring the second cab at {newcomerIp}: change its seat number in the test menu.";
    public static string SeatReplaced(int seat, int holder, string newcomerIp) => $"Seat {seat}: {newcomerIp} took over from {Cab(holder)}.";
    public static string SendFailed(string ip) => $"Couldn't reach {ip}. Check the network cable, Wi-Fi or firewall.";

    public static string[] AlreadyRunning(string ip) => new[]
    {
        $"Can't start: a stand-in LM is already running on {ip}.",
        "Use the one that's already open (check your taskbar or other terminals), or close it and start this again.",
    };

    /// <summary>Name for a per-IP single-instance lock (works on Windows and Linux).</summary>
    public static string InstanceLockName(string ip) => "exvs2-lm-standin-" + ip.Replace('.', '_').Replace(':', '_');

    /// <summary>Why the stand-in couldn't start listening, and what to do.</summary>
    public static string[] BindFailure(string ip, int port, SocketError? code) => code switch
    {
        SocketError.AddressAlreadyInUse => new[]
        {
            $"Can't start: port {port} is already in use.",
            "Another LM or stand-in is probably running on this PC. Close it, then start this again.",
        },
        SocketError.AddressNotAvailable => new[]
        {
            $"Can't start: {ip} isn't an IP address on this PC.",
            "Delete standin.json to pick one automatically, or set \"listen\" to one of this PC's IPs.",
        },
        SocketError.AccessDenied => new[]
        {
            $"Can't start: this PC blocked port {port}.",
            "Check your firewall or antivirus, or try running it as administrator.",
        },
        _ => new[]
        {
            $"Can't start listening on {ip} (port {port}).",
            "Check that the IP is on this PC and that no other LM is running.",
        },
    };
}
