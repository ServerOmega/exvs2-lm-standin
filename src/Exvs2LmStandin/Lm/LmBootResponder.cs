using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace Exvs2LmStandin.Lm;

/// <summary>One message to send: c4 kind (0 control, 2 ULG, 4 clock), payload, and an optional delay.</summary>
/// <summary>ToOthers: the real LM relays this to every other linked cab (terminal hub), not the requester.</summary>
/// <summary>BootedOnly (with ToOthers): only to cabs that finished registering (ULG 22), see <see cref="LmBootResponder.AnnounceAfterBoot"/>.</summary>
public sealed record LmOutbound(byte Kind, byte[] Payload, string Why, int DelayMs = 0, bool ToOthers = false, bool BootedOnly = false);

/// <summary>
/// Replays the real LM's behaviour from a fresh cab boot (capture 2026-11-17 13:36 PT):
/// <code>
/// cab ctl 2 (hello)        -> ctl 2 reply (+20 = 0x12, +24 = 1)
/// cab ctl 13               -> ctl 0 (cab id), ctl 0 (LM id), ctl 13 reply (+16 = 1)
/// cab ULG 10 / 16 / 17 / 9 -> 10r (1136 B), 16r (640 B), 17r (32 B), push 3 (240 B), 9r (3688 B)
/// cab kind 4 clock x2      -> kind 4 40 B (cab target), kind 4 128 B (LM target)
/// cab ULG 22               -> 22r (88 B), then ~4.6 s later push ULG 15 (456 B)
/// cab ULG 8 (state)        -> 4 + 31 (state 10: 31 only; 2->2, 11->3, 6->11, 8->6, 5->10, others echoed)
/// cab ULG 12               -> 6 (echo, also spread to every other cab) + 31
/// cab ULG 27 / 29 (live)   -> 31 (+12 = 1 for 27, 0 for 29); 27 also gets the id 28 to every cab unless LiveMonitor is off (default on, 2026-12-02)
/// Every 31 return ends with the request's last 8 bytes (the cab matches the return to its call by them).
/// </code>
/// With <see cref="Terminals"/> and <see cref="PeerSync"/> on (lmSettings.peerSync, default on since 2026-12-04; GAPS-20261124 G1/G2/G4), as the official LM
/// (with peerSync off every reply is the one-cab template, as in da595d9):
/// <code>
/// cab ctl 13               -> every listed cab: ctl 0 per terminal [joining terminals, LM, the others] + 13 reply
/// cab ULG 9                -> 9r built from the terminal list (one 204 B slot per terminal, card entry from 11/12)
/// cab ctl 3 / link lost    -> ctl 0 (+16 0x20e340, +24 the cab) to every other cab; the terminal leaves the list
/// </code>
/// cab kind 4 own list      -> relayed to every other listed cab (+12 = LM id) and kept to answer their probes for it (G5)
/// cab kind 4 probe (cab X) -> X's last own list (120/128 B), or the 40 B answer until X has sent one
/// [2026-11-25] The clock mesh is part of peer sync (it was behind lmSettings.lanMatching): a cab that is told about
/// other terminals (ctl 0 list, 9r slots) probes each of them and does not finish registering (no ULG 22, ULG 10 again
/// after 5 s) when a probe for another cab gets the 40 B self answer. That retry, then black screens on cabs 2-4, is
/// what the live multi-cab 9r did on 2026-11-25 (09:45 and 13:15 PT); the official LM answers those probes with the
/// other cab's list (pass-through 2026-11-24).
/// Replies end with the request's last 8 bytes (the LM echoes them). Large payloads go out as c0 fragments.
/// </summary>
public sealed class LmBootResponder
{
    private readonly Func<DateTimeOffset> _now;
    private readonly long _startTicks = Environment.TickCount64;

    public IPAddress LmAddress { get; }
    public ushort LmSessionPort { get; }
    public byte[] Serial { get; }
    public uint LmId { get; }
    public uint CabId { get; private set; }
    public ulong Notice15DelayMs { get; set; } = 4500;
    /// <summary>Operator settings patched into 10r and 9r (docs/PROTOCOL.md §5). Null/empty = the captured bytes.</summary>
    public LmBootSettings? BootSettings { get; set; }
    /// <summary>[2026-11-24] The store's terminal list shared by the cabs of one LM. With <see cref="PeerSync"/> on it
    /// also drives the live 9r, the ctl 13 peer list, cab-left notices and the clock mesh. With it off (or a list
    /// attached and PeerSync set false) those replies stay the one-cab template, but ULG 9 still records each cab here
    /// so a newcomer can be sent id 3 for the cabs already listed.</summary>
    public LmTerminalHub? Terminals { get; set; }
    /// <summary>Official-LM mesh (ctl 13 peer list to every cab, cab-left notices, clock mesh). Default is "on when
    /// <see cref="Terminals"/> is set" so existing tests that only attach a hub keep mesh behaviour. The host sets this
    /// from <see cref="LmBootSettings.PeerSyncFor"/> (default on since 2026-12-04).</summary>
    public bool PeerSync { get => _peerSync ?? Terminals is not null; set => _peerSync = value; }
    private bool? _peerSync;
    /// <summary>[2026-11-25 fix] The shared terminal list is used only with the peer-sync mesh on. With it off every reply
    /// (9r table, ctl 13, exit, link lost) is the da595d9 one-cab answer even if a list is attached: the live multi-cab
    /// 9r black-screened cabs 2-4 (13:15 PT).</summary>
    private LmTerminalHub? Mesh => PeerSync ? Terminals : null;

    /// <summary>[2026-11-29, EXV-43] The official LM's store state (records, teams, entry order; see <see cref="LmLocalGroup"/>).
    /// Shared by the cabs of one terminal list with peer sync on; with it off every cab has its own (each cab is told
    /// it is the only terminal, and cabs of other stores can share a list, with the same ids and seats).</summary>
    public LmLocalGroup Local => Mesh?.Local ?? _ownLocal;
    private readonly LmLocalGroup _ownLocal = new();

