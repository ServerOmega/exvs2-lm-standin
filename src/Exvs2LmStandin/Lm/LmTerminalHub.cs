namespace Exvs2LmStandin.Lm;

/// <summary>
/// [2026-11-24, GAPS G1/G2/G4/G5] The store's terminal list, as the official LM keeps it: every cab linked to one LM,
/// in join order (ctl 13), with what the LM tells a booting cab about the others (ULG 9 terminal info, the last card
/// entry ULG 11/12, the last kind-4 clock list). One instance per set of cabs that hear each other's relays (the
/// stand-in host's cabs, a relay's local cabs, a hub session or shared LM). Thread-safe. Holds card payloads in memory
/// only; nothing here is logged or written.
/// </summary>
public sealed class LmTerminalHub
{
    public sealed class Terminal
    {
        public uint Id { get; init; }
        /// <summary>The responder (cab application) that last joined with this id; only it can remove the entry.</summary>
        public object? Owner { get; set; }
        public bool HasInfo { get; set; }
        public uint Index { get; set; }
        public uint Ip { get; set; }
        public uint Port { get; set; }
        public byte[]? Card11 { get; set; }
        public byte[]? Prepare12 { get; set; }
        public byte? State { get; set; }
        public byte[]? ClockList { get; set; }
        /// <summary>[2026-11-25 22:10 PT] The cab sent ULG 22 (finished registering) since its last hello.</summary>
        public bool Booted { get; set; }

        public Terminal Copy() => (Terminal)MemberwiseClone();
    }

    /// <summary>Silence after which the stand-in host (direct mode) tells the other cabs a cab left. The official LM on
    /// 2026-11-24: 19-21 s after the cabs' last packet (22:25:21 -> 22:25:40/41/42, one notice per second). The relay
    /// sends it at its own idle drop instead (RelayDefaults.IdleSeconds, 15 s), where the cab's link is closed.</summary>
    public const int LinkLostSeconds = 20;

    /// <summary>A new list when <paramref name="s"/> has the peer-sync mesh on (the default), else null (explicit off).</summary>
    public static LmTerminalHub? For(LmBootSettings? s) => LmBootSettings.PeerSyncFor(s) ? new LmTerminalHub() : null;

    private readonly object _gate = new();
    private readonly List<Terminal> _list = new();

    /// <summary>[2026-11-29, EXV-43] The official LM's store state for these cabs (records, teams, entry order).</summary>
    public LmLocalGroup Local { get; } = new();

    public int Count { get { lock (_gate) return _list.Count; } }

    /// <summary>Snapshot in join order (copies; payload arrays are shared, never written).</summary>
    public IReadOnlyList<Terminal> Snapshot() { lock (_gate) return _list.Select(t => t.Copy()).ToList(); }

    public IReadOnlyList<uint> Ids() { lock (_gate) return _list.Select(t => t.Id).ToList(); }

    public bool Contains(uint id) { lock (_gate) return _list.Any(t => t.Id == id); }


    private Terminal GetOrAdd(object owner, uint id)
    {
        var t = _list.FirstOrDefault(x => x.Id == id);
        if (t is null) { t = new Terminal { Id = id, Owner = owner }; _list.Add(t); }
        else t.Owner = owner;
        return t;
    }

    /// <summary>A cab joins (ctl 13). New ids go to the end; a known id keeps its place (it never left).</summary>
    public void Join(object owner, uint id) { if (id == 0) return; lock (_gate) GetOrAdd(owner, id); }

    /// <summary>The cab rebooted (hello): its card entry is gone and it is joining again (no ULG 9 yet); its place is kept.</summary>
    /// [2026-11-29] Its LM record goes too: the official LM drops a terminal when its session ends, and a rebooting cab
    /// registers again with ULG 9.
    public void Rebooted(uint id) { lock (_gate) { if (_list.FirstOrDefault(t => t.Id == id) is { } t) { t.HasInfo = false; t.Card11 = null; t.Prepare12 = null; t.State = null; t.ClockList = null; t.Booted = false; } } Local.Unregister(id); }

