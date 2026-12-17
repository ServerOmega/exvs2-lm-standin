using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Exvs2LmStandin.Relay;

/// <summary>How cabs of different relays on one named LM relate.</summary>
public enum LmSharing
{
    /// <summary>Default. Relays share the LM's name and seat count, but each relay's cabs only see each other (one store per relay).</summary>
    Isolated,
    /// <summary>EXPERIMENTAL: all cabs on the LM are one store; card/state/new-terminal updates cross relays (see docs/RELAY.md).</summary>
    SharedExperimental,
}

/// <summary>[2026-12-07, EXPERIMENTAL] Which address a cab on a shared LM is told for a cab in another home.</summary>
public enum PeerAddressMode
{
    /// <summary>Default. The other cab's own LAN address, as on a real LAN (unreachable from another home).</summary>
    Lan,
    /// <summary>The other home's internet address (the address its relay connects to the hub from) and the cab's game
    /// port (48000 + seat), which the Client opens on that home's router. Cabs in the same home still get LAN addresses.</summary>
    PublicExperimental,
    /// <summary>[2026-12-16 partner store] The other home's cab at a stand-in address that never reaches anything by
    /// itself: 198.18.(seat).(last byte of its LAN address), same game port (see
    /// <see cref="Exvs2LmStandin.Lm.PeerAddressRewrite.VirtualAddress"/>). The last byte is kept because the cab's
    /// terminal id is built from it. The hook finds the real path to that cab (IPv4 hole punch or IPv6 direct, signaled by
    /// the matchmaker's relay socket, never relayed game data) and shows the game that address. Cabs of the same home
    /// keep their LAN address.</summary>
    Virtual,
}

/// <summary>[2026-12-16 partner store] A hub's partner stores: a two-home "store" made on demand for two cards the
/// matchmaker paired (Route Battle / partner play with a friend in another home). The card's hub pass names the store;
/// only cards whose pass names it can join LM "pair-" + store. Never listed, shared, two cabs, peer address
/// <see cref="PeerAddressMode.Virtual"/>; removed once nobody is on it.</summary>
public sealed class PairStoreOptions
{
    public const string Prefix = "pair-";
    public bool Enabled { get; init; }
    /// <summary>Partner stores at once (default 64); a new one past this is refused.</summary>
    public int MaxStores { get; init; } = 64;
    /// <summary>Discovery group for the relays (null = relay default).</summary>
    public uint? Group { get; init; }
    /// <summary>Operator settings sent at boot (null = captured template).</summary>
    public Exvs2LmStandin.Lm.LmBootSettings? LmSettings { get; init; }

    /// <summary>The store id in an LM name "pair-" + 32 hex, or null.</summary>
    public static string? StoreOf(string? lm) =>
        lm is { Length: 37 } && lm.StartsWith(Prefix, StringComparison.Ordinal) && CardSignin.IsStoreId(lm[Prefix.Length..]) ? lm[Prefix.Length..] : null;

    public LmDefinition Definition(string store) => new()
    {
        Id = Prefix + store, Name = "Partner", Description = "", Public = false, JoinCode = null, MaxCabs = 2, Group = Group,
        Sharing = LmSharing.SharedExperimental, PeerAddress = PeerAddressMode.Virtual, LmSettings = LmSettings,
    };
}

/// <summary>One named LM hosted by the hub.</summary>
public sealed class LmDefinition
{
    public const int MaxSeats = 16; // discovery ports 49000-49015

    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = "";
    public bool Public { get; init; } = true;
    /// <summary>Required to join a private LM. Never logged or listed.</summary>
    public string? JoinCode { get; init; }
    public int MaxCabs { get; init; } = MaxSeats;
    /// <summary>Discovery group the relay uses until a cab announces its own (null = relay default).</summary>
    public uint? Group { get; init; }
    /// <summary>LM serial sent to cabs on this LM (null = hub default). Never logged.</summary>
    public string? Serial { get; init; }
    public LmSharing Sharing { get; init; } = LmSharing.Isolated;
    /// <summary>Operator settings this LM sends at cab boot (docs/PROTOCOL.md §5). Null = captured template.</summary>
    public Exvs2LmStandin.Lm.LmBootSettings? LmSettings { get; init; }
    /// <summary>Shared LMs: a cab on another relay claims a seat number already in use. Keep = refuse the newcomer (default).</summary>
    public Exvs2LmStandin.Session.SeatConflictPolicy SeatConflict { get; init; } = Exvs2LmStandin.Session.SeatConflictPolicy.Keep;
    /// <summary>[2026-12-07] Shared LMs only: where a cab is told another home's cabs are (<see cref="PeerAddressMode"/>).</summary>
    public PeerAddressMode PeerAddress { get; init; } = PeerAddressMode.Lan;

    public bool CodeMatches(string? code)
    {
        if (JoinCode is null) return true;
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(JoinCode));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(code ?? ""));
        return CryptographicOperations.FixedTimeEquals(a, b) && code is not null;
    }

    public static bool ValidId(string id) => id.Length is > 0 and <= 32 && id.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_');
}

