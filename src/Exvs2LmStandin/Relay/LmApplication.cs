using System.Net;
using Exvs2LmStandin.Lm;
using Exvs2LmStandin.Session;
using Exvs2LmStandin.Ulg;

namespace Exvs2LmStandin.Relay;

/// <summary>What a cab message was, for logs and the console (no ids, no card data).</summary>
public enum CabEvent { None, Hello, ExitSave, CardInserted, State, Unanswered }

/// <summary>
/// The LM application for one cab: the same decisions the stand-in host makes for a reliable
/// message (real-LM boot responder first, minimal placeholder replies as a fallback), without
/// sockets or logging. The hub runs one per cab; the relay keeps one for local fallback.
/// </summary>
public sealed class LmApplication
{
    private readonly LmBootResponder _responder;
    private readonly MinimalUlgHandler _handler = new();

    /// <param name="lmAddress">The LM address the cab sees: the relay's LAN IP, never the hub's.</param>
    /// <param name="bootSettings">Operator settings sent in the boot info (null = the captured template).</param>
    public LmApplication(IPAddress lmAddress, ushort lmSessionPort = 48000, string? serial = null, Func<DateTimeOffset>? now = null, LmBootSettings? bootSettings = null)
        => _responder = new LmBootResponder(lmAddress, lmSessionPort, serial, now) { BootSettings = bootSettings };

    public uint LmId => _responder.LmId;
    public byte? LastState { get; private set; }

    /// <summary>
    /// Messages that carry state the LM keeps about a cab (who it is, its terminal, its status, its card),
    /// in the order they are replayed to a fresh hub after a reconnect: 0 control hello, 1 ULG 9 terminal,
    /// 2 ULG 8 status, 3 ULG 11 card. -1 for everything else.
    /// </summary>
    public static int ResyncSlot(byte kind, byte[] payload)
    {
        if (kind == ControlMessages.Kind)
            return ControlMessages.TryParse(payload, out var ctl) && ctl.Flag == 0 && ctl.Type == ControlMessages.TypeHello ? 0 : -1;
        if (kind != SessionFraming.MessageKind) return -1;
        if (!(UlgEnvelope.TryUnwrap(payload, out var ulg) || UlgMessage.TryParse(payload, out ulg)) || ulg.Flag != 0) return -1;
        return ulg.Id switch { 9 => 1, 8 => 2, 11 => 3, _ => -1 };
    }

    public IReadOnlyList<LmOutbound> Handle(byte kind, byte[] payload, out CabEvent ev, out ushort ulgId)
    {
        ev = CabEvent.None;
        ulgId = 0;
        if (kind == ControlMessages.Kind)
        {
            if (!ControlMessages.TryParse(payload, out var ctl)) return Array.Empty<LmOutbound>();
            if (ctl.Flag == 0 && ctl.Type == 3) ev = CabEvent.ExitSave;
            else if (ctl.Flag == 0 && ctl.Type == ControlMessages.TypeHello) ev = CabEvent.Hello;
            return _responder.OnControl(payload);
        }

        if (kind == SessionFraming.MessageKind)
        {
            if (!(UlgEnvelope.TryUnwrap(payload, out var ulg) || UlgMessage.TryParse(payload, out ulg))) return Array.Empty<LmOutbound>();
            ulgId = ulg.Id;
            if (ulg.Id == 11 && ulg.Flag == 0) ev = CabEvent.CardInserted;
            if (ulg.Id == 8 && payload.Length > 28 && LastState != payload[28]) { LastState = payload[28]; ev = CabEvent.State; }
            var r = _responder.OnUlg(payload);
            if (r.Count > 0 || ulg.Id == UlgIds.NoticeTournamentState) return r;
            var fb = _handler.Replies(ulg);
            if (fb.Count == 0) { if (ev == CabEvent.None) ev = CabEvent.Unanswered; return Array.Empty<LmOutbound>(); }
            return fb.Select(m => new LmOutbound(SessionFraming.MessageKind, UlgEnvelope.Wrap(m), $"ulg-reply id={m.Id} flag={m.Flag} (placeholder)")).ToList();
        }

        if (kind == 4) return _responder.OnClock(payload);
        return Array.Empty<LmOutbound>();
    }
}
