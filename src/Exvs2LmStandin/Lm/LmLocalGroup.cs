using System.Buffers.Binary;
using System.Text;

namespace Exvs2LmStandin.Lm;

/// <summary>
/// [2026-11-29, EXV-43] The store state the official LM keeps for its cabs, rebuilt from how the official LM behaves
/// (read-only study of the official LM plus the 11/24, 11/25 and 11/27 pass-through captures):
/// <list type="bullet">
/// <item>one 204-byte record per registered terminal, in registration order (ULG 9). The 9r terminal table carries
/// these records byte for byte, so the layout below is the wire layout of a 9r slot;</item>
/// <item>the local teams (ULG 13 "decide team"): team number, seat group, members, and its open / searching flags;</item>
/// <item>the entry-order counter (one per LM, +1 for every accepted ULG 12).</item>
/// </list>
/// Record layout (offsets inside the record = inside a 9r slot):
/// <code>
///   0 id            4 seat index      8 seat group (from the LM's seat settings)
///  12..27 terminal address block from ULG 9 (+12 = IPv4)     28 session port
///  32 prepare value (ULG 12)          36/40 the two values of status 2
///  44 entry state: 0 none, 1 prepared, 3 waiting, 4 in game / matching (status 1 sets it directly)
///  48 entry order (counter at ULG 12)  52 wanted partner seat index (-1 = none)   56 prepare value
///  60 auto-partner flag (byte)  61 prepare flag (byte)  62 "not in battle" flag (byte, 1 at entry, status 8 sets it)
///  63..126 player name (ULG 12, NUL-terminated)   127..162 card chip id (ULG 11, NUL-terminated)
/// 164 prepare flag (u32 0/1)  168..203 nine prepare values (ULG 12)
/// </code>
/// Not modelled (the official LM's in-store room engine: ULG 14 enter matching, ULG 7 start in game, the rooms list):
/// no capture of it exists yet. Thread-safe.
/// </summary>
public sealed class LmLocalGroup
{
    public const int RecordSize = 204;
    /// <summary>Slots in the 9r terminal table (16 x 204 B from payload +16; the count follows at +3280).</summary>
    public const int MaxRecords = 16;
    public const int OffId = 0, OffIndex = 4, OffGroup = 8, OffPort = 28, OffPrepare32 = 32, OffStatus2A = 36, OffStatus2B = 40,
        OffEntryState = 44, OffEntryOrder = 48, OffWantedPartner = 52, OffPrepare56 = 56, OffAutoPartner = 60, OffPrepareFlag61 = 61,
        OffNotInBattle = 62, OffName = 63, NameSize = 64, OffChip = 127, ChipSize = 36, OffPrepareFlag164 = 164, OffPrepareValues = 168;

    /// <summary>One local team. Key = seat group * 100 + team number, as the cabs address a team in status 7, 9 and 10.</summary>
    public sealed class Team
    {
        public uint Number { get; init; }
        public uint Group { get; init; }
        public List<uint> Members { get; } = new();
        public byte AutoPartner { get; set; }
        /// <summary>Waiting for a partner (1 when made by a seat that named a partner or picked "anyone").</summary>
        public byte Open { get; set; } = 1;
        /// <summary>Status 10 queued it for matching.</summary>
        public byte Searching { get; set; }
        /// <summary>Set by the room engine (not modelled); status 4 checks it.</summary>
        public byte InRoom { get; set; }
        public uint Key => Group * 100 + Number;
        public Team Copy() { var t = new Team { Number = Number, Group = Group, AutoPartner = AutoPartner, Open = Open, Searching = Searching, InRoom = InRoom }; t.Members.AddRange(Members); return t; }
    }

    /// <summary>What the LM tells every terminal (ULG 4): terminal, code and up to three values. Null = the official
    /// LM leaves that word unset (whatever was on its stack); the wire builder fills those.</summary>
    public sealed record Spread(uint Terminal, uint Code, uint? A0 = null, uint? A1 = null, uint? A2 = null);

