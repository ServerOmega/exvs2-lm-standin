using System.Collections.Concurrent;
using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Exvs2LmStandin.Relay;

/// <summary>
/// [2026-11-20] Card sign-in: a player joins a relay hub with their card instead of the shared relay token.
/// <list type="bullet">
/// <item><b>Card key.</b> Each card has a P-256 key derived from the card's owner key (HMAC of the access code and
/// chip id, the same on every Client), so only the card's owner can make it, and it is the same key on every PC and
/// every server. Its public key's hash is the card's <b>pass id</b> (public, reveals nothing about the card).</item>
/// <item><b>Pass.</b> A matchmaker that offers card sign-in signs a short-lived pass (ES256) for a pass id after the
/// card proved it holds the key. The pass is useless without the card key (the hub asks the card to sign the
/// handshake too), and it expires in minutes.</item>
/// <item><b>Hub.</b> Trusts the pass keys of the matchmakers its operator lists (public keys only), checks the pass and
/// the card's signature, and gives each card at most a few seats. The hub signs the handshake with its own identity
/// key, so a Client that knows the hub's key fingerprint (published in the master list) can't be fooled by another host.</item>
/// </list>
/// No secret is ever in the master list: it only carries the hub's address, its public key fingerprint and
/// "card sign-in on".
/// </summary>
public static class CardSignin
{
    public const string PassScheme = "exvs2-hub-pass-v1";
    public const string RequestScheme = "exvs2-hub-pass-req-v1";
    public const int MaxPassChars = 2048;
    public const int MaxClockSkewSeconds = 120;

    private static readonly BigInteger P256N = BigInteger.Parse("0FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551", System.Globalization.NumberStyles.HexNumber);