    /// <summary>ULG 9 (the cab's own terminal info).</summary>
    public void SetInfo(object owner, uint id, uint index, uint ip, uint port)
    {
        if (id == 0) return;
        lock (_gate) { var t = GetOrAdd(owner, id); t.HasInfo = true; t.Index = index; t.Ip = ip; t.Port = port; }
    }

    public void SetCard(uint id, byte[] card11) { lock (_gate) { if (_list.FirstOrDefault(t => t.Id == id) is { } t) { t.Card11 = (byte[])card11.Clone(); t.Prepare12 = null; } } }
    public void SetPrepare(uint id, byte[] prepare12) { lock (_gate) { if (_list.FirstOrDefault(t => t.Id == id) is { } t) t.Prepare12 = (byte[])prepare12.Clone(); } }
    public void SetState(uint id, byte state) { lock (_gate) { if (_list.FirstOrDefault(t => t.Id == id) is { } t) t.State = state; } }
    public void SetClockList(uint id, byte[] list) { lock (_gate) { if (_list.FirstOrDefault(t => t.Id == id) is { } t) t.ClockList = (byte[])list.Clone(); } }
    public void SetBooted(uint id) { lock (_gate) { if (_list.FirstOrDefault(t => t.Id == id) is { } t) t.Booted = true; } }
    public bool IsBooted(uint id) { lock (_gate) return _list.FirstOrDefault(t => t.Id == id)?.Booted ?? false; }
    public byte[]? ClockListOf(uint id) { lock (_gate) return _list.FirstOrDefault(t => t.Id == id)?.ClockList ?? (_remoteClock.TryGetValue(id, out var r) ? r : null); }

    /// <summary>[2026-12-16 partner store] Clock lists of cabs at another home (they reach this relay through the hub;
    /// this relay answers its own cabs' probes for them). At most 32 kept; a cab here with the same id wins.</summary>
    public void SetRemoteClockList(uint id, byte[] list)
    {
        if (id == 0) return;
        lock (_gate)
        {
            if (_remoteClock.Count >= 32 && !_remoteClock.ContainsKey(id)) _remoteClock.Clear();
            _remoteClock[id] = (byte[])list.Clone();
        }
    }

    /// <summary>[2026-12-16] Forget the other homes' clock lists (the relay left its LM or joined another).</summary>
    public void ClearRemoteClockLists() { lock (_gate) _remoteClock.Clear(); }

    /// <summary>[2026-12-16] Ids with a clock list from another home (tests and status).</summary>
    public IReadOnlyList<uint> RemoteClockIds { get { lock (_gate) return _remoteClock.Keys.ToList(); } }

    private readonly Dictionary<uint, byte[]> _remoteClock = new();

    /// <summary>[2026-12-16] A cab's own clock list (120/128 B, +8 = +20 = its id, +24 ffffffff x2): its id, or null.</summary>
    public static uint? OwnClockListId(byte[] p)
    {
        if (p.Length is not (120 or 128)) return null;
        var a = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(8));
        var b = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(20));
        if (a == 0 || a != b) return null;
        if (System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(24)) != uint.MaxValue || System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(28)) != uint.MaxValue) return null;
        return a;
    }

    /// <summary>The cab left (Exit &amp; Save, link lost). Removed only when <paramref name="owner"/> still owns the
    /// entry (null = any owner), so an old link going quiet never removes the same cab's new link. True if removed.</summary>
    public bool Leave(object? owner, uint id)
    {
        lock (_gate)
        {
            var i = _list.FindIndex(t => t.Id == id && (owner is null || ReferenceEquals(t.Owner, owner)));
            if (i < 0) return false;
            _list.RemoveAt(i);
        }
        Local.Unregister(id); // [2026-11-29] its LM record and team place go with it
        return true;
    }

    /// <summary>The id <paramref name="owner"/> joined with, or null.</summary>
    public uint? IdOf(object owner) { lock (_gate) return _list.FirstOrDefault(t => ReferenceEquals(t.Owner, owner))?.Id; }
}