    private sealed class Entry
    {
        public required object? Owner;
        public required byte[] Rec;
    }

    private readonly object _gate = new();
    private readonly List<Entry> _records = new();
    private readonly List<Team> _teams = new();
    private uint _entryOrder;

    /// <summary>The official LM's "registration locked" state (9r result 3). Never set by the stand-in itself.</summary>
    public bool Locked { get; set; }
    /// <summary>Teams queued for matching (status 7 / 10), for the room engine the stand-in does not have yet.</summary>
    public int QueuedForMatching { get { lock (_gate) return _queued; } }
    private int _queued;
    /// <summary>The last LM input delay a cab asked for with status 15 (the official LM keeps it for the LM info reply).</summary>
    public uint? RequestedInputDelay { get; private set; }

    private static uint R(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o, 4));
    private static void W(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o, 4), v);
    private static uint Rp(byte[] p, int o) => p.Length >= o + 4 ? R(p, o) : 0;

    private Entry? Find(uint id) => _records.FirstOrDefault(e => R(e.Rec, OffId) == id);
    private byte[]? Rec(uint id) => Find(id)?.Rec;

    public int Count { get { lock (_gate) return _records.Count; } }
    public bool IsRegistered(uint id) { lock (_gate) return Find(id) is not null; }

    /// <summary>Copies of the records in registration order (the 9r slots).</summary>
    public IReadOnlyList<byte[]> Records() { lock (_gate) return _records.Select(e => (byte[])e.Rec.Clone()).ToList(); }
    public byte[]? RecordOf(uint id) { lock (_gate) return Rec(id) is { } r ? (byte[])r.Clone() : null; }
    public IReadOnlyList<Team> Teams() { lock (_gate) return _teams.Select(t => t.Copy()).ToList(); }
    public uint EntryOrderCounter { get { lock (_gate) return _entryOrder; } }

    /// <summary>
    /// ULG 9 (entry target). Result 0 = registered (the LM then announces it, ULG 3, to every terminal), 1 = the id or
    /// the seat index is already registered, 2 = seat index at or above the store's connection count, 3 = locked.
    /// One difference from the official LM, on purpose: the same link (<paramref name="owner"/>) sending ULG 9 again for
    /// its own id replaces its entry instead of getting result 1, so a cab that retries its boot is never locked out.
    /// </summary>
    public int Register(object? owner, byte[] request, int totalConnections, Func<int, uint> seatGroupOf)
    {
        var id = Rp(request, 24);
        var index = (int)Rp(request, 28);
        lock (_gate)
        {
            if (Locked) return 3;
            if (!(totalConnections > index)) return 2;
            if (Find(id) is { } old)
            {
                if (owner is null || !ReferenceEquals(old.Owner, owner)) return 1;
                RemoveLocked(id);
            }
            if (_records.Any(e => (int)R(e.Rec, OffIndex) == index)) return 1;
            var rec = new byte[RecordSize];
            W(rec, OffId, id);
            W(rec, OffIndex, (uint)index);
            W(rec, OffGroup, seatGroupOf(index));
            if (request.Length >= 52)
            {
                request.AsSpan(32, 16).CopyTo(rec.AsSpan(12));
                W(rec, OffPort, R(request, 48));
            }
            W(rec, OffWantedPartner, uint.MaxValue);
            rec[OffNotInBattle] = 1;
            _records.Add(new Entry { Owner = owner, Rec = rec });
            return 0;
        }
    }

    /// <summary>The terminal's session ended (cab rebooted, link lost, Exit &amp; Save): it leaves its team and the list.
    /// True if it was registered.</summary>
    public bool Unregister(uint id) { lock (_gate) return RemoveLocked(id); }

    private bool RemoveLocked(uint id)
    {
        if (Find(id) is not { } e) return false;
        LeaveTeamsLocked(id, keepPartnerLinks: false);
        _records.Remove(e);
        return true;
    }

    /// <summary>The official LM's team leave: out of every team (empty teams are dropped, as the LM's next frame does),
    /// then, unless the seat picks its partner automatically or <paramref name="keepPartnerLinks"/>, nobody waits for
    /// this seat any more.</summary>
    private void LeaveTeamsLocked(uint id, bool keepPartnerLinks)
    {
        foreach (var t in _teams) t.Members.RemoveAll(m => m == id);
        _teams.RemoveAll(t => t.Members.Count == 0);
        if (Rec(id) is { } r && r[OffAutoPartner] == 0 && !keepPartnerLinks) ClearWaitersLocked(R(r, OffIndex));
    }

    private void ClearWaitersLocked(uint seatIndex)
    {
        foreach (var e in _records)
            if (R(e.Rec, OffWantedPartner) == seatIndex) W(e.Rec, OffWantedPartner, uint.MaxValue);
    }

    /// <summary>Record reset (leave team / leave match): partner, status values, entry state and order cleared, "not in
    /// battle" set; with <paramref name="clearEntry"/> also the prepare data, name and card.</summary>
    private static void ResetRecord(byte[] r, bool clearEntry)
    {
        W(r, OffWantedPartner, uint.MaxValue);
        r.AsSpan(32, 16).Clear();
        W(r, OffEntryOrder, 0);
        r[60] = 0; r[61] = 0;
        r[OffNotInBattle] = 1;
        if (!clearEntry) return;
        W(r, OffPrepareFlag164, 0);
        r.AsSpan(172, 32).Clear();
        W(r, OffPrepare56, 0);
        r.AsSpan(OffName, 100).Clear();
    }

    private static string CString(byte[] b, int off, int max)
    {
        if (off >= b.Length) return "";
        var span = b.AsSpan(off, Math.Min(max, b.Length - off));
        var n = span.IndexOf((byte)0);
        return Encoding.Latin1.GetString(n < 0 ? span : span[..n]);
    }

    private static void PutCString(byte[] r, int off, int size, string s)
    {
        r.AsSpan(off, size).Clear();
        var bytes = Encoding.Latin1.GetBytes(s);
        bytes.AsSpan(0, Math.Min(bytes.Length, size - 1)).CopyTo(r.AsSpan(off));
    }

    /// <summary>
    /// ULG 11 (card in). 1 = unknown terminal, or that chip id is already on any terminal (this one included); else 2 =
    /// accepted: the chip id is stored and the LM announces the card (ULG 5) to every terminal.
    /// </summary>
    public int EntryCard(uint id, byte[] request)
    {
        var chip = CString(request, 28, ChipSize + 64);
        lock (_gate)
        {
            if (Rec(id) is not { } me) return 1;
            foreach (var e in _records)
                if (CString(e.Rec, OffChip, ChipSize) == (chip.Length > ChipSize - 1 ? chip[..(ChipSize - 1)] : chip)) return 1;
            PutCString(me, OffChip, ChipSize, chip);
            return 2;
        }
    }

    /// <summary>ULG 12 (entry prepare). Accepted only while the seat's entry state is 0 (not prepared yet): name and
    /// prepare data stored, state 1, next entry order. True = the LM announces it (ULG 6) to every terminal; a repeat
    /// is ignored and announced to nobody.</summary>
    public bool EntryPrepare(byte[] request)
    {
        var id = Rp(request, 24);
        lock (_gate)
        {
            if (Rec(id) is not { } r || R(r, OffEntryState) != 0) return false;
            PutCString(r, OffName, NameSize, CString(request, 36, NameSize));
            W(r, OffPrepare32, Rp(request, 32));
            W(r, OffEntryState, 1);
            W(r, OffEntryOrder, _entryOrder++);
            W(r, OffWantedPartner, uint.MaxValue);
            W(r, OffPrepare56, Rp(request, 104));
            r[OffPrepareFlag61] = Rp(request, 100) != 0 ? (byte)1 : (byte)0;
            W(r, OffPrepareFlag164, Rp(request, 108) != 0 ? 1u : 0u);
            for (var k = 0; k < 9; k++) W(r, OffPrepareValues + 4 * k, Rp(request, 112 + 4 * k));
            return true;
        }
    }

    private Team? TeamOf(uint id) => _teams.FirstOrDefault(t => t.Members.Contains(id));
    private Team? TeamByKey(uint number, uint group) => _teams.FirstOrDefault(t => t.Key == group * 100 + number);
    public uint TeamNumberOf(uint id) { lock (_gate) return TeamOf(id)?.Number ?? uint.MaxValue; }

    /// <summary>
    /// ULG 8 (status message from a cab, ULG body: terminal, type, three values). Applies what the official LM does to
    /// its own state and returns what it tells every terminal (ULG 4), or null when it tells nobody:
    /// <code>
    /// type 0 card out -> 0          1 entry state = a0 -> 1 (a0)     2 store a0/a1 -> 2 (a0, a1)
    /// type 3 in game  -> 4 (4)      4 waiting (unless its team is in a room) -> 4 (3)
    /// type 5 leave seat/match (a1 != 0 resets the seat, a2 == 0 also clears name and card) -> 10 (a0, a1, a2)
    /// type 6 leave team (a0 != 1 also clears name and card) -> 11 (a0)
    /// type 7 close team a0 of group a1 (one member at most) -> 5 (a0, a1)
    /// type 8 battle flag = a0 -> 6 (a0)          type 9 reopen team -> 7 (group * 100 + team, group)
    /// type 10 queue team for matching -> none    type 11 exit (leaves the list) -> 3
    /// type 12 -> 12 only for a terminal on the LM's own secondary list (the stand-in has none) -> none
    /// type 13 blacklist removal, 14 slow-battle report, 15 LM input delay -> none     type 16 -> 13 (a0, a1, a2)
    /// any other type -> none
    /// </code>
    /// A type that needs the terminal's record tells nobody when the terminal is not registered.
    /// </summary>
    public Spread? SimpleMessage(uint term, uint type, uint a0, uint a1, uint a2)
    {
        lock (_gate)
        {
            var r = Rec(term);
            switch (type)
            {
                case 0:
                    if (r is not null) r.AsSpan(OffChip, ChipSize).Clear();
                    return new Spread(term, 0);
                case 1:
                    if (r is null) return null;
                    W(r, OffEntryState, a0);
                    if (a0 == 2) ClearWaitersLocked(R(r, OffIndex));
                    return new Spread(term, 1, a0);
                case 2:
                    if (r is null) return null;
                    W(r, OffStatus2A, a0); W(r, OffStatus2B, a1);
                    return new Spread(term, 2, a0, a1);
                case 3:
                    if (r is null) return null;
                    W(r, OffEntryState, 4);
                    return new Spread(term, 4, 4);
                case 4:
                {
                    if (r is null) return null;
                    // The LM looks the team up by (the seat's team number, the seat's own seat group).
                    var team = TeamOf(term) is { } t ? TeamByKey(t.Number, R(r, OffGroup)) : null;
                    if (team is not null && team.InRoom != 0) return null;
                    W(r, OffEntryState, 3);
                    return new Spread(term, 4, 3);
                }
                case 5:
                    if (r is null) return null;
                    if (a1 != 0)
                    {
                        foreach (var t in _teams) t.Members.RemoveAll(m => m == term);
                        _teams.RemoveAll(t => t.Members.Count == 0);
                        ResetRecord(r, clearEntry: a2 == 0);
                    }
                    return new Spread(term, 10, a0, a1, a2);
                case 6:
                    if (r is null) return null;
                    LeaveTeamsLocked(term, keepPartnerLinks: a0 == 1);
                    ResetRecord(r, clearEntry: a0 != 1);
                    return new Spread(term, 11, a0);
                case 7:
                {
                    if (TeamByKey(a0, a1) is not { } t || t.Members.Count > 1) return null;
                    t.Open = 0;
                    _queued++;
                    foreach (var m in t.Members) if (Rec(m) is { } mr) W(mr, OffEntryState, 4);
                    return new Spread(term, 5, a0, a1);
                }
                case 8:
                    if (r is null) return null;
                    r[OffNotInBattle] = a0 != 0 ? (byte)1 : (byte)0;
                    return new Spread(term, 6, a0);
                case 9:
                    if (TeamByKey(a0, a1) is not { } reopen) return null;
                    reopen.Open = 1;
                    return new Spread(term, 7, a1 * 100 + a0, a1);
                case 10:
                    if (TeamByKey(a0, a1) is { Searching: 0 } q)
                    {
                        q.Searching = 1;
                        foreach (var m in q.Members) if (Rec(m) is { } mr) W(mr, OffEntryState, 4);
                        _queued++;
                    }
                    return null;
                case 11:
                    if (!RemoveLocked(term)) return null;
                    return new Spread(term, 3);
                case 15:
                    RequestedInputDelay = a0;
                    return null;
                case 16:
                    return new Spread(term, 13, a0, a1, a2);
                default:
                    return null;
            }
        }
    }

    // ---------- same-tick ULG 13: seat order ----------

    /// <summary>
    /// [2026-12-02, EXV-43] How long the first ULG 13 of a burst waits for the others (ms) before the batch is decided in
    /// seat order. The official LM decides on its own tick and, for requests it reads in one tick, takes the lower seat
    /// first: in the 12-02 capture seats 2 and 3 named each other 11 ms apart (seat 3 first on the wire) and the official
    /// LM still made seat 2 the team opener; it answered both in the same instant, 22 and 33 ms after their requests.
    /// Single requests were answered 17-24 ms after theirs, so the tick is about 33 ms or a bit more; 30 ms covers the
    /// 11 ms case with room and delays a team decision by at most 30 ms. 0 = decide on arrival
    /// (arrival order, the behaviour before this). Only used when the host gave the responder a
    /// <see cref="LmBootResponder.DeferredSink"/> to deliver the late replies.
    /// </summary>
    public const int DefaultDecideWindowMs = 30;
    public int DecideWindowMs { get; set; } = DefaultDecideWindowMs;

    /// <summary>Runs <c>action</c> after the given milliseconds (tests replace it to step time by hand).</summary>
    public Action<int, Action> Schedule { get; set; } = (ms, action) => _ = Task.Run(async () => { await Task.Delay(ms).ConfigureAwait(false); action(); });

    private readonly object _batchGate = new();
    private readonly List<(long Seq, uint Term, Action Run)> _batch = new();
    private long _batchSeq;

    /// <summary>
    /// Queues one cab's ULG 13 work. The first request of a burst starts the window; when it ends every queued request
    /// runs in seat order (lowest seat index first, arrival order within a seat) through <see cref="FlushDecides"/>.
    /// Returns false (nothing queued) when the window is 0: the caller decides now.
    /// </summary>
    public bool DeferDecide(uint term, Action run)
    {
        if (DecideWindowMs <= 0) return false;
        bool first;
        lock (_batchGate) { first = _batch.Count == 0; _batch.Add((_batchSeq++, term, run)); }
        if (first) Schedule(DecideWindowMs, FlushDecides);
        return true;
    }

    /// <summary>Decides every queued ULG 13 now, in seat order (the end of the window; public for tests).</summary>
    public void FlushDecides()
    {
        List<(long Seq, uint Term, Action Run)> due;
        lock (_batchGate) { due = _batch.ToList(); _batch.Clear(); }
        uint SeatOf(uint term) { lock (_gate) return Rec(term) is { } r ? R(r, OffIndex) : uint.MaxValue; }
        foreach (var d in due.OrderBy(x => SeatOf(x.Term)).ThenBy(x => x.Seq))
        {
            try { d.Run(); } catch { /* a failed send for one cab must not stop the others */ }
        }
    }

    /// <summary>
    /// ULG 13 (decide team; body: terminal, seat group of the team, partner seat index or -1, auto-partner byte).
    /// Returns the flag of the 13 return (1 = this seat opened a team, 0 = it joined one or was refused) and what the LM
    /// tells every terminal (ULG 4 code 8: team number, seat group, the seat's wanted partner), or no spread when the
    /// terminal is unknown or already in a team. The official rules:
    /// <list type="bullet">
    /// <item>auto partner: the partner is the neighbouring seat (even index + 1, odd index - 1);</item>
    /// <item>partner -1: a new team, waiting for anyone;</item>
    /// <item>an open team of that seat group whose first member sits at the partner seat: join it (it closes);</item>
    /// <item>another seat already waits for that partner: a new team without a wanted partner;</item>
    /// <item>else a new team that waits for that partner.</item>
    /// </list>
    /// New team numbers are the lowest free one (0-15) in that seat group; with auto partner it is the seat pair number
    /// inside its seat group. Afterwards nobody waits for this seat any more.
    /// </summary>
    public (bool Known, byte Flag, Spread? Spread) DecideTeam(uint term, uint group, uint partner, byte auto, IReadOnlyList<int>? seatGroupSizes = null)
    {
        lock (_gate)
        {
            if (Rec(term) is not { } me) return (false, 0, null);
            if (TeamOf(term) is not null) return (true, 0, null);
            var flag = (byte)1;
            var myIndex = R(me, OffIndex);
            var p = auto == 0 ? partner : ((myIndex & 1) == 0 ? myIndex + 1 : myIndex - 1);
            var wanted = uint.MaxValue;
            Team? join = null;
            var makeTeam = true;
            if (p != uint.MaxValue)
            {
                var open = _teams.FirstOrDefault(t => t.Group == group && t.Open != 0 && t.Members.Count > 0
                    && Rec(t.Members[0]) is { } first && R(first, OffIndex) == p);
                if (open is not null && open.Members[0] != 0)
                {
                    flag = 0;
                    join = open;
                    makeTeam = false;
                }
                else if (_records.Any(e => R(e.Rec, OffId) != term && R(e.Rec, OffGroup) == group && R(e.Rec, OffWantedPartner) == p))
                {
                    flag = 0;
                }
                else wanted = p;
            }
            if (join is not null)
            {
                join.Members.Add(term);
                join.Open = 0;
            }
            else if (makeTeam)
            {
                uint number;
                if (auto == 0)
                {
                    number = uint.MaxValue;
                    for (uint c = 0; c < 16; c++)
                        if (!_teams.Any(t => t.Group == group && t.Number == c)) { number = c; break; }
                }
                else
                {
                    var myGroup = (int)R(me, OffGroup);
                    var before = 0;
                    for (var g = 0; g < myGroup && seatGroupSizes is not null && g < seatGroupSizes.Count; g++) before += seatGroupSizes[g];
                    number = (uint)(((int)myIndex - before) / 2);
                }
                if (!_teams.Any(t => t.Key == group * 100 + number))
                {
                    var t = new Team { Number = number, Group = group, AutoPartner = auto, Open = 1 };
                    t.Members.Add(term);
                    _teams.Add(t);
                }
            }
            W(me, OffWantedPartner, wanted);
            me[OffAutoPartner] = auto;
            ClearWaitersLocked(myIndex);
            var number2 = TeamOf(term)?.Number ?? uint.MaxValue;
            return (true, flag, new Spread(term, 8, number2, group, R(me, OffWantedPartner)));
        }
    }
}
