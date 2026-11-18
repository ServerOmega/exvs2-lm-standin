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
    public const byte Version = 1;
    private static readonly byte[] ClientMagic = "EXLR"u8.ToArray();
    private static readonly byte[] ServerMagic = "EXLH"u8.ToArray();

    private readonly Stream _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private FrameCipher? _send;
    private FrameCipher? _recv;

    public string RelayId { get; private set; } = "";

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
    public static async Task<TunnelConnection> AcceptAsServerAsync(Stream stream, Func<string, byte[]?> tokenFor, CancellationToken ct)
    {
        var c = new TunnelConnection(stream);
        var hello = await c.ReadFrameAsync(ct) ?? throw new TunnelAuthException("relay closed the connection");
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
        if (n < 0 || n > MaxFrame) throw new InvalidDataException("tunnel frame too large");
        var body = new byte[n];
        if (!await ReadExactAsync(body, ct)) throw new EndOfStreamException("tunnel closed mid-frame");
        return body;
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