    /// <summary>[2026-11-25 22:10 PT] Peer sync, announced only after boot. Live with the official-style mesh (16:43,
    /// 21:53, 22:06 PT) the first cab booted every time and each later cab, the ones told about other cabs during their
    /// boot, stalled after their own clock list (no ULG 22) and black-screened. With this on, every cab boots exactly as
    /// the first one did (ctl 13 list = itself + the LM, 9r = only itself, its clock list kept but not relayed), and on
    /// its ULG 22 the LM tells it about the cabs already booted and tells them about it, the way a running cab hears
    /// about a newcomer (ctl 0 peer list, ULG 3, clock lists). Relays during a boot go only to booted cabs.</summary>
    public bool AnnounceAfterBoot { get; set; }
    private bool Deferring => AnnounceAfterBoot && Mesh is not null;
    /// <summary>The cab finished registering (ULG 22) since its last hello; true when not deferring.</summary>
    public bool Booted => !Deferring || CabId == 0 || Terminals!.IsBooted(CabId);
    /// <summary>[2026-11-24] In-store (LAN) matching support (GAPS G5/M1). Since 2026-11-25 the clock mesh it used to switch
    /// on comes with <see cref="PeerSync"/> (a listed cab must be able to clock-sync with the others), so this changes no
    /// reply for now; kept for the settings file and later in-store matching work.</summary>
    public bool LanMatching { get; set; }

    public LmBootResponder(IPAddress lmAddress, ushort lmSessionPort = 48000, string? serial = null, Func<DateTimeOffset>? now = null)
    {
        LmAddress = lmAddress;
        LmSessionPort = lmSessionPort;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        Serial = new byte[12];
        if (!string.IsNullOrEmpty(serial)) Encoding.ASCII.GetBytes(serial.Length > 12 ? serial[..12] : serial).CopyTo(Serial, 0);
        var o = lmAddress.GetAddressBytes();
        LmId = 0x00026440u | ((uint)o[^1] << 24);
    }

