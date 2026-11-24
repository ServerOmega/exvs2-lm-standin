using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace Exvs2LmStandin.Relay;

/// <summary>
/// [2026-11-24] Payload-free journal of the LM conversation with each cab: one JSON line per ULG message
/// (time, seat, cab port, direction, id, flag, length, RPC name, and "unanswered" when the built-in LM had no reply).
/// No bytes from the message are written, so no card ids, names or addresses end up in it. Keepalive noise is
/// trimmed: clock sync (kind 4), the cab's ULG 31 acks and replay chunks (ULG 26) are not written, and ULG 8 (with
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
        if (kind != 2 || !TryUlg(payload, out var id, out var flag)) return false;
        if (id is 31 or 26) return false;
        int? state = null;
        if (id == 8)
        {
            state = payload.Length > 28 ? payload[28] : -1;
            lock (_gate)
            {
                var changed = !_lastState.TryGetValue(cab, out var was) || was != state;
                _lastState[cab] = state.Value;
                if (!changed) { _quietReply.Add(cab); return false; }
                _quietReply.Remove(cab);
            }
        }
        Write(cab, seat, "cab>lm", id, flag, payload.Length, note, state);
        return true;
    }

    /// <summary>A message the built-in LM sends (to the cab, or to the other cabs when <paramref name="toOthers"/>).</summary>
    public bool ToCab(string cab, int? seat, byte kind, byte[] payload, bool toOthers = false)
    {
        if (kind != 2 || !TryUlg(payload, out var id, out var flag)) return false;
        if (id == 26) return false;
        if (id is 4 or 31 && !toOthers) { lock (_gate) if (_quietReply.Contains(cab)) return false; }
        if (id == 4 && toOthers) { lock (_gate) if (_quietReply.Contains(cab)) return false; }
        Write(cab, seat, toOthers ? "lm>others" : "lm>cab", id, flag, payload.Length, null, null);
        return true;
    }

    private void Write(string cab, int? seat, string dir, int id, int flag, int len, string? note, int? state)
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
                j.WriteNumber("id", id);
                j.WriteNumber("flag", flag);
                j.WriteNumber("len", len);
                j.WriteString("rpc", NameOf(id) + (flag == 1 && id >= 8 ? " (response)" : ""));
                if (state is int st) j.WriteNumber("state", st);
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
