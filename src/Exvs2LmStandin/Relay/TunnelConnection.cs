using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Exvs2LmStandin.Relay;

public sealed class TunnelAuthException(string message) : Exception(message);

/// <summary>
/// A relay-hub connection over any ordered byte stream (TCP in practice). Length-prefixed
/// frames (u32 LE); the handshake frames are plain, everything after is AES-GCM sealed.
/// <code>
/// relay -> hub  "EXLR" ver=1 | clientNonce[32] | idLen u8 | relayId
/// hub -> relay  "EXLH" ver=1 | serverNonce[32]
/// relay -> hub  HMAC(token, 'c' | cn | sn | id)
/// hub -> relay  HMAC(token, 's' | cn | sn | id)      (hub closes instead if the relay's proof is wrong)
/// then          sealed frames: counter u64 | AES-256-GCM(TunnelMessage) | tag[16]
/// </code>
/// </summary>
public sealed class TunnelConnection : IAsyncDisposable
{
    public const int MaxFrame = 1 << 20;
    /// <summary>[2026-11-24 security audit H2] Largest frame before the handshake is done (no keys yet). The biggest real
    /// one is the card proof (pass of at most <see cref="CardSignin.MaxPassChars"/> + card key + signature, about 2.3 KiB),
    /// so an unauthenticated peer can no longer make the hub hold 1 MiB per connection.</summary>
    public const int MaxHandshakeFrame = 8 * 1024;
    /// <summary>[2026-11-24 security audit H2] Bodies above this are read in growing pieces: memory follows the bytes that
    /// actually arrived, not the length a peer announced.</summary>
    internal const int ReadChunk = 64 * 1024;
    public const byte Version = 1;
    private static readonly byte[] ClientMagic = "EXLR"u8.ToArray();
    private static readonly byte[] ServerMagic = "EXLH"u8.ToArray();
    /// <summary>[2026-11-20] Card sign-in hello (relay) and answer (hub).</summary>
    private static readonly byte[] CardMagic = "EXLC"u8.ToArray();
    private static readonly byte[] CardServerMagic = "EXLK"u8.ToArray();

    private readonly Stream _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private FrameCipher? _send;
    private FrameCipher? _recv;

    public string RelayId { get; private set; } = "";
    /// <summary>[2026-11-20] Set when the peer signed in with a card: the card's pass id (public).</summary>
    public string? CardPassId { get; private set; }
    /// <summary>[2026-12-16 partner store] The partner store the card's pass names (hub side; null = none).</summary>
    public string? CardStore { get; private set; }
    /// <summary>[2026-11-20] Client side of a card sign-in: the hub's key fingerprint.</summary>
    public string? HubKeyFingerprint { get; private set; }

    private TunnelConnection(Stream stream) => _stream = stream;

    public static async Task<TunnelConnection> ConnectAsClientAsync(Stream stream, string relayId, byte[] token, CancellationToken ct)
    {
        if (Encoding.UTF8.GetByteCount(relayId) is 0 or > 64) throw new ArgumentException("relay id must be 1-64 bytes");
        var c = new TunnelConnection(stream) { RelayId = relayId };
        var cn = RandomNumberGenerator.GetBytes(TunnelCrypto.NonceLength);
        var id = Encoding.UTF8.GetBytes(relayId);
        await c.WriteFrameAsync(ClientMagic.Append(Version).Concat(cn).Append((byte)id.Length).Concat(id).ToArray(), ct);
        var hello = await c.ReadFrameAsync(ct) ?? throw new TunnelAuthException("hub closed the connection");
        if (hello.Length != 5 + TunnelCrypto.NonceLength || !hello.AsSpan(0, 4).SequenceEqual(ServerMagic) || hello[4] != Version)
            throw new TunnelAuthException("not an LM relay hub (or a different version)");
        var sn = hello.AsSpan(5).ToArray();
        await c.WriteFrameAsync(TunnelCrypto.Proof(token, 'c', cn, sn, relayId), ct);
        var proof = await c.ReadFrameAsync(ct) ?? throw new TunnelAuthException("hub rejected the relay token");
        if (!TunnelCrypto.ProofMatches(TunnelCrypto.Proof(token, 's', cn, sn, relayId), proof))
            throw new TunnelAuthException("hub could not prove it knows the token");
        var (c2s, s2c) = TunnelCrypto.DeriveKeys(token, cn, sn, relayId);
        c._send = new FrameCipher(c2s);
        c._recv = new FrameCipher(s2c);
        return c;
    }

