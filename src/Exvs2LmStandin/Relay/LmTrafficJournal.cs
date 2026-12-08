using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace Exvs2LmStandin.Relay;

/// <summary>
/// [2026-11-24] Payload-free journal of the LM conversation with each cab: one JSON line per ULG message
/// (time, seat, cab port, direction, id, flag, length, RPC name, and "unanswered" when the built-in LM had no reply).
/// No bytes from the message are written, so no card ids, names or addresses end up in it. Keepalive noise is
/// trimmed: replay chunks (ULG 26) are not written (since 2026-11-25 21:53 PT the cab's ULG 31 and ctl 0/1 answers are, with
/// the 8-byte request context they echo), and ULG 8 (with
/// the id 4 + 31 answers) only when the cab's state byte changes. Off unless a folder is given.
/// Written to find what a cab asks the LM between matches (EXV-22: names blank after the first match).
/// </summary>
public sealed class LmTrafficJournal : IDisposable
{
    /// <summary>ULG ids by the game's RPC type names (from the exe's RTTI). 3-7 are LM-to-cab calls, 8-31 cab-to-LM.
    /// A flag-1 message with the same id is that call's response.</summary>
    public static readonly IReadOnlyDictionary<int, string> RpcNames = new Dictionary<int, string>
    {
        [3] = "LGAddTarget", [4] = "LGSpreadInfo", [5] = "LGNoticeEntryCardResult", [6] = "LGSpreadPrepare",
        [7] = "LGStartInGame", [8] = "LGSimpleMessage", [9] = "LGEntryTarget", [10] = "LGRequestTestModeData",
        [11] = "LGEntryCard", [12] = "LGEntryPrepare", [13] = "LGDecideTeam", [14] = "LGEntryMatching",
        [15] = "LGNoticeBlackList", [16] = "LGRequestLMInfo", [17] = "LGRequestLMSchedule", [18] = "LGReportBlackList",
        [19] = "LGAddBlackList", [20] = "LGNoticeTestModeData", [21] = "LGNoticeRemoteCtrl", [22] = "LGReportSoftwareVersion",
        [23] = "LGNoticeSwitchSeq", [24] = "LGReplayRecvCheck", [25] = "LGReplaySendStart", [26] = "LGReplayRecvUpdate",
        [27] = "LGLiveRecvCheck", [28] = "LGLiveCheckResponce", [29] = "LGLiveAddInfo", [30] = "LGEntryLmSub",
        [31] = "LGNoticeTournamentState",
    };

    public static string NameOf(int id) => RpcNames.TryGetValue(id, out var n) ? n : "unknown";

    private readonly string _dir;
    private readonly Func<DateTimeOffset> _now;
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _lastState = new();
    private readonly HashSet<string> _quietReply = new();
    private StreamWriter? _w;
    private string? _day;
    public long Lines { get; private set; }

    public LmTrafficJournal(string dir, Func<DateTimeOffset>? now = null)
    {
        _dir = dir;
        _now = now ?? (() => DateTimeOffset.Now);
    }

