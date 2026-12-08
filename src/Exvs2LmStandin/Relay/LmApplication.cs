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
    /// <param name="terminals">[2026-11-24] The terminal list shared by the cabs that hear each other. The live 9r, ctl 13
    /// peer list and clock mesh still require peerSync on; the list itself is also used with peerSync off so a joining
    /// cab can be sent id 3 for the cabs already here. Pass <see cref="NewTrackingHub"/> from the host (always), or
    /// <see cref="NewTerminalsFor"/> when a test only wants a hub with the mesh on.</param>
    public LmApplication(IPAddress lmAddress, ushort lmSessionPort = 48000, string? serial = null, Func<DateTimeOffset>? now = null, LmBootSettings? bootSettings = null, LmTerminalHub? terminals = null)
        => _responder = new LmBootResponder(lmAddress, lmSessionPort, serial, now)
        {
            BootSettings = bootSettings is { IsEmpty: false } ? bootSettings : null,
            // Attach a passed hub even when the mesh is off (id 3 snapshots). Tests that pass a hub and no settings
            // still get the mesh. Null or Default settings now mean on (2026-12-04).
            Terminals = terminals,
            PeerSync = bootSettings is null ? terminals is not null : LmBootSettings.PeerSyncFor(bootSettings),
            LanMatching = terminals is not null && LmBootSettings.LanMatchingFor(bootSettings),
            LiveMonitor = LmBootSettings.LiveMonitorFor(bootSettings),
            KeepNamesOnLeave = LmBootSettings.KeepNamesOnLeaveFor(bootSettings),
        };

    /// <summary>A shared terminal list used even when the peer-sync mesh is off (id 3 snapshots for a joining cab).</summary>
    public static LmTerminalHub NewTrackingHub() => new();

    /// <summary>A new shared terminal list when <paramref name="s"/> has the peer-sync mesh on, else null (the one-cab replies).</summary>
    public static LmTerminalHub? NewTerminalsFor(LmBootSettings? s) => LmTerminalHub.For(s);

    public uint LmId => _responder.LmId;
    /// <summary>The cab's terminal id once it said it (hello, ctl 13, ULG 9); 0 before.</summary>
    public uint CabId => _responder.CabId;
    /// <summary>Finished registering (ULG 22); true unless peer sync is deferring this cab's announcement.</summary>
    public bool Booted => _responder.Booted;
    /// <summary>[2026-11-25 22:10 PT] See <see cref="LmBootResponder.AnnounceAfterBoot"/>; the relay node sets it for its local cabs.</summary>
    public bool AnnounceAfterBoot { get => _responder.AnnounceAfterBoot; set => _responder.AnnounceAfterBoot = value; }

    /// <summary>[2026-11-24, GAPS G4] The cab's link went quiet (host idle drop): the cab-left notice for the other cabs
    /// (send it to them, not to this cab), and the terminal leaves the list. Null when peer sync is off or the cab
    /// already left (Exit &amp; Save) or never joined.</summary>
    public LmOutbound? LinkLost() => _responder.LinkLost();

    /// <summary>[2026-12-02] Where the late answers of a held ULG 13 go (see <see cref="LmBootResponder.DeferredSink"/>).
    /// Set by a host that can send them; null = ULG 13 is answered on arrival.</summary>
    public Action<IReadOnlyList<LmOutbound>>? DeferredSink { get => _responder.DeferredSink; set => _responder.DeferredSink = value; }
    /// <summary>The last <see cref="Handle"/> held its answer for <see cref="DeferredSink"/> (so "no answers" is not "unanswered").</summary>
    public bool LastDeferred { get; private set; }

    /// <summary>[2026-11-24] Keep the terminal list current for a message another LM answers (the relay while the hub
    /// is up: its local clock answers need the list). Sends nothing. Only presence, terminal, state, card and prepare messages.</summary>
    public void Observe(byte kind, byte[] payload)
    {
        if (_responder.Terminals is null) return;
        if (kind == ControlMessages.Kind)
        {
            if (!ControlMessages.TryParse(payload, out var ctl) || ctl.Flag != 0) return;
            if (ctl.Type is ControlMessages.TypeHello or 13 or 3) _responder.OnControl(payload);
        }
        else if (kind == SessionFraming.MessageKind && payload.Length >= 8)
        {
            var id = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(4));
            if (id is 9 or 8 or 11 or 12 or 13) _responder.OnUlg(payload, allowDefer: false); // the other LM answers; only keep the state
        }
    }
    public byte? LastState { get; private set; }

    /// <summary>
    /// Messages that carry state the LM keeps about a cab (who it is, its terminal, its status, its card),
    /// in the order they are replayed to a fresh hub after a reconnect: 0 control hello, 1 ULG 9 terminal,
    /// 2 ULG 8 status, 3 ULG 11 card, 4 ULG 12 prepare (when includePrepare: peer sync). -1 for everything else.
    /// </summary>
    public static int ResyncSlot(byte kind, byte[] payload, bool includePrepare = false)
    {
        if (kind == ControlMessages.Kind)
            return ControlMessages.TryParse(payload, out var ctl) && ctl.Flag == 0 && ctl.Type == ControlMessages.TypeHello ? 0 : -1;
        if (kind != SessionFraming.MessageKind) return -1;
        if (!(UlgEnvelope.TryUnwrap(payload, out var ulg) || UlgMessage.TryParse(payload, out ulg)) || ulg.Flag != 0) return -1;
        return ulg.Id switch { 9 => 1, 8 => 2, 11 => 3, 12 when includePrepare => 4, _ => -1 };
    }

    public IReadOnlyList<LmOutbound> Handle(byte kind, byte[] payload, out CabEvent ev, out ushort ulgId)
    {
        ev = CabEvent.None;
        ulgId = 0;
        LastDeferred = false;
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
            if (_responder.TakeDeferred()) { LastDeferred = true; return r; }
            if (r.Count > 0 || ulg.Id == UlgIds.NoticeTournamentState) return r;
            var fb = _handler.Replies(ulg);
            if (fb.Count == 0) { if (ev == CabEvent.None) ev = CabEvent.Unanswered; return Array.Empty<LmOutbound>(); }
            return fb.Select(m => new LmOutbound(SessionFraming.MessageKind, UlgEnvelope.Wrap(m), $"ulg-reply id={m.Id} flag={m.Flag} (placeholder)")).ToList();
        }

        if (kind == 4) return _responder.OnClock(payload);
        return Array.Empty<LmOutbound>();
    }
}