    /// <summary>The card's sign-in key, derived from its 32-byte owner key. Same card = same key everywhere.</summary>
    public static ECDsa CardKey(byte[] cardOwnerKey)
    {
        if (cardOwnerKey is not { Length: 32 }) throw new ArgumentException("a card owner key is 32 bytes");
        for (var i = 0; ; i++)
        {
            var d = HMACSHA256.HashData(cardOwnerKey, Encoding.ASCII.GetBytes($"exvs2-hub-card-key-v1|{i}"));
            var v = new BigInteger(d, isUnsigned: true, isBigEndian: true);
            if (v.IsZero || v >= P256N) continue;
            return ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = d });
        }
    }

    public static ECDsa NewKey() => ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public static byte[] PublicKey(ECDsa key) => key.ExportSubjectPublicKeyInfo();

    /// <summary>Public P-256 key from SubjectPublicKeyInfo bytes; null if it isn't one.</summary>
    public static ECDsa? ImportPublic(byte[]? spki)
    {
        if (spki is null || spki.Length is < 60 or > 200) return null;
        try
        {
            var k = ECDsa.Create();
            k.ImportSubjectPublicKeyInfo(spki, out var read);
            if (read != spki.Length || k.KeySize != 256) { k.Dispose(); return null; }
            return k;
        }
        catch (CryptographicException) { return null; }
    }

    /// <summary>Public id of a card's sign-in key: base64url(SHA-256(SPKI)) cut to 22 chars (132 bits).</summary>
    public static string PassId(byte[] cardSpki) => B64(SHA256.HashData(cardSpki))[..22];

    /// <summary>Fingerprint of a hub's identity key, published in the master list: base64url(SHA-256(SPKI)), 43 chars.</summary>
    public static string Fingerprint(byte[] spki) => B64(SHA256.HashData(spki));

    public static bool IsFingerprint(string? s) => s is { Length: 43 } && s.All(IsB64Char);
    public static bool IsPassId(string? s) => s is { Length: 22 } && s.All(IsB64Char);
    private static bool IsB64Char(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_';

    /// <summary>The relay name a card session gets on the hub: the Client's own name (cleaned, max 40) plus
    /// "#" and 6 chars of the pass id, so two cards can never share a name and nobody can pose as another card.</summary>
    public static string RelayName(string relayId, string passId)
    {
        var baseName = new string(TunnelConnection.Safe(relayId ?? "").Where(c => c != '#').Take(40).ToArray()).Trim();
        if (baseName.Length == 0) baseName = "card";
        return $"{baseName}#{passId[..6]}";
    }

    /// <summary>What the card signs to ask a matchmaker for a pass.</summary>
    public static byte[] RequestText(string passId, long unixSeconds, string nonce) =>
        Encoding.UTF8.GetBytes($"{RequestScheme}\n{passId}\n{unixSeconds}\n{nonce}");

    public static byte[] Sign(ECDsa key, byte[] data) => key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    public static bool Verify(ECDsa key, byte[] data, byte[]? sig) =>
        sig is { Length: 64 } && key.VerifyData(data, sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    /// <summary>The signed request a Client sends to POST /hub/pass.</summary>
    public static PassRequest MakeRequest(ECDsa cardKey, DateTimeOffset now)
    {
        var spki = PublicKey(cardKey);
        var ts = now.ToUnixTimeSeconds();
        var nonce = B64(RandomNumberGenerator.GetBytes(18));
        return new PassRequest(B64(spki), ts, nonce, B64(Sign(cardKey, RequestText(PassId(spki), ts, nonce))));
    }

    /// <summary>Checks a pass request (the card holds the key, the time is close). Returns the pass id or null with why.</summary>
    public static string? CheckRequest(PassRequest? r, DateTimeOffset now, out string error)
    {
        error = "bad request";
        if (r is null || r.Card is not { Length: <= 300 } || r.Nonce is not { Length: >= 16 and <= 64 } || !r.Nonce.All(IsB64Char) || r.Sig is not { Length: <= 120 }) return null;
        if (Math.Abs(now.ToUnixTimeSeconds() - r.Ts) > MaxClockSkewSeconds) { error = "clock"; return null; }
        var spki = FromB64(r.Card);
        using var key = ImportPublic(spki);
        if (key is null) { error = "bad card key"; return null; }
        var id = PassId(spki!);
        if (!Verify(key, RequestText(id, r.Ts, r.Nonce), FromB64(r.Sig))) { error = "bad signature"; return null; }
        error = "";
        return id;
    }

    /// <summary>A pass: base64url(claims JSON) "." base64url(ES256 signature over "exvs2-hub-pass-v1." + first part).</summary>
    public static string IssuePass(ECDsa issuerKey, string issuer, string passId, DateTimeOffset now, TimeSpan life)
        => IssuePass(issuerKey, issuer, passId, now, life, store: null);

    /// <summary>[2026-12-16 partner store] A pass that also names the partner store the card was paired into
    /// (<paramref name="store"/>: 32 lowercase hex, see <see cref="IsStoreId"/>). A hub lets such a card join the
    /// LM "pair-" + store, and nothing else changes; a hub that predates it ignores the claim.</summary>
    public static string IssuePass(ECDsa issuerKey, string issuer, string passId, DateTimeOffset now, TimeSpan life, string? store)
    {
        if (!IsIssuer(issuer)) throw new ArgumentException("issuer id: 1-40 of a-z A-Z 0-9 - _ .");
        if (!IsPassId(passId)) throw new ArgumentException("bad pass id");
        if (store is not null && !IsStoreId(store)) throw new ArgumentException("bad partner store id");
        var claims = new PassClaims(1, issuer, passId, now.ToUnixTimeSeconds(), (now + life).ToUnixTimeSeconds(), store);
        var body = B64(JsonSerializer.SerializeToUtf8Bytes(claims, CardJson.Default.PassClaims));
        return body + "." + B64(Sign(issuerKey, Encoding.ASCII.GetBytes(PassScheme + "." + body)));
    }

    /// <summary>Verifies a pass's signature (issuer trusted by <paramref name="issuerKey"/>) and times. Null + why on failure.</summary>
    public static PassClaims? VerifyPass(string? pass, Func<string, ECDsa?> issuerKey, DateTimeOffset now, out string error)
    {
        error = "bad pass";
        if (pass is not { Length: > 10 and <= MaxPassChars }) return null;
        var dot = pass.IndexOf('.');
        if (dot <= 0 || dot != pass.LastIndexOf('.')) return null;
        var body = pass[..dot];
        PassClaims? c;
        try { c = JsonSerializer.Deserialize(FromB64(body) ?? Array.Empty<byte>(), CardJson.Default.PassClaims); }
        catch (JsonException) { return null; }
        if (c is null || c.V != 1 || !IsIssuer(c.Iss) || !IsPassId(c.Card)) return null;
        if (c.Store is not null && !IsStoreId(c.Store)) return null;
        var key = issuerKey(c.Iss);
        if (key is null) { error = "pass from a matchmaker this hub doesn't trust"; return null; }
        if (!Verify(key, Encoding.ASCII.GetBytes(PassScheme + "." + body), FromB64(pass[(dot + 1)..]))) { error = "pass signature doesn't match"; return null; }
        var t = now.ToUnixTimeSeconds();
        if (c.Iat > t + MaxClockSkewSeconds) { error = "pass from the future (check the clock)"; return null; }
        if (c.Exp <= t - 5) { error = "pass expired"; return null; }
        if (c.Exp - c.Iat > 24 * 3600) { error = "pass lasts too long"; return null; }
        error = "";
        return c;
    }

    /// <summary>[2026-12-16 partner store] A partner store id: 32 lowercase hex characters (128 random bits).</summary>
    public static bool IsStoreId(string? s) => s is { Length: 32 } && s.All(ch => ch is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    public static bool IsIssuer(string? s) => s is { Length: >= 1 and <= 40 } && s.All(ch => IsB64Char(ch) || ch == '.');

    public static string B64(ReadOnlySpan<byte> b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[]? FromB64(string? s)
    {
        if (string.IsNullOrWhiteSpace(s) || s.Length > 8192) return null;
        var t = s.Trim().Replace('-', '+').Replace('_', '/');
        t = t.PadRight(t.Length + (4 - t.Length % 4) % 4, '=');
        try { return Convert.FromBase64String(t); } catch (FormatException) { return null; }
    }

    /// <summary>Loads (or makes, owner-only) a P-256 private key file: one line of base64 PKCS#8.</summary>
    public static ECDsa LoadOrCreateKey(string path)
    {
        if (File.Exists(path))
        {
            var k = ECDsa.Create();
            k.ImportPkcs8PrivateKey(Convert.FromBase64String(File.ReadAllText(path).Trim()), out _);
            return k;
        }
        var key = NewKey();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, Convert.ToBase64String(key.ExportPkcs8PrivateKey()) + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, path, overwrite: true);
        return key;
    }
}

public sealed record PassRequest(
    [property: JsonPropertyName("card")] string Card,
    [property: JsonPropertyName("ts")] long Ts,
    [property: JsonPropertyName("nonce")] string Nonce,
    [property: JsonPropertyName("sig")] string Sig);

public sealed record PassClaims(
    [property: JsonPropertyName("v")] int V,
    [property: JsonPropertyName("iss")] string Iss,
    [property: JsonPropertyName("card")] string Card,
    [property: JsonPropertyName("iat")] long Iat,
    [property: JsonPropertyName("exp")] long Exp,
    /// <summary>[2026-12-16 partner store] The partner store this card was paired into (null = none).</summary>
    [property: JsonPropertyName("store"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Store = null);

/// <summary>A matchmaker's public pass key (GET /hub/pass-key).</summary>
public sealed record PassIssuerKey(
    [property: JsonPropertyName("iss")] string Iss,
    [property: JsonPropertyName("alg")] string Alg,
    [property: JsonPropertyName("publicKey")] string PublicKey);

/// <summary>What a relay needs to sign in with a card: the card's key and a fresh pass.</summary>
public sealed class CardCredential
{
    public required ECDsa CardKey { get; init; }
    public required string Pass { get; init; }
    /// <summary>Expected hub key fingerprint (from the master list); null = accept any hub key (logged as unpinned).</summary>
    public string? HubKeyPin { get; init; }
}

/// <summary>The hub side of card sign-in.</summary>
public sealed class CardSigninOptions
{
    /// <summary>The hub's identity key (signs every card handshake).</summary>
    public required ECDsa HubKey { get; init; }
    /// <summary>Trusted pass key for an issuer id, or null.</summary>
    public required Func<string, ECDsa?> IssuerKey { get; init; }
    /// <summary>Seats one card may hold across all its connections (default 2).</summary>
    public int MaxCabsPerCard { get; init; } = 2;
    /// <summary>Card connections from one address at once (default 4).</summary>
    public int MaxCardsPerIp { get; init; } = 4;
    /// <summary>Card connections on the whole hub at once (default 32; token relays don't count).</summary>
    public int MaxCardRelays { get; init; } = 32;
    /// <summary>Card handshakes per address per minute (default 12, burst 6).</summary>
    public int HandshakesPerIpPerMinute { get; init; } = 12;
    public IReadOnlySet<string> BannedCards { get; init; } = new HashSet<string>();
}

/// <summary>Small token bucket per key (address).</summary>
public sealed class KeyedRateLimiter(int perMinute, int burst, Func<long>? nowMs = null)
{
    private readonly ConcurrentDictionary<string, (double Tokens, long At)> _b = new();
    private readonly Func<long> _now = nowMs ?? (() => Environment.TickCount64);

    public bool Take(string key)
    {
        var now = _now();
        if (_b.Count > 10_000) foreach (var k in _b.Where(x => now - x.Value.At > 120_000).Select(x => x.Key).ToList()) _b.TryRemove(k, out _);
        var ok = false;
        _b.AddOrUpdate(key, _ => { ok = burst >= 1; return (burst - 1, now); }, (_, v) =>
        {
            var t = Math.Min(burst, v.Tokens + (now - v.At) * perMinute / 60_000.0);
            ok = t >= 1;
            return (ok ? t - 1 : t, now);
        });
        return ok;
    }
}

[JsonSerializable(typeof(PassClaims))]
[JsonSerializable(typeof(PassRequest))]
[JsonSerializable(typeof(PassIssuerKey))]
[JsonSerializable(typeof(CardIssuersFile))]
internal partial class CardJson : JsonSerializerContext;

/// <summary>The hub's --card-signin file.</summary>
public sealed class CardIssuersFile
{
    [JsonPropertyName("issuers")] public List<CardIssuerEntry> Issuers { get; set; } = new();
    [JsonPropertyName("maxCabsPerCard")] public int? MaxCabsPerCard { get; set; }
    [JsonPropertyName("maxCardsPerIp")] public int? MaxCardsPerIp { get; set; }
    [JsonPropertyName("maxCardRelays")] public int? MaxCardRelays { get; set; }
    [JsonPropertyName("handshakesPerIpPerMinute")] public int? HandshakesPerIpPerMinute { get; set; }
    [JsonPropertyName("bannedCards")] public List<string> BannedCards { get; set; } = new();

    public static CardIssuersFile Parse(string json) =>
        JsonSerializer.Deserialize(json, CardJson.Default.CardIssuersFile) ?? throw new InvalidDataException("empty card sign-in file");

    /// <summary>Issuer id -> public key from the entries that carry one (url-only entries are fetched by the host).</summary>
    public Dictionary<string, ECDsa> StaticKeys()
    {
        var d = new Dictionary<string, ECDsa>(StringComparer.Ordinal);
        foreach (var e in Issuers)
        {
            if (e.PublicKey is null) continue;
            if (!CardSignin.IsIssuer(e.Iss)) throw new InvalidDataException($"card sign-in: bad issuer id '{TunnelConnection.Safe(e.Iss ?? "", 40)}'");
            d[e.Iss!] = CardSignin.ImportPublic(CardSignin.FromB64(e.PublicKey)) ?? throw new InvalidDataException($"card sign-in: issuer '{e.Iss}' has no valid P-256 public key");
        }
        return d;
    }

    public static PassIssuerKey? ParseIssuerKey(string json)
    {
        try { return JsonSerializer.Deserialize(json, CardJson.Default.PassIssuerKey); } catch (JsonException) { return null; }
    }
}

public sealed class CardIssuerEntry
{
    [JsonPropertyName("iss")] public string? Iss { get; set; }
    [JsonPropertyName("publicKey")] public string? PublicKey { get; set; }
    /// <summary>Instead of a key: the matchmaker's /hub/pass-key URL (fetched at start and every 10 minutes).</summary>
    [JsonPropertyName("url")] public string? Url { get; set; }
}