    /// <param name="tokenFor">Token for a relay id, or null if unknown.</param>
    /// <param name="card">Card sign-in (null = off: card hellos are refused).</param>
    public static async Task<TunnelConnection> AcceptAsServerAsync(Stream stream, Func<string, byte[]?> tokenFor, CancellationToken ct, CardServerSide? card = null)
    {
        var c = new TunnelConnection(stream);
        var hello = await c.ReadFrameAsync(ct) ?? throw new TunnelAuthException("relay closed the connection");
        if (hello.Length >= 5 && hello.AsSpan(0, 4).SequenceEqual(CardMagic))
        {
            if (card is null) throw new TunnelAuthException("card sign-in is off on this hub");
            await c.AcceptCardAsync(hello, card, ct);
            return c;
        }
        if (hello.Length < 5 + TunnelCrypto.NonceLength + 2 || !hello.AsSpan(0, 4).SequenceEqual(ClientMagic) || hello[4] != Version)
            throw new TunnelAuthException("not an LM relay (or a different version)");
        var cn = hello.AsSpan(5, TunnelCrypto.NonceLength).ToArray();
        var idLen = hello[5 + TunnelCrypto.NonceLength];
        if (idLen == 0 || hello.Length != 6 + TunnelCrypto.NonceLength + idLen) throw new TunnelAuthException("bad relay hello");
        var relayId = Encoding.UTF8.GetString(hello, 6 + TunnelCrypto.NonceLength, idLen);
        var sn = RandomNumberGenerator.GetBytes(TunnelCrypto.NonceLength);
        await c.WriteFrameAsync(ServerMagic.Append(Version).Concat(sn).ToArray(), ct);
        var proof = await c.ReadFrameAsync(ct) ?? throw new TunnelAuthException("relay closed the connection");
        var token = tokenFor(relayId);
        // Unknown id and wrong token look the same to the relay.
        var expected = TunnelCrypto.Proof(token ?? RandomNumberGenerator.GetBytes(32), 'c', cn, sn, relayId);
        if (token is null || !TunnelCrypto.ProofMatches(expected, proof)) throw new TunnelAuthException($"relay '{Safe(relayId)}' failed authentication");
        await c.WriteFrameAsync(TunnelCrypto.Proof(token, 's', cn, sn, relayId), ct);
        var (c2s, s2c) = TunnelCrypto.DeriveKeys(token, cn, sn, relayId);
        c._send = new FrameCipher(s2c);
        c._recv = new FrameCipher(c2s);
        c.RelayId = relayId;
        return c;
    }

    // ---- [2026-11-20] card sign-in ----------------------------------------------------------------------------
    // relay -> hub  "EXLC" ver=1 | cn[32] | ephLen u16 | relay ECDH P-256 SPKI | idLen u8 | relayId
    // hub -> relay  "EXLK" ver=1 | sn[32] | ephLen u16 | hub ECDH SPKI | keyLen u16 | hub identity SPKI | sigLen u16 | ES256(hub, T)
    // relay -> hub  passLen u16 | pass | keyLen u16 | card SPKI | sigLen u16 | ES256(card, T | "card")
    // hub -> relay  1 | nameLen u8 | relay name on the hub      or   0 | UTF-8 reason (then the hub closes)
    // then          sealed frames, keys = HKDF(SHA-256(T | ECDH secret), cn | sn, name)
    // T = SHA-256("exvs2-lm-relay card v1" | cn | sn | id | relay eph | hub eph | hub identity), all length-prefixed.