    public static bool TryUlg(byte[] payload, out int id, out int flag)
    {
        id = flag = -1;
        if (payload.Length < 8) return false;
        id = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(4));
        flag = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(6));
        return true;
    }

    /// <summary>A message from a cab. Returns false when it was trimmed as keepalive noise.</summary>
    public bool FromCab(string cab, int? seat, byte kind, byte[] payload, string? note = null)
    {
        if (kind is 0 or 4) return Mesh(cab, seat, "cab>lm", kind, payload, note);
        if (kind != 2 || !TryUlg(payload, out var id, out var flag)) return false;
        if (id == 26) return false; // [2026-11-25 21:53 PT] ULG 31 (the cab's answer to an LM push) is written now, with its context
        int? state = null;
        if (id == 8)
        {
            state = payload.Length > 28 ? payload[28] : -1;
            // [2026-12-05] The values of a leave message (type 5): a1 != 0 resets the seat and a2 = 0 makes every cab wipe the
            // name. Plain numbers (seat flag, a1, a2), so a blank-name report can be matched to the message that caused it.
            if (state == 5 && note is null && payload.Length >= 44)
                note = $"leave values {System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(32))} {System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(36))} {System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(40))}";
            lock (_gate)
            {
                var changed = !_lastState.TryGetValue(cab, out var was) || was != state;
                _lastState[cab] = state.Value;
                if (!changed) { _quietReply.Add(cab); return false; }
                _quietReply.Remove(cab);
            }
        }
        Write(cab, seat, "cab>lm", id, flag, payload.Length, note, state, ctx: id is 31 or 3 ? Convert.ToHexString(payload.AsSpan(payload.Length - 8)).ToLowerInvariant() : null);
        return true;
    }

    /// <summary>A message the built-in LM sends (to the cab, or to the other cabs when <paramref name="toOthers"/>).</summary>
    public bool ToCab(string cab, int? seat, byte kind, byte[] payload, bool toOthers = false)
    {
        if (kind is 0 or 4) return Mesh(cab, seat, toOthers ? "lm>others" : "lm>cab", kind, payload, null);
        if (kind != 2 || !TryUlg(payload, out var id, out var flag)) return false;
        if (id == 26) return false;
        if (id is 4 or 31 && !toOthers) { lock (_gate) if (_quietReply.Contains(cab)) return false; }
        if (id == 4 && toOthers) { lock (_gate) if (_quietReply.Contains(cab)) return false; }
        Write(cab, seat, toOthers ? "lm>others" : "lm>cab", id, flag, payload.Length, null, null,
            ctx: flag == 0 && id < 8 ? Convert.ToHexString(payload.AsSpan(payload.Length - 8)).ToLowerInvariant() : null);
        return true;
    }

    /// <summary>[2026-11-25] Session control (kind 0) and clock sync (kind 4) lines, so a boot can be compared with the
    /// official LM's sequence (peer list, probes, lists). Shapes only: type/flag, length, the terminal id named.</summary>
    private bool Mesh(string cab, int? seat, string dir, byte kind, byte[] p, string? note)
    {
        if (p.Length < 8) return false;
        static uint U(byte[] b, int o) => b.Length >= o + 4 ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o)) : 0;
        string rpc; uint term; string? ctx = null;
        if (kind == 0)
        {
            var type = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4));
            var flag = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(6));
            // [2026-11-25 21:53 PT] The cab's ctl 0/1 answer to each LM request is written now (was trimmed): whether the
            // cabs answer the peer-list requests is the open question for the peer-sync black screen.
            rpc = type == 0 && flag == 1 ? $"ctl 0/1 answer +12={U(p, 12)}" : type == 0 && p.Length >= 28 ? $"ctl 0/{flag} sub {U(p, 16):x}" : $"ctl {type}/{flag}";
            term = type == 0 ? (flag == 1 ? 0 : U(p, 24)) : U(p, 28);
            ctx = Convert.ToHexString(p.AsSpan(p.Length - 8)).ToLowerInvariant();
        }
        else
        {
            rpc = p.Length == 24 ? "clock probe" : p.Length == 40 ? "clock 40 (self)" : $"clock list {p.Length}";
            term = p.Length == 24 ? U(p, 12) : U(p, 20);
        }
        Write(cab, seat, dir, -1, -1, p.Length, note, null, rpc, term, kind, ctx);
        return true;
    }

    private void Write(string cab, int? seat, string dir, int id, int flag, int len, string? note, int? state,
        string? rpc = null, uint term = 0, byte kind = 2, string? ctx = null)
    {
        var t = _now();
        var sb = new StringBuilder(160);
        using (var ms = new MemoryStream())
        {
            using (var j = new Utf8JsonWriter(ms))
            {
                j.WriteStartObject();
                j.WriteString("t", t.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz"));
                if (seat is int s) j.WriteNumber("seat", s); else j.WriteNull("seat");
                j.WriteString("cab", cab);
                j.WriteString("dir", dir);
                if (rpc is not null)
                {
                    j.WriteNumber("id", -1); // not a ULG message (kind 0 control / kind 4 clock); readers keyed on id skip it
                    j.WriteNumber("flag", -1);
                    j.WriteNumber("kind", kind);
                    j.WriteNumber("len", len);
                    j.WriteString("rpc", rpc);
                    j.WriteString("term", term.ToString("x8"));
                }
                else
                {
                    j.WriteNumber("id", id);
                    j.WriteNumber("flag", flag);
                    j.WriteNumber("len", len);
                    j.WriteString("rpc", NameOf(id) + (flag == 1 && id >= 8 ? " (response)" : ""));
                }
                if (state is int st) j.WriteNumber("state", st);
                if (ctx is not null) j.WriteString("ctx", ctx); // last 8 bytes: the request context (an LM-side pointer), not cab data
                if (note is not null) j.WriteString("note", note);
                j.WriteEndObject();
            }
            sb.Append(Encoding.UTF8.GetString(ms.ToArray()));
        }
        lock (_gate)
        {
            try
            {
                var day = t.ToString("yyyyMMdd");
                if (_w is null || _day != day)
                {
                    _w?.Dispose();
                    Directory.CreateDirectory(_dir);
                    _w = new StreamWriter(new FileStream(Path.Combine(_dir, $"lm-traffic-{day}.jsonl"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
                    _day = day;
                }
                _w.WriteLine(sb.ToString());
                Lines++;
            }
            catch { /* the journal must never break the LM */ }
        }
    }

    public void Dispose() { lock (_gate) { _w?.Dispose(); _w = null; } }
}