/// <summary>The hub's list of named LMs. Default: one public LM called "main" (what 0.3.0 relays get).</summary>
public sealed class LmCatalog
{
    public IReadOnlyList<LmDefinition> Lms { get; }
    public string DefaultId { get; }
    /// <summary>[2026-12-16] Partner stores (off unless the LM list turns them on).</summary>
    public PairStoreOptions PairStores { get; init; } = new();

    public LmCatalog(IEnumerable<LmDefinition> lms, string? defaultId = null)
    {
        Lms = lms.ToList();
        if (Lms.Count == 0) throw new ArgumentException("the hub needs at least one LM");
        foreach (var lm in Lms)
        {
            if (!LmDefinition.ValidId(lm.Id)) throw new ArgumentException($"LM id '{lm.Id}' must be 1-32 of a-z 0-9 - _");
            if (lm.MaxCabs is < 1 or > LmDefinition.MaxSeats) throw new ArgumentException($"LM '{lm.Id}': maxCabs must be 1-{LmDefinition.MaxSeats}");
            if (!lm.Public && string.IsNullOrEmpty(lm.JoinCode)) throw new ArgumentException($"LM '{lm.Id}' is private but has no join code");
            if (lm.Id.StartsWith(PairStoreOptions.Prefix, StringComparison.Ordinal)) throw new ArgumentException($"LM id '{lm.Id}': ids starting with '{PairStoreOptions.Prefix}' are kept for partner stores");
        }
        var dup = Lms.GroupBy(l => l.Id).FirstOrDefault(g => g.Count() > 1);
        if (dup is not null) throw new ArgumentException($"LM id '{dup.Key}' is listed twice");
        DefaultId = defaultId ?? Lms[0].Id;
        if (Find(DefaultId) is null) throw new ArgumentException($"default LM '{DefaultId}' is not in the list");
    }

    public static LmCatalog Single() => new(new[] { new LmDefinition { Id = "main", Name = "Main" } });

    public LmDefinition? Find(string id) => Lms.FirstOrDefault(l => l.Id == id);

    private sealed class FileLm
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Description { get; set; }
        public string? Visibility { get; set; }
        /// <summary>Alias for visibility: true = public, false = private.</summary>
        public bool? Public { get; set; }
        public string? JoinCode { get; set; }
        public string? JoinCodeFile { get; set; }
        public int? MaxCabs { get; set; }
        public uint? Group { get; set; }
        public string? SerialFile { get; set; }
        public string? Sharing { get; set; }
        public string? SeatConflict { get; set; }
        public string? PeerAddress { get; set; }
        public Exvs2LmStandin.Lm.LmBootSettings? LmSettings { get; set; }
    }

    private sealed class FileRoot
    {
        public string? Default { get; set; }
        public List<FileLm>? Lms { get; set; }
        public FilePairStores? PairStores { get; set; }
    }

    private sealed class FilePairStores
    {
        public bool? Enabled { get; set; }
        public int? MaxStores { get; set; }
        public uint? Group { get; set; }
        public Exvs2LmStandin.Lm.LmBootSettings? LmSettings { get; set; }
    }

    /// <summary>Reads the hub's LM list (JSON, see docs/RELAY.md). Relative file paths are next to the list file.</summary>
    public static LmCatalog Load(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        FileRoot root;
        try
        {
            root = JsonSerializer.Deserialize<FileRoot>(File.ReadAllText(path), new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true, UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
            }) ?? new FileRoot();
        }
        catch (JsonException ex) { throw new ArgumentException($"{path}: not valid JSON ({ex.Message})"); }

        string? ReadFile(string? f) => f is null ? null : File.ReadAllText(Path.Combine(dir, f)).Trim();
        var lms = (root.Lms ?? new()).Select(f =>
        {
            var id = f.Id ?? throw new ArgumentException($"{path}: every LM needs an id");
            var vis = (f.Visibility ?? (f.Public is false ? "private" : "public")).ToLowerInvariant();
            if (f.Public is bool pub && f.Visibility is not null && (vis == "public") != pub)
                throw new ArgumentException($"LM '{id}': \"public\": {pub.ToString().ToLowerInvariant()} contradicts \"visibility\": \"{f.Visibility}\"");
            if (vis is not ("public" or "private")) throw new ArgumentException($"LM '{id}': visibility must be public or private");
            var sharing = (f.Sharing ?? "isolated").ToLowerInvariant() switch
            {
                "isolated" => LmSharing.Isolated,
                "shared-experimental" => LmSharing.SharedExperimental,
                var other => throw new ArgumentException($"LM '{id}': sharing must be isolated or shared-experimental, not '{other}'"),
            };
            var peerAddress = (f.PeerAddress ?? "lan").ToLowerInvariant() switch
            {
                "lan" => PeerAddressMode.Lan,
                "public-experimental" => PeerAddressMode.PublicExperimental,
                "virtual" => PeerAddressMode.Virtual,
                var other => throw new ArgumentException($"LM '{id}': peerAddress must be lan, public-experimental or virtual, not '{other}'"),
            };
            if (peerAddress != PeerAddressMode.Lan && sharing != LmSharing.SharedExperimental)
                throw new ArgumentException($"LM '{id}': peerAddress {f.PeerAddress} needs \"sharing\": \"shared-experimental\" (an isolated LM never tells a cab about another home)");
            if (f.LmSettings is { } ls && ls.Validate($"LM '{id}': lmSettings") is { Count: > 0 } lsErr)
                throw new ArgumentException(string.Join("; ", lsErr));
            return new LmDefinition
            {
                Id = id,
                Name = string.IsNullOrWhiteSpace(f.Name) ? id : f.Name!,
                Description = f.Description ?? "",
                Public = vis == "public",
                JoinCode = f.JoinCode ?? ReadFile(f.JoinCodeFile),
                MaxCabs = f.MaxCabs ?? LmDefinition.MaxSeats,
                Group = f.Group,
                Serial = ReadFile(f.SerialFile),
                Sharing = sharing,
                SeatConflict = Exvs2LmStandin.Session.SeatGuard.Parse(f.SeatConflict),
                PeerAddress = peerAddress,
                LmSettings = f.LmSettings is { IsEmpty: false } s ? s : null,
            };
        });
        var ps = root.PairStores;
        if (ps?.MaxStores is int max && max is < 1 or > 1024) throw new ArgumentException("pairStores.maxStores must be 1-1024");
        if (ps?.LmSettings is { } pls && pls.Validate("pairStores.lmSettings") is { Count: > 0 } plsErr) throw new ArgumentException(string.Join("; ", plsErr));
        return new LmCatalog(lms, root.Default)
        {
            PairStores = new PairStoreOptions
            {
                Enabled = ps?.Enabled ?? false, MaxStores = ps?.MaxStores ?? 64, Group = ps?.Group,
                LmSettings = ps?.LmSettings is { IsEmpty: false } s2 ? s2 : null,
            },
        };
    }
}