    // ---------- helpers ----------
    private static byte[] Hex(string h) => Convert.FromHexString(h);
    private static void U32(byte[] b, int off, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(off, 4), v);
    private static uint R32(byte[] b, int off) => b.Length >= off + 4 ? BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(off, 4)) : 0;
    private static void U16(byte[] b, int off, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(off, 2), v);
    private static void EchoTail(byte[] reply, byte[] request)
    {
        if (request.Length >= 8 && reply.Length >= 8) request.AsSpan(request.Length - 8).CopyTo(reply.AsSpan(reply.Length - 8));
    }

    private static byte[] Header(int size, ushort id, ushort flag)
    {
        var b = new byte[size];
        U32(b, 0, (uint)size); U16(b, 4, id); U16(b, 6, flag);
        return b;
    }

    private uint UnixNow => (uint)_now().ToUnixTimeSeconds();
    private ulong UptimeMicros => (ulong)Math.Max(1, Environment.TickCount64 - _startTicks) * 1000UL;
    private static ulong ClockMicros => (ulong)Environment.TickCount64 * 1000UL;

    // ---------- control (kind 0) ----------
    public IReadOnlyList<LmOutbound> OnControl(byte[] p)
    {
        if (p.Length < 8) return Array.Empty<LmOutbound>();
        var type = BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4));
        var flag = BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(6));
        if (flag != 0) return Array.Empty<LmOutbound>();
        switch (type)
        {
            case 2:
            {
                if (R32(p, 28) != 0) CabId = R32(p, 28);
                Mesh?.Rebooted(CabId);
                if (Mesh is null && CabId != 0) _ownLocal.Unregister(CabId); // a new session: it registers again (ULG 9)
                var r = Header(40, 2, 1);
                U32(r, 20, 0x12); U32(r, 24, 1);
                EchoTail(r, p);
                return new[] { new LmOutbound(0, r, "control-reply type=2") };
            }
            case 13:
            {
                if (R32(p, 28) != 0) CabId = R32(p, 28);
                var r = Header(32, 13, 1);
                U32(r, 16, 1);
                EchoTail(r, p);
                if (Deferring && CabId != 0)
                {
                    Mesh!.Join(this, CabId);
                    return new[]
                    {
                        new LmOutbound(0, SessionRequest(CabId, withContext: true), "control-request type=0 (cab)"),
                        new LmOutbound(0, SessionRequest(LmId, withContext: true), "control-request type=0 (lm)"),
                        new LmOutbound(0, r, "control-reply type=13"),
                    };
                }
                if (Mesh is { } mesh && CabId != 0)
                {
                    mesh.Join(this, CabId);
                    // Official LM (pass-through 2026-11-24, 170 of these): on each cab's ctl 13 every listed cab, the
                    // newcomer included, gets the same list: the terminals still joining (ctl 13, no ULG 9 yet; usually
                    // just the newcomer), the LM, then the other terminals, each part in join order.
                    var all = mesh.Snapshot();
                    var ids = all.Where(t => !t.HasInfo || t.Id == CabId).Select(t => t.Id).ToList();
                    ids.Add(LmId);
                    ids.AddRange(all.Where(t => t.HasInfo && t.Id != CabId).Select(t => t.Id));
                    var outs = ids.Select(id => new LmOutbound(0, SessionRequest(id, withContext: true), id == CabId ? "control-request type=0 (cab)" : id == LmId ? "control-request type=0 (lm)" : "control-request type=0 (peer)")).ToList();
                    outs.Add(new LmOutbound(0, r, "control-reply type=13"));
                    outs.AddRange(ids.Select(id => new LmOutbound(0, SessionRequest(id, withContext: true), "control-relay type=0 (peer list)", ToOthers: true)));
                    return outs;
                }
                return new[]
                {
                    new LmOutbound(0, SessionRequest(CabId), "control-request type=0 (cab)"),
                    new LmOutbound(0, SessionRequest(LmId), "control-request type=0 (lm)"),
                    new LmOutbound(0, r, "control-reply type=13"),
                };
            }
            case 3:
            {
                // Test menu "Exit & Save" (cab sends ULG 8 state 11 + ctl 3). Real LM (10 of 10 captures):
                // ctl 0 request (+16 0x20e340, +24 cab id) and a ctl 3 reply with +16 = 1. We sent +16 = 0 and the cab crashed.
                if (R32(p, 24) != 0) CabId = R32(p, 24);
                var req = LeaveNotice(CabId, withContext: Mesh is not null);
                if (Mesh is null) U32(req, 12, 0x27E);
                var r = Header(32, 3, 1);
                U32(r, 16, 1);
                EchoTail(r, p);
                if (Mesh is { } left)
                {
                    left.Leave(this, CabId);
                    // Official LM (2026-11-24): the same notice goes to every other linked cab too, before the 3/1 reply,
                    // and the terminal leaves the table (it is appended again when it rejoins).
                    return new[]
                    {
                        new LmOutbound(0, req, "control-request type=0 (exit)"),
                        new LmOutbound(0, (byte[])req.Clone(), "control-relay type=0 (cab left: exit)", ToOthers: true),
                        new LmOutbound(0, r, "control-reply type=3"),
                    };
                }
                _ownLocal.Unregister(CabId);
                return new[] { new LmOutbound(0, req, "control-request type=0 (exit)"), new LmOutbound(0, r, "control-reply type=3") };
            }
            default:
            {
                var r = Header(32, type, 1);
                U32(r, 16, 1); // real LM replies to ctl 3 and 13 both carry +16 = 1
                EchoTail(r, p);
                return new[] { new LmOutbound(0, r, $"control-reply type={type}") };
            }
        }
    }

    /// <summary>The terminal-gone notice (ctl 0, +16 0x20e340, +24 the departed id). +12 is LM junk (0x27e in the boot
    /// captures, 0x1e0 on 2026-11-24). Peer sync uses 0x1e0; the legacy ctl-3 path overrides it to 0x27e.</summary>
    public static byte[] LeaveNotice(uint id, bool withContext = false)
    {
        var req = Header(40, 0, 0);
        U32(req, 12, 0x1E0);
        U32(req, 16, 0x0020E340);
        U32(req, 24, id);
        if (withContext) RequestContext.CopyTo(req, 32);
        return req;
    }

    /// <summary>Notice for the other cabs when this responder's cab went quiet (host idle drop). Removes the terminal;
    /// null when peer sync is off or the cab never joined (or already left).</summary>
    public LmOutbound? LinkLost()
    {
        if (Mesh is null && CabId != 0) _ownLocal.Unregister(CabId);
        if (Mesh is not { } hub || CabId == 0 || !hub.Leave(this, CabId)) return null;
        return new LmOutbound(0, LeaveNotice(CabId, withContext: true), "control-relay type=0 (cab left: link lost)", ToOthers: true);
    }

    public static byte[] SessionRequest(uint id, bool withContext = false)
    {
        var r = Header(40, 0, 0);
        U32(r, 16, 0x0020E310);
        U32(r, 24, id);
        if (withContext) RequestContext.CopyTo(r, 32);
        return r;
    }

    /// <summary>[2026-11-25 16:43 PT] The last 8 bytes of every ctl 0 request the LM starts (peer list +16 0x20e310,
    /// cab-left +16 0x20e340). The official LM puts a nonzero context there (a pointer on its side, the same for the
    /// whole run, 188 of 188 in the 2026-11-24 pass-through) and each cab answers every request with a ctl 0/1 that
    /// echoes it (+12 = 1), within about 30 ms. Ours sent zeros: in the 16:43 PT peerSync-on boot the 4 cabs answered
    /// none of the 40 peer-list requests (official run: 40 of 40), and cabs 2-4, the ones told about other cabs, stopped after their own clock
    /// list (no ULG 22) and retried 5 s later. Any stable nonzero value: the cab only echoes it.</summary>
    /// [2026-11-25 21:53 PT] One context for everything the LM starts: the official LM uses the same 8 bytes on its ctl 0
    /// requests and on its ULG pushes (3, 15; the cab's ULG 31 / ctl 0/1 answers echo it). Ours had 40004d4c on ctl 0
    /// and the push templates' 400159cc; now both use the templates' value.
    public static readonly byte[] RequestContext = Convert.FromHexString(LmTemplates.TerminalInfo3)[^8..];

    /// <summary>Deferred peer sync, on this cab's first ULG 22: mark it booted, then send it and every booted cab the
    /// official peer list (this cab, the LM, the other booted cabs), ULG 3 both ways, and the clock lists both ways.</summary>
    private List<LmOutbound> AnnounceBooted()
    {
        var hub = Terminals!;
        hub.SetBooted(CabId);
        var others = hub.Snapshot().Where(t => t.Booted && t.HasInfo && t.Id != CabId).ToList();
        var outs = new List<LmOutbound>();
        if (others.Count == 0) return outs;
        var ids = new List<uint> { CabId, LmId };
        ids.AddRange(others.Select(t => t.Id));
        foreach (var id in ids)
            outs.Add(new LmOutbound(0, SessionRequest(id, withContext: true), id == CabId ? "control-request type=0 (cab, booted)" : id == LmId ? "control-request type=0 (lm, booted)" : "control-request type=0 (peer, booted)"));
        foreach (var id in ids)
            outs.Add(new LmOutbound(0, SessionRequest(id, withContext: true), "control-relay type=0 (peer list, booted)", ToOthers: true, BootedOnly: true));
        if (hub.Snapshot().FirstOrDefault(t => t.Id == CabId) is { HasInfo: true } me)
            outs.Add(new LmOutbound(2, TerminalInfo3(me.Id, me.Index, me.Ip, me.Port), "ulg-relay id=3 (booted terminal)", ToOthers: true, BootedOnly: true));
        foreach (var t in others)
            outs.Add(new LmOutbound(2, TerminalInfo3(t.Id, t.Index, t.Ip, t.Port), "ulg-push id=3 (booted terminal)"));
        if (hub.ClockListOf(CabId) is { } mine)
        {
            var fwd = (byte[])mine.Clone(); U32(fwd, 12, LmId);
            outs.Add(new LmOutbound(4, fwd, $"clock-relay {fwd.Length} (cab list, booted)", ToOthers: true, BootedOnly: true));
        }
        foreach (var t in others)
        {
            if (t.ClockList is not { } theirs) continue;
            var fwd = (byte[])theirs.Clone(); U32(fwd, 12, LmId);
            outs.Add(new LmOutbound(4, fwd, $"clock-relay {fwd.Length} (cab list of a booted cab)"));
        }
        return outs;
    }

    // ---------- ULG (kind 2) ----------
    /// <summary>
    /// [2026-12-02] Where the late replies of a deferred ULG 13 go (the host sends them to this cab, and to the others for
    /// the ToOthers ones). Null = every ULG 13 is decided on arrival, as before. With it set and the peer-sync mesh on,
    /// ULG 13 is held for <see cref="LmLocalGroup.DecideWindowMs"/> and the burst is decided in seat order (the lower seat
    /// opens the team, like the official LM); <see cref="OnUlg"/> then returns nothing and <see cref="TakeDeferred"/> is true.
    /// </summary>
    public Action<IReadOnlyList<LmOutbound>>? DeferredSink { get; set; }
    private bool _deferred;
    /// <summary>True once after an <see cref="OnUlg"/> that queued its answer for <see cref="DeferredSink"/> (not "unanswered").</summary>
    public bool TakeDeferred() { var d = _deferred; _deferred = false; return d; }

    /// <summary>[2026-12-02] LGLiveRecvCheck reply (id 28 to every cab, 128 B) like the official LM: see <see cref="LiveCheck28"/>.
    /// On by default (2026-12-02 decision; set false for the old behaviour, a 31 only): the official LM sends it and the
    /// stand-in is meant to match it, but no cab has been run against it yet.</summary>
    public bool LiveMonitor { get; set; } = true;

    /// <summary>[2026-12-05] See <see cref="LmBootSettings.KeepNamesOnLeave"/>. Off by default (the official LM's behavior).</summary>
    public bool KeepNamesOnLeave { get; set; }

    /// <summary>[2026-12-05] True for a ULG 8 leave message (type 5) that resets the seat (a1 != 0) and wipes the name (a2 = 0).</summary>
    public static bool WantsKeptName(byte[] p) =>
        p.Length >= 44 && R32(p, 28) == 5 && R32(p, 36) != 0 && R32(p, 40) == 0
        && System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4)) == 8;

    /// <summary>[2026-12-05] The same message with a2 = 1 (a copy), or <paramref name="p"/> itself when it is not such a leave
    /// message. The relay applies it to what it forwards to a hub's LM, so a hub keeps the name too.</summary>
    public static byte[] KeepNameOnLeave(byte[] p)
    {
        if (!WantsKeptName(p)) return p;
        var c = (byte[])p.Clone();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(40), 1);
        return c;
    }

    public IReadOnlyList<LmOutbound> OnUlg(byte[] p, bool allowDefer = true)
    {
        _deferred = false;
        if (p.Length < 8) return Array.Empty<LmOutbound>();
        var id = BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4));
        var flag = BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(6));
        if (flag != 0) return Array.Empty<LmOutbound>(); // id 31 flag 1 = cab app-ack
        switch (id)
        {
            case 10:
            {
                var r = Hex(LmTemplates.BootInfoReply10);
                BootSettings?.ApplyTo10(r);
                U32(r, 16, UnixNow);
                EchoTail(r, p);
                return new[] { new LmOutbound(2, r, "ulg-reply id=10 flag=1 (boot info)") };
            }
            case 16:
            {
                var r = Hex(LmTemplates.LmInfoReply16);
                Serial.CopyTo(r, 12);
                EchoTail(r, p);
                return new[] { new LmOutbound(2, r, "ulg-reply id=16 flag=1 (lm info)") };
            }
            case 17:
            {
                var r = Header(32, 17, 1);
                EchoTail(r, p);
                return new[] { new LmOutbound(2, r, "ulg-reply id=17 flag=1") };
            }
            case 9:
            {
                var cabId = R32(p, 24) != 0 ? R32(p, 24) : CabId;
                if (cabId != 0) CabId = cabId;
                var index = R32(p, 28);
                var ip = R32(p, 32);
                var port = R32(p, 48);
                // Track this cab even when the peer-sync mesh is off, so a newcomer can be told about the
                // cabs already here (id 3). Live 2026-11-25 15:13 PT: earlier cabs listed later ones from the
                // id 3 relay, but the later cabs never got id 3 for the earlier ones; 9r stayed the one-cab
                // template because peerSync was off (bootSettings null after a data copy).
                // [2026-11-29, EXV-43] The official LM's registration rules first (result 1 duplicate id or seat, 2 seat
                // at or above the store's connection count, 3 locked). A refused cab gets only the 9r with the result:
                // no ULG 3 to anyone, and it is not listed.
                var reg = (byte[])p.Clone();
                if (reg.Length >= 28) U32(reg, 24, cabId);
                var result = Local.Register(this, reg, TotalConnections, SeatGroupOf);
                if (result != 0)
                {
                    var refused = Header(TerminalTableSize, 9, 1);
                    U32(refused, 12, (uint)result);
                    EchoTail(refused, p);
                    return new[] { new LmOutbound(2, refused, $"ulg-reply id=9 flag=1 (terminal table, refused: result {result})") };
                }
                Terminals?.SetInfo(this, cabId, index, ip, port);
                var outs = new List<LmOutbound>
                {
                    new(2, TerminalInfo3(cabId, index, ip, port), "ulg-push id=3 (terminal info)"),
                };
                if (!Deferring) outs.Add(new(2, TerminalInfo3(cabId, index, ip, port), "ulg-relay id=3 (new terminal)", ToOthers: true));
                // Official LM (pass-through 2026-11-24, every boot): the newcomer gets only its own id 3; it learns the
                // earlier cabs from the ctl 0 peer list, the live 9r and the probe answers (peerSync). So the extra id 3
                // below is only a mesh-off stopgap; live 2026-11-25 16:17 PT it did not make later cabs list earlier ones.
                if (Mesh is null && Terminals is { } listed)
                {
                    foreach (var t in listed.Snapshot())
                    {
                        if (!t.HasInfo || t.Id == 0 || t.Id == cabId) continue;
                        outs.Add(new LmOutbound(2, TerminalInfo3(t.Id, t.Index, t.Ip, t.Port), "ulg-push id=3 (already listed)"));
                    }
                }
                outs.Add(new LmOutbound(2, TerminalTable9(p, cabId, index, ip, port), "ulg-reply id=9 flag=1 (terminal table)"));
                return outs;
            }
            case 22:
            {
                var r = Hex(LmTemplates.SoftwareVersionReply22);
                LmAddress.GetAddressBytes().CopyTo(r, 16);
                U32(r, 32, LmSessionPort);
                EchoTail(r, p);
                var n = Hex(LmTemplates.Notice15);
                var done = new List<LmOutbound> { new(2, r, "ulg-reply id=22 flag=1 (software version)") };
                if (Deferring && CabId != 0 && !Terminals!.IsBooted(CabId)) done.AddRange(AnnounceBooted());
                done.Add(new LmOutbound(2, n, "ulg-push id=15", (int)Notice15DelayMs));
                return done;
            }
            case 8:
            {
                // [2026-11-29, EXV-43] Status message (body: terminal, type, a0, a1, a2). Every type now goes through the
                // official LM's own table (LmLocalGroup.SimpleMessage): it updates the store state and tells every terminal
                // the LM's code for it, or nobody. Before, unknown types were echoed as the code, so "in game" (3) reached
                // the other cabs as "this terminal left" (code 3) and they dropped the cab from their lists.
                var state = p.Length > 28 ? p[28] : (byte)0;
                Mesh?.SetState(CabId, state);
                var ack = Return31(p);
                var term = R32(p, 24) != 0 ? R32(p, 24) : CabId;
                // [2026-12-05] Type 5 with a seat reset (a1 != 0) and a2 = 0 makes every cab wipe that seat's name block. With the
                // hook's free-play-never-ends patch the loser (a1 = 1) or a dropped match (a1 = 2) plays on without a card
                // entry, so it kept a blank name. a2 = 1 is what the official LM spreads when the rental goes on: the seat is
                // reset and the name stays.
                var a2 = R32(p, 40);
                if (KeepNamesOnLeave && WantsKeptName(p)) a2 = 1;
                var spread = Local.SimpleMessage(term, R32(p, 28), R32(p, 32), R32(p, 36), a2);
                if (spread is null) return new[] { new LmOutbound(2, ack, $"ulg-reply id=31 flag=1 (state {state}: no spread)") };
                var r = Spread4(spread);
                return new[]
                {
                    new LmOutbound(2, r, $"ulg-reply id=4 (state {state}->{spread.Code})"),
                    new LmOutbound(2, ack, "ulg-reply id=31 flag=1"),
                    new LmOutbound(2, (byte[])r.Clone(), $"ulg-relay id=4 (state {spread.Code})", ToOthers: true, BootedOnly: Deferring),
                };
            }
            case 11:
            {
                // Card insert. Real LM (all captures): id 5 = the request echoed (+12 first 4 chip-id chars,
                // +16 0x6d6000, +64 = 1) and an id 11 flag-1 reply (32 B, +12 = 2). Id 5 is also relayed to the other cabs.
                // [2026-11-29, EXV-43] Official rules: +12 = 1 (refused, no id 5 to anyone) for an unknown terminal or a
                // chip id that any terminal already holds (the same card on two cabs, or inserted twice).
                var term = R32(p, 24) != 0 ? R32(p, 24) : CabId;
                var result = Local.EntryCard(term, p);
                var r = Header(32, 11, 1);
                U32(r, 12, (uint)result);
                EchoTail(r, p);
                if (result != 2) return new[] { new LmOutbound(2, r, $"ulg-reply id=11 flag=1 (refused: result {result})") };
                var five = EntryCard5(p);
                Mesh?.SetCard(CabId, p);
                return new[]
                {
                    new LmOutbound(2, five, "ulg-reply id=5 (entry card)"),
                    new LmOutbound(2, r, "ulg-reply id=11 flag=1"),
                    new LmOutbound(2, (byte[])five.Clone(), "ulg-relay id=5 (entry card)", ToOthers: true, BootedOnly: Deferring),
                };
            }
            case 12:
            {
                // [2026-11-29, EXV-43] Official LM: accepted only while the seat has not prepared yet (entry state 0);
                // a repeat (continue, rematch) is ignored: no id 6 to anyone, so no cab redoes its name.
                if (!Local.EntryPrepare(WithTerminal(p)))
                    return new[] { new LmOutbound(2, Return31(p), "ulg-reply id=31 flag=1 (prepare ignored: already prepared or unknown)") };
                Mesh?.SetPrepare(CabId, p);
                var r = (byte[])p.Clone();
                U16(r, 4, 6);
                U32(r, 12, 0x1D8);
                U32(r, 16, 0x006D6EE0);
                // Official LM via the pass-through (2026-11-24): id 6 (LGSpreadPrepare) goes to every cab, not only the
                // requester, like ids 3/4/5; the other cabs got nothing from the built-in LM.
                return new[]
                {
                    new LmOutbound(2, r, "ulg-reply id=6 (entry prepare echo)"),
                    new LmOutbound(2, Return31(p), "ulg-reply id=31 flag=1"),
                    new LmOutbound(2, (byte[])r.Clone(), "ulg-relay id=6 (spread prepare)", ToOthers: true, BootedOnly: Deferring),
                };
            }
            case 13:
            {
                // [2026-11-29, EXV-43] LGDecideTeam (in-store Team Up; capture 2026-11-27 06:37 PT, 4 of 4 answered like
                // this): body terminal, seat group, partner seat (-1 = anyone), auto-partner byte. The return (32 B) has
                // +12 = 2 and +16 = 1 when the seat opened a team, 0 when it joined one; every terminal gets id 4 code 8
                // (team number, seat group, wanted partner). A seat already in a team gets the return only.
                // [2026-12-02] Same-tick requests are decided in seat order (see LmLocalGroup.DecideWindowMs): when the host
                // can take late replies, hold this one for the window and answer through DeferredSink.
                var term = R32(p, 24) != 0 ? R32(p, 24) : CabId;
                var req = (byte[])p.Clone();
                if (allowDefer && Mesh is not null && DeferredSink is { } sink && Local.DeferDecide(term, () => sink(DecideReply(req, term))))
                {
                    _deferred = true;
                    return Array.Empty<LmOutbound>();
                }
                return DecideReply(p, term);
            }
            case 14:
                // [2026-11-29, EXV-43] LGEntryMatching (in-store room entry). The official LM always returns an empty
                // response; the room it would build (id 4 code 9, then ULG 7 start in game) is not modelled yet (no
                // capture). The return at least ends the cab's call.
                return new[] { new LmOutbound(2, Return31(p), "ulg-reply id=31 flag=1 (entry matching: no room engine)") };
            case 27:
            case 29:
                // LGLiveRecvCheck / LGLiveAddInfo (one cab per match, at loading). The official LM returns a 31 for each
                // (+12 = 1 for 27, 0 for 29) and broadcasts id 28 to every cab; the built-in LM left both unanswered.
                // [2026-12-02] With LiveMonitor on (default), the 27 also gets the id 28 (to this cab and every other cab, before the
                // 31, as in the 12-02 capture). The official LM sends a second 28 after the 29 to some cabs only; which
                // ones differs between matches in the capture, so that one is not reproduced.
                {
                    var r = Return31(p);
                    if (id == 27) U32(r, 12, 1);
                    var live = new List<LmOutbound>();
                    if (LiveMonitor && id == 27 && p.Length >= 52)
                    {
                        var m = LiveCheck28(p);
                        live.Add(new LmOutbound(2, m, "ulg-reply id=28 (live check)"));
                        live.Add(new LmOutbound(2, (byte[])m.Clone(), "ulg-relay id=28 (live check)", ToOthers: true, BootedOnly: Deferring));
                    }
                    live.Add(new LmOutbound(2, r, $"ulg-reply id=31 flag=1 (live {id})"));
                    return live;
                }
            default:
                return Array.Empty<LmOutbound>();
        }
    }

    /// <summary>The answers to one ULG 13: the 13 return and, when the store state changed, id 4 code 8 to every cab.</summary>
    private IReadOnlyList<LmOutbound> DecideReply(byte[] p, uint term)
    {
        var auto = p.Length > 36 ? p[36] : (byte)0;
        var (_, teamFlag, spread) = Local.DecideTeam(term, R32(p, 28), p.Length >= 36 ? R32(p, 32) : uint.MaxValue, auto, SeatGroupSizes);
        var r = Header(32, 13, 1);
        U32(r, 12, 2);
        r[16] = teamFlag;
        EchoTail(r, p);
        if (spread is null) return new[] { new LmOutbound(2, r, "ulg-reply id=13 flag=1 (decide team: no change)") };
        var four = Spread4(spread);
        return new[]
        {
            new LmOutbound(2, four, $"ulg-reply id=4 (team {spread.A0})"),
            new LmOutbound(2, r, $"ulg-reply id=13 flag=1 (decide team, flag {teamFlag})"),
            new LmOutbound(2, (byte[])four.Clone(), $"ulg-relay id=4 (team {spread.A0})", ToOthers: true, BootedOnly: Deferring),
        };
    }

    /// <summary>
    /// [2026-12-02] ULG 28 (LGLiveCheckResponce, 128 B, flag 0) as the official LM built it for a ULG 27 in the 12-02
    /// captures (four matches, same shape every time). Dwords: +16 0x6d5a00, +24 1, +28 and the port at +48 copied from
    /// the request, +32 an address word (bytes 0x0a, the LM address' last octet, 0, the cab address' last octet), then two
    /// more entries for the LM itself (address word 0x0a, last octet, 0, 2; port = the LM's session port; flag 2, the last 0),
    /// +116 0x7fffffff. +12 and +120/+124 were stack leftovers in the capture (different every match); +12 is 0 here and
    /// +120 carries <see cref="ProcessWord"/>.
    /// </summary>
    public byte[] LiveCheck28(byte[] request)
    {
        var r = Header(128, 28, 0);
        var lmWord = 0x0Au | ((uint)LmAddress.GetAddressBytes()[^1] << 8);
        U32(r, 16, 0x006D5A00);
        U32(r, 24, 1);
        U32(r, 28, R32(request, 28));
        U32(r, 32, lmWord | (R32(request, 32) >> 24 << 24));
        U32(r, 48, R32(request, 48));
        U32(r, 52, 2);
        U32(r, 60, lmWord | (2u << 24)); U32(r, 76, LmSessionPort); U32(r, 80, 2);
        U32(r, 88, lmWord | (2u << 24)); U32(r, 104, LmSessionPort);
        U32(r, 116, 0x7FFFFFFF);
        U32(r, 120, ProcessWord);
        return r;
    }

    /// <summary>
    /// [2026-12-02] A fixed nonzero value for words the official LM leaves unset (stack leftovers): the same in every
    /// message of one LM process, different between processes in the captures. Chosen once per process; cabs ignore it.
    /// </summary>
    public static uint ProcessWord { get; set; } = (uint)Random.Shared.NextInt64(0x01000000, 0x7FFFFFFF);

    /// <summary>The 32 B return (id 31 flag 1) the official LM sends for calls without a value: zeros, then the
    /// request's last 8 bytes, which the cab uses to match the return to its call.</summary>
    public static byte[] Return31(byte[] request)
    {
        var r = Header(32, 31, 1);
        EchoTail(r, request);
        return r;
    }

    public static byte[] EntryCard5(byte[] request)
    {
        var r = new byte[80];
        request.AsSpan(0, Math.Min(80, request.Length)).CopyTo(r);
        U32(r, 0, 80);
        U16(r, 4, 5); U16(r, 6, 0);
        request.AsSpan(28, 4).CopyTo(r.AsSpan(12));
        U32(r, 16, 0x006D6000);
        U32(r, 64, 1);
        r.AsSpan(68).Clear();
        return r;
    }

    public byte[] TerminalInfo3(uint cabId, uint index, uint ip, uint port)
    {
        var r = Hex(LmTemplates.TerminalInfo3);
        U32(r, 12, cabId); U32(r, 24, cabId); U32(r, 28, index); U32(r, 36, ip); U32(r, 52, port);
        return r;
    }

    /// <summary>[2026-11-29] The 9r terminal table: 16 slots of 204 B (the LM's records) from +16, the slot count at
    /// +3280, then up to 16 local teams of 24 B from +3284 (team number, seat group, two members, member count, auto
    /// partner, open, searching, in room) and the team count at +3668.</summary>
    public const int Table9Slot0 = 16, Table9SlotSize = LmLocalGroup.RecordSize, Table9Slots = LmLocalGroup.MaxRecords;
    public const int TerminalTableSize = 3688, Table9Count = 3280, Table9Team0 = 3284, Table9TeamSize = 24, Table9TeamCount = 3668;

    /// <summary>The store's seat settings as this LM sends them (10r settingFile[0]: the template with the operator's
    /// lmSettings): total connections, last seat group, and seats per group.</summary>
    private byte[] Settings10 => _settings10 ??= BuildSettings10();
    private byte[]? _settings10;
    private byte[] BuildSettings10() { var r = Hex(LmTemplates.BootInfoReply10); BootSettings?.ApplyTo10(r); return r; }
    private int TotalConnections => (int)R32(Settings10, LmBootSettings.Record0In10 + LmBootSettings.OffTotalConnectionNum);
    private IReadOnlyList<int> SeatGroupSizes => Enumerable.Range(0, 3)
        .Select(g => (int)R32(Settings10, LmBootSettings.Record0In10 + LmBootSettings.OffGroups + LmBootSettings.GroupSize * g)).ToList();

    /// <summary>The seat group a seat index falls in, as the official LM assigns it at ULG 9: groups 0..last in order,
    /// each taking as many seats as its connection count (groups with less than 1 take none); -1 when none.</summary>
    private uint SeatGroupOf(int index)
    {
        var last = (int)R32(Settings10, LmBootSettings.Record0In10 + 4);
        var sizes = SeatGroupSizes;
        var from = 0;
        for (var g = 0; g <= last && g < sizes.Count; g++)
        {
            if (sizes[g] < 1) continue;
            if (index >= from && index <= from + sizes[g] - 1) return (uint)g;
            from += sizes[g];
        }
        return uint.MaxValue;
    }

    /// <summary>The request with its terminal word (+24) set to this cab when the cab left it 0.</summary>
    private byte[] WithTerminal(byte[] p)
    {
        if (p.Length < 28 || R32(p, 24) != 0 || CabId == 0) return p;
        var c = (byte[])p.Clone(); U32(c, 24, CabId); return c;
    }

    /// <summary>[2026-11-29] ULG 4 (LGSpreadInfo, 56 B): +16 the cabs' handler, +24 terminal, +28 code, +32/+36/+40 the
    /// values. Words the official LM leaves unset carry what the built-in LM sent before (0; the LM id at +36 for code
    /// 11; 0x1b7d9510 at +40 for code 3, else ffffffff), the cabs ignore them. [2026-12-02] From the 12-02 captures: code 6
    /// has 0 at +36 (not the LM id), and codes 0, 1, 2 and 6 carry a nonzero word at +40 that is the same in every message
    /// of one LM process (<see cref="ProcessWord"/>).</summary>
    private byte[] Spread4(LmLocalGroup.Spread sp)
    {
        var r = Header(56, 4, 0);
        U32(r, 16, 0x006D6A80);
        U32(r, 24, sp.Terminal);
        U32(r, 28, sp.Code);
        U32(r, 32, sp.A0 ?? 0);
        U32(r, 36, sp.A1 ?? (sp.Code == 11 ? LmId : 0));
        U32(r, 40, sp.A2 ?? (sp.Code == 3 ? 0x1B7D9510u : sp.Code is 0 or 1 or 2 or 6 ? ProcessWord : 0xFFFFFFFFu));
        return r;
    }

    public byte[] TerminalTable9(byte[] request, uint cabId, uint index, uint ip, uint port)
    {
        if (Mesh is not null && Local.Records() is { Count: > 0 } all)
        {
            // Deferred peer sync: a booting cab's table lists only itself (as the first cab's always did).
            var recs = Deferring ? all.Where(r => R32(r, LmLocalGroup.OffId) == cabId).ToList() : all.ToList();
            if (recs.Count > 0) return LiveTable9(request, recs, Deferring ? Array.Empty<LmLocalGroup.Team>() : Local.Teams());
        }
        var t = Hex(LmTemplates.TerminalTableReply9);
        BootSettings?.ApplyTo9(t);
        U32(t, 16, cabId); U32(t, 20, index); U32(t, 28, ip); U32(t, 44, port);
        U32(t, 220, UnixNow);
        foreach (var off in new[] { 780, 924, 1704, 2336 }) Serial.CopyTo(t, off);
        EchoTail(t, request);
        return t;
    }

    /// <summary>
    /// [2026-11-24, GAPS G2; 2026-11-29 EXV-43] 9r from the store state, as the official LM builds it: slot k = the k-th
    /// registered terminal's record, byte for byte (layout: <see cref="LmLocalGroup"/>), the slot count at +3280, the
    /// local teams from +3284 and their count at +3668. Bytes the official LM does not write keep the template's (the
    /// unix time in slot 1 while one terminal is listed, the serial in unused slots).
    /// </summary>
    private byte[] LiveTable9(byte[] request, IReadOnlyList<byte[]> recs, IReadOnlyList<LmLocalGroup.Team> teams)
    {
        var r = Hex(LmTemplates.TerminalTableReply9);
        BootSettings?.ApplyTo9(r); // lands in empty slots only; occupied slots are rewritten below
        var n = Math.Min(recs.Count, Table9Slots);
        for (var k = 0; k < n; k++) recs[k].CopyTo(r, Table9Slot0 + Table9SlotSize * k);
        U32(r, Table9Count, (uint)n);
        var m = Math.Min(teams.Count, 16);
        for (var j = 0; j < m; j++)
        {
            var t = teams[j];
            var b = Table9Team0 + Table9TeamSize * j;
            r.AsSpan(b, Table9TeamSize).Clear();
            U32(r, b, t.Number); U32(r, b + 4, t.Group);
            for (var i = 0; i < Math.Min(2, t.Members.Count); i++) U32(r, b + 8 + 4 * i, t.Members[i]);
            U32(r, b + 16, (uint)t.Members.Count);
            r[b + 20] = t.AutoPartner; r[b + 21] = t.Open; r[b + 22] = t.Searching; r[b + 23] = t.InRoom;
        }
        U32(r, Table9TeamCount, (uint)m);
        if (n == 1) U32(r, Table9Slot0 + Table9SlotSize, UnixNow);
        foreach (var off in new[] { 780, 924, 1704, 2336 })
            if (off >= Table9Slot0 + Table9SlotSize * n && off + Serial.Length <= Table9Count) Serial.CopyTo(r, off);
        EchoTail(r, request);
        return r;
    }

    private static void Copy(byte[] src, int from, byte[] dst, int to, int len)
    {
        var m = Math.Min(len, src.Length - from);
        if (m > 0) src.AsSpan(from, m).CopyTo(dst.AsSpan(to, m));
    }

    // ---------- clock sync (kind 4) ----------
    /// <summary>[2026-11-25] An LM's own clock list (kind 4) without the clock words: +20 the LM id, +32 the entry count,
    /// then (index u32, value u32) entries with value = byte | 0x100: 0 = 1, 4-7 the id bytes, 8-9 the port (low, high),
    /// 0x10-0x13 the IPv4 octets. Entries other than index 0 whose byte is 0 are left out (official LM at 10.245.0.2:
    /// no 0x12, 120 B). Checked against both official captures (11/17 at .245: 128 B; 11/24 pass-through: 120 B).</summary>
    public static byte[] LmClockList(uint lmId, IPAddress lmAddress, ushort port)
    {
        var ip = lmAddress.MapToIPv4().GetAddressBytes();
        var entries = new List<(uint Index, byte Value)> { (0, 1) };
        for (var i = 0; i < 4; i++) entries.Add(((uint)(4 + i), (byte)(lmId >> (8 * i))));
        entries.Add((8, (byte)port)); entries.Add((9, (byte)(port >> 8)));
        for (var i = 0; i < 4; i++) entries.Add(((uint)(0x10 + i), ip.Length == 4 ? ip[i] : (byte)0));
        var kept = entries.Where(e => e.Index == 0 || e.Value != 0).ToList();
        var r = new byte[40 + 8 * kept.Count];
        U32(r, 20, lmId);
        U32(r, 32, (uint)kept.Count);
        for (var k = 0; k < kept.Count; k++)
        {
            U32(r, 40 + 8 * k, kept[k].Index);
            U32(r, 44 + 8 * k, 0x100u | kept[k].Value);
        }
        return r;
    }

    public IReadOnlyList<LmOutbound> OnClock(byte[] p)
    {
        // [2026-11-25] With peer sync on, always (was: only with LanMatching). The cabs probe every terminal they were
        // told about; a 40 B self answer for another cab made cabs 2-4 drop the registration and retry after 5 s.
        var mesh = Mesh is not null;
        if (mesh && p.Length is 120 or 128 && R32(p, 8) == CabId && R32(p, 20) == CabId
            && R32(p, 24) == uint.MaxValue && R32(p, 28) == uint.MaxValue)
        {
            // [GAPS G5] The cab's own clock list (120/128 B, +8 = +20 = its id, +24 ffffffff x2): the official LM keeps
            // it to answer the other cabs' probes for this cab and relays it to them as is, with +12 = the LM id.
            var owner = CabId;
            Terminals!.SetClockList(owner, p);
            var fwd = (byte[])p.Clone();
            U32(fwd, 12, LmId);
            if (Deferring && !Booted) return Array.Empty<LmOutbound>(); // relayed with the announcement after ULG 22
            return new[] { new LmOutbound(4, fwd, $"clock-relay {p.Length} (cab list)", ToOthers: true, BootedOnly: Deferring) };
        }
        if (p.Length != 24 || p[0] != 0) return Array.Empty<LmOutbound>(); // cab's 128 B list needs no reply
        var target = R32(p, 12);
        var echo = p.AsSpan(16, 8);
        if (mesh && target != LmId && target != CabId && Terminals!.ClockListOf(target) is { } cached)
        {
            // A probe for another cab: that cab's list, LM clock words refreshed (+0 clock | 2, +8 uptime, +36 = +4),
            // +12 cleared, +20 the target, +24 the probe's echo.
            var r = (byte[])cached.Clone();
            BinaryPrimitives.WriteUInt64LittleEndian(r, (ClockMicros << 8) | 0x02);
            BinaryPrimitives.WriteUInt64LittleEndian(r.AsSpan(8), UptimeMicros << 8);
            U32(r, 12, 0);
            U32(r, 20, target);
            echo.CopyTo(r.AsSpan(24));
            r.AsSpan(4, 4).CopyTo(r.AsSpan(36));
            // [2026-11-25] The entries (+40: index u32, value u32) go out with the value's second byte = 1, as the
            // official LM always answers. A cab sometimes sends its own list with 2 there (cab 1 at first boot, cab 3
            // later in the pass-through); the official LM relays that list as is but never answers a probe with it.
            // Answered with 2, the joining cab left the earlier cabs out of its in-store team list.
            for (var o = 44; o + 4 <= r.Length; o += 8) r[o + 1] = 0x01;
            return new[] { new LmOutbound(4, r, $"clock-reply {r.Length} (peer list)") };
        }
        if (target == LmId)
        {
            if (mesh)
            {
                // [2026-11-25 16:43 PT] The LM's own list describes the LM: index 0 = 1 (the LM), 4-7 its id bytes,
                // 8-9 its session port, 0x10-0x13 its IPv4 address; entries whose byte is 0 are left out. The official
                // 120 B / 10-entry answer (4b16ac1) was the pass-through LM's own (id 0x0201b08a at 10.245.0.2, so no
                // 0x12); sent by our LM at 192.168.1.245 it named another LM. For this LM that is 11 entries, 128 B,
                // byte-for-byte the 11/17 capture of the official LM at .245. Clock words as the official answers:
                // +0 LM clock | 2, +8 uptime, +36 = +4.
                var m = LmClockList(LmId, LmAddress, LmSessionPort);
                BinaryPrimitives.WriteUInt64LittleEndian(m, (ClockMicros << 8) | 0x02);
                BinaryPrimitives.WriteUInt64LittleEndian(m.AsSpan(8), UptimeMicros << 8);
                U32(m, 20, LmId);
                echo.CopyTo(m.AsSpan(24));
                m.AsSpan(4, 4).CopyTo(m.AsSpan(36));
                return new[] { new LmOutbound(4, m, $"clock-reply {m.Length} (lm)") };
            }
            var r = Hex(LmTemplates.ClockListReply128);
            BinaryPrimitives.WriteUInt64LittleEndian(r.AsSpan(8), (UptimeMicros << 8) | 0x80);
            U32(r, 20, LmId);
            echo.CopyTo(r.AsSpan(24));
            return new[] { new LmOutbound(4, r, "clock-reply 128 (lm)") };
        }
        else
        {
            var r = new byte[40];
            BinaryPrimitives.WriteUInt64LittleEndian(r, (ClockMicros << 8) | 0x02);
            BinaryPrimitives.WriteUInt64LittleEndian(r.AsSpan(8), UptimeMicros << 8);
            U32(r, 20, target);
            echo.CopyTo(r.AsSpan(24));
            return new[] { new LmOutbound(4, r, "clock-reply 40 (cab)") };
        }
    }
}