    /// <summary>Signs in to a hub with a card (no relay token). Throws <see cref="TunnelAuthException"/> with the hub's reason.</summary>
    public static async Task<TunnelConnection> ConnectWithCardAsync(Stream stream, string relayId, CardCredential cred, CancellationToken ct)
    {
        if (Encoding.UTF8.GetByteCount(relayId) is 0 or > 64) throw new ArgumentException("relay id must be 1-64 bytes");
        var c = new TunnelConnection(stream);
        var cn = RandomNumberGenerator.GetBytes(TunnelCrypto.NonceLength);
        var id = Encoding.UTF8.GetBytes(relayId);
        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var ephPub = eph.ExportSubjectPublicKeyInfo();
        await c.WriteFrameAsync(Concat(CardMagic, new[] { Version }, cn, U16(ephPub), ephPub, new[] { (byte)id.Length }, id), ct);
        var hello = await c.ReadFrameAsync(ct) ?? throw new TunnelAuthException("hub closed the connection (it may not offer card sign-in)");
        if (hello.Length >= 1 && hello[0] == 0) throw new TunnelAuthException("hub refused the card: " + Safe(Encoding.UTF8.GetString(hello, 1, Math.Min(hello.Length - 1, 240)), 240));
        if (hello.Length < 5 || !hello.AsSpan(0, 4).SequenceEqual(CardServerMagic) || hello[4] != Version)
            throw new TunnelAuthException("not an LM relay hub with card sign-in (or a different version)");
        var r = new Reader(hello, 5);
        var sn = r.Bytes(TunnelCrypto.NonceLength);
        var hubEph = r.Chunk16(); var hubKey = r.Chunk16(); var hubSig = r.Chunk16();
        if (!r.AtEnd) throw new TunnelAuthException("bad hub answer");
        var t = CardTranscript(cn, sn, id, ephPub, hubEph, hubKey);
        using (var hk = CardSignin.ImportPublic(hubKey))
            if (hk is null || !CardSignin.Verify(hk, t, hubSig)) throw new TunnelAuthException("the hub's signature doesn't match its key");
        var fp = CardSignin.Fingerprint(hubKey);
        if (cred.HubKeyPin is { Length: > 0 } pin && !string.Equals(pin.Trim(), fp, StringComparison.Ordinal))
            throw new TunnelAuthException("the hub's key doesn't match the one in the master list (wrong address, or the hub changed its key)");
        var pass = Encoding.UTF8.GetBytes(cred.Pass);
        var cardPub = CardSignin.PublicKey(cred.CardKey);
        var cardSig = CardSignin.Sign(cred.CardKey, Concat(t, "card"u8.ToArray()));
        await c.WriteFrameAsync(Concat(U16(pass), pass, U16(cardPub), cardPub, U16(cardSig), cardSig), ct);
        var res = await c.ReadFrameAsync(ct) ?? throw new TunnelAuthException("hub refused the card sign-in");
        if (res.Length < 1) throw new TunnelAuthException("bad hub answer");
        if (res[0] != 1) throw new TunnelAuthException("hub refused the card: " + Safe(Encoding.UTF8.GetString(res, 1, Math.Min(res.Length - 1, 240)), 240));
        if (res.Length < 2 || res.Length != 2 + res[1]) throw new TunnelAuthException("bad hub answer");
        var name = Encoding.UTF8.GetString(res, 2, res[1]);
        using var hubEphKey = ECDiffieHellman.Create();
        hubEphKey.ImportSubjectPublicKeyInfo(hubEph, out _);
        var secret = eph.DeriveKeyFromHash(hubEphKey.PublicKey, HashAlgorithmName.SHA256, t, null);
        var (c2s, s2c) = TunnelCrypto.DeriveKeys(secret, cn, sn, name);
        c._send = new FrameCipher(c2s);
        c._recv = new FrameCipher(s2c);
        c.RelayId = name;
        c.CardPassId = CardSignin.PassId(cardPub);
        c.HubKeyFingerprint = fp;
        return c;
    }