/// <summary>One row of the LM browser (public LMs only; no codes).</summary>
public sealed record LmListing(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("cabs")] int Cabs,
    [property: JsonPropertyName("seatsFree")] int SeatsFree,
    [property: JsonPropertyName("maxCabs")] int MaxCabs,
    [property: JsonPropertyName("relays")] int Relays,
    [property: JsonPropertyName("shared")] bool Shared,
    [property: JsonPropertyName("isDefault")] bool IsDefault,
    [property: JsonPropertyName("seats")] IReadOnlyList<SeatInfo>? Seats = null);

/// <summary>A taken seat: 1-16 (null = cab on a non-standard port), the relay (home) it is on, since when. No IPs.</summary>
public sealed record SeatInfo(
    [property: JsonPropertyName("seat")] int? Seat,
    [property: JsonPropertyName("relay")] string Relay,
    [property: JsonPropertyName("sinceUtc")] DateTime SinceUtc);

public sealed record JoinRequest(
    [property: JsonPropertyName("lm")] string? Lm,
    [property: JsonPropertyName("code")] string? Code,
    /// <summary>"seat1": this relay answers seat commands (web seat change). Older hubs ignore it.</summary>
    [property: JsonPropertyName("caps")] string? Caps = null);

public sealed record JoinResult(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("lm")] string? Lm,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("error")] string? Error,
    [property: JsonPropertyName("group")] uint? Group,
    [property: JsonPropertyName("shared")] bool Shared,
    /// <summary>The hub takes seat reports (web seat change). Older relays ignore it; older hubs never send it.</summary>
    [property: JsonPropertyName("seatControl")] bool SeatControl = false);

/// <summary>Card server (control token) to hub: a seat change for one relay, or its seat status. No card data.</summary>
public sealed record SeatControlRequest(
    [property: JsonPropertyName("op")] string Op,
    [property: JsonPropertyName("relay")] string Relay,
    [property: JsonPropertyName("lm")] string? Lm,
    [property: JsonPropertyName("seat")] int? Seat,
    /// <summary>The relay's pair code the card server got at pairing; passed through to the relay, never logged.</summary>
    [property: JsonPropertyName("code")] string? Code = null);

/// <summary>Hub to card server. Status: see SeatStatus. No IPs, paths or tokens.</summary>
public sealed record SeatControlResult(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("relayLm")] string? RelayLm = null,
    [property: JsonPropertyName("allow")] bool? Allow = null,
    [property: JsonPropertyName("configured")] bool? Configured = null,
    [property: JsonPropertyName("cabSeat")] int? CabSeat = null,
    [property: JsonPropertyName("cabRunning")] bool? CabRunning = null,
    [property: JsonPropertyName("holdSeconds")] int? HoldSeconds = null);

public static class LmJson
{
    public static byte[] Encode<T>(T v) => JsonSerializer.SerializeToUtf8Bytes(v);
    public static T? Decode<T>(byte[]? b) where T : class
    {
        if (b is null || b.Length == 0) return null;
        try { return JsonSerializer.Deserialize<T>(b); } catch (JsonException) { return null; }
    }
}