    private async Task AcceptCardAsync(byte[] hello, CardServerSide card, CancellationToken ct)
    {
        if (hello[4] != Version) throw new TunnelAuthException("not an LM relay (or a different version)");
        if (card.PreCheck() is { } busy) { await WriteFrameAsync(Refusal(busy), ct); throw new TunnelAuthException("card sign-in refused: " + busy); }
        byte[] cn, relayEph, id;
        try
        {
            var r = new Reader(hello, 5);
            cn = r.Bytes(TunnelCrypto.NonceLength);
            relayEph = r.Chunk16();
            var idLen = r.Bytes(1)[0];
            id = r.Bytes(idLen);
            if (idLen == 0 || idLen > 64 || !r.AtEnd) throw new TunnelAuthException("bad card hello");
        }
        catch (ArgumentOutOfRangeException) { throw new TunnelAuthException("bad card hello"); }
        using var relayEphKey = ECDiffieHellman.Create();
        try { relayEphKey.ImportSubjectPublicKeyInfo(relayEph, out var read); if (read != relayEph.Length || relayEphKey.KeySize != 256) throw new CryptographicException(); }
        catch (CryptographicException) { throw new TunnelAuthException("bad card hello key"); }
        var sn = RandomNumberGenerator.GetBytes(TunnelCrypto.NonceLength);
        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var ephPub = eph.ExportSubjectPublicKeyInfo();
        var hubKey = CardSignin.PublicKey(card.HubKey);
        var t = CardTranscript(cn, sn, id, relayEph, ephPub, hubKey);
        var hubSig = CardSignin.Sign(card.HubKey, t);
        await WriteFrameAsync(Concat(CardServerMagic, new[] { Version }, sn, U16(ephPub), ephPub, U16(hubKey), hubKey, U16(hubSig), hubSig), ct);
        var proof = await ReadFrameAsync(ct) ?? throw new TunnelAuthException("relay closed the connection");
        string pass; byte[] cardPub, cardSig;
        try
        {
            var r = new Reader(proof, 0);
            var pb = r.Chunk16();
            if (pb.Length > CardSignin.MaxPassChars) throw new TunnelAuthException("pass too long");
            pass = Encoding.UTF8.GetString(pb); cardPub = r.Chunk16(); cardSig = r.Chunk16();
            if (!r.AtEnd) throw new TunnelAuthException("bad card proof");
        }
        catch (ArgumentOutOfRangeException) { throw new TunnelAuthException("bad card proof"); }
        string? why = null;
        using var cardKey = CardSignin.ImportPublic(cardPub);
        string passId = "";
        string? store = null;
        if (cardKey is null || !CardSignin.Verify(cardKey, Concat(t, "card"u8.ToArray()), cardSig)) why = "the card's signature doesn't match";
        else
        {
            passId = CardSignin.PassId(cardPub);
            var claims = CardSignin.VerifyPass(pass, card.IssuerKey, card.Now(), out var perr);
            if (claims is null) why = perr;
            else if (claims.Card != passId) why = "that pass is for another card";
            else store = claims.Store;
        }
        var relayId = Encoding.UTF8.GetString(id);
        var name = why is null ? CardSignin.RelayName(relayId, passId) : "";
        if (why is null && card.Admit(passId, name) is { } refused) why = refused;
        if (why is not null) { await WriteFrameAsync(Refusal(why), ct); throw new TunnelAuthException($"card '{(passId.Length > 0 ? passId[..6] : "?")}' refused: {why}"); }
        var nb = Encoding.UTF8.GetBytes(name);
        await WriteFrameAsync(Concat(new byte[] { 1, (byte)nb.Length }, nb), ct);
        var secret = eph.DeriveKeyFromHash(relayEphKey.PublicKey, HashAlgorithmName.SHA256, t, null);
        var (c2s, s2c) = TunnelCrypto.DeriveKeys(secret, cn, sn, name);
        _send = new FrameCipher(s2c);
        _recv = new FrameCipher(c2s);
        RelayId = name;
        CardPassId = passId;
        CardStore = store;
    }

    private static byte[] Refusal(string why) => Concat(new byte[] { 0 }, Encoding.UTF8.GetBytes(Safe(why, 200)));

    private static byte[] CardTranscript(byte[] cn, byte[] sn, byte[] id, byte[] relayEph, byte[] hubEph, byte[] hubKey) =>
        SHA256.HashData(Concat("exvs2-lm-relay card v1"u8.ToArray(), cn, sn, new[] { (byte)id.Length }, id, U16(relayEph), relayEph, U16(hubEph), hubEph, U16(hubKey), hubKey));

    private static byte[] U16(byte[] b) { var x = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(x, checked((ushort)b.Length)); return x; }
    private static byte[] Concat(params byte[][] parts) { var o = new byte[parts.Sum(p => p.Length)]; var i = 0; foreach (var p in parts) { p.CopyTo(o, i); i += p.Length; } return o; }

    private sealed class Reader(byte[] b, int pos)
    {
        public byte[] Bytes(int n) { if (n < 0 || pos + n > b.Length) throw new ArgumentOutOfRangeException(nameof(n)); var r = b.AsSpan(pos, n).ToArray(); pos += n; return r; }
        public byte[] Chunk16() { var l = Bytes(2); return Bytes(BinaryPrimitives.ReadUInt16LittleEndian(l)); }
        public bool AtEnd => pos == b.Length;
    }

    /// <summary>Printable relay id for logs (control characters removed).</summary>
    public static string Safe(string s, int max = 64) => new(s.Where(ch => !char.IsControl(ch)).Take(max).ToArray());

    public async Task SendAsync(TunnelMessage m, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try { await WriteFrameUnlockedAsync(_send!.Seal(m.Encode()), ct); }
        finally { _writeLock.Release(); }
    }

    /// <summary>Null when the peer closed cleanly. Throws on tampering, replay or a malformed message.</summary>
    public async Task<TunnelMessage?> ReceiveAsync(CancellationToken ct)
    {
        var frame = await ReadFrameAsync(ct);
        if (frame is null) return null;
        var plain = _recv!.Open(frame);
        if (!TunnelMessage.TryDecode(plain, out var m)) throw new InvalidDataException("malformed tunnel message");
        return m;
    }

    private async Task WriteFrameAsync(byte[] body, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try { await WriteFrameUnlockedAsync(body, ct); }
        finally { _writeLock.Release(); }
    }

    private async Task WriteFrameUnlockedAsync(byte[] body, CancellationToken ct)
    {
        var buf = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buf, body.Length);
        body.CopyTo(buf, 4);
        await _stream.WriteAsync(buf, ct);
        await _stream.FlushAsync(ct);
    }

    private async Task<byte[]?> ReadFrameAsync(CancellationToken ct)
    {
        var len = new byte[4];
        if (!await ReadExactAsync(len, ct)) return null;
        var n = BinaryPrimitives.ReadInt32LittleEndian(len);
        var max = _recv is null ? MaxHandshakeFrame : MaxFrame;
        if (n < 0 || n > max) throw new InvalidDataException(_recv is null ? "handshake frame too large" : "tunnel frame too large");
        if (n <= ReadChunk)
        {
            var body = new byte[n];
            if (!await ReadExactAsync(body, ct)) throw new EndOfStreamException("tunnel closed mid-frame");
            return body;
        }
        // [2026-11-24 security audit H2] delayed allocation: grow as the data comes in
        var buf = new byte[ReadChunk];
        var got = 0;
        while (got < n)
        {
            if (got == buf.Length) Array.Resize(ref buf, (int)Math.Min(n, (long)buf.Length * 2));
            var r = await _stream.ReadAsync(buf.AsMemory(got, buf.Length - got), ct);
            if (r == 0) throw new EndOfStreamException("tunnel closed mid-frame");
            got += r;
        }
        return buf;
    }

    private async Task<bool> ReadExactAsync(byte[] buf, CancellationToken ct)
    {
        var got = 0;
        while (got < buf.Length)
        {
            var n = await _stream.ReadAsync(buf.AsMemory(got), ct);
            if (n == 0)
            {
                if (got == 0) return false;
                throw new EndOfStreamException("tunnel closed mid-frame");
            }
            got += n;
        }
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        _send?.Dispose();
        _recv?.Dispose();
        await _stream.DisposeAsync();
    }
}

/// <summary>[2026-11-20] Hub side of card sign-in for <see cref="TunnelConnection.AcceptAsServerAsync"/>.</summary>
public sealed class CardServerSide
{
    public required ECDsa HubKey { get; init; }
    public required Func<string, ECDsa?> IssuerKey { get; init; }
    /// <summary>Before any crypto: null = go on, else the reason (rate limit, hub full of cards).</summary>
    public Func<string?> PreCheck { get; init; } = () => null;
    /// <summary>After the pass and the card's signature check out: null = admit (pass id, relay name), else the reason.</summary>
    public Func<string, string, string?> Admit { get; init; } = (_, _) => null;
    public Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;
}
