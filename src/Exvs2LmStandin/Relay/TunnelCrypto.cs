using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Exvs2LmStandin.Relay;

/// <summary>
/// Relay/hub authentication and frame protection from one shared token per relay.
/// <list type="bullet">
/// <item>Mutual challenge-response: both sides prove they know the token with
/// HMAC-SHA256(token, role | clientNonce | serverNonce | relayId); the token itself is never sent.</item>
/// <item>Per-connection keys: HKDF-SHA256(token, salt = both nonces), one AES-256-GCM key per direction.</item>
/// <item>Every frame carries a 64-bit counter used as the GCM nonce; the receiver requires the
/// exact next counter, so replayed, dropped, reordered or modified frames end the connection.</item>
/// </list>
/// </summary>
public static class TunnelCrypto
{
    public const int NonceLength = 32;
    public const int MacLength = 32;
    public const int TagLength = 16;
    public const int MinTokenLength = 16;

    public static byte[] TokenBytes(string token)
    {
        var t = token.Trim();
        if (t.Length < MinTokenLength) throw new ArgumentException($"relay token must be at least {MinTokenLength} characters");
        return Encoding.UTF8.GetBytes(t);
    }

    public static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] Proof(byte[] token, char role, byte[] clientNonce, byte[] serverNonce, string relayId)
    {
        var id = Encoding.UTF8.GetBytes(relayId);
        var msg = new byte[1 + clientNonce.Length + serverNonce.Length + id.Length];
        msg[0] = (byte)role;
        clientNonce.CopyTo(msg, 1);
        serverNonce.CopyTo(msg, 1 + clientNonce.Length);
        id.CopyTo(msg, 1 + clientNonce.Length + serverNonce.Length);
        return HMACSHA256.HashData(token, msg);
    }

    public static bool ProofMatches(byte[] expected, byte[] got) => got.Length == expected.Length && CryptographicOperations.FixedTimeEquals(expected, got);

    public static (byte[] ClientToServer, byte[] ServerToClient) DeriveKeys(byte[] token, byte[] clientNonce, byte[] serverNonce, string relayId)
    {
        var salt = clientNonce.Concat(serverNonce).ToArray();
        var prk = HKDF.Extract(HashAlgorithmName.SHA256, token, salt);
        var c2s = HKDF.Expand(HashAlgorithmName.SHA256, prk, 32, Encoding.UTF8.GetBytes("exvs2-lm-relay v1 c2s " + relayId));
        var s2c = HKDF.Expand(HashAlgorithmName.SHA256, prk, 32, Encoding.UTF8.GetBytes("exvs2-lm-relay v1 s2c " + relayId));
        return (c2s, s2c);
    }
}

/// <summary>One direction of a protected tunnel: seals or opens frames with a strict counter.</summary>
public sealed class FrameCipher : IDisposable
{
    private readonly AesGcm _gcm;
    private ulong _counter;

    public FrameCipher(byte[] key) => _gcm = new AesGcm(key, TunnelCrypto.TagLength);

    /// <summary>Frame body: counter u64 | ciphertext | tag.</summary>
    public byte[] Seal(byte[] plain)
    {
        var ctr = ++_counter;
        var frame = new byte[8 + plain.Length + TunnelCrypto.TagLength];
        BinaryPrimitives.WriteUInt64LittleEndian(frame, ctr);
        _gcm.Encrypt(Nonce(ctr), plain, frame.AsSpan(8, plain.Length), frame.AsSpan(8 + plain.Length), frame.AsSpan(0, 8));
        return frame;
    }

    /// <summary>Throws on a wrong counter or a failed tag.</summary>
    public byte[] Open(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 8 + TunnelCrypto.TagLength) throw new CryptographicException("short frame");
        var ctr = BinaryPrimitives.ReadUInt64LittleEndian(frame);
        if (ctr != _counter + 1) throw new CryptographicException("frame out of order or replayed");
        var plain = new byte[frame.Length - 8 - TunnelCrypto.TagLength];
        _gcm.Decrypt(Nonce(ctr), frame.Slice(8, plain.Length), frame.Slice(8 + plain.Length), plain, frame.Slice(0, 8));
        _counter = ctr;
        return plain;
    }

    private static byte[] Nonce(ulong ctr)
    {
        var n = new byte[12];
        BinaryPrimitives.WriteUInt64LittleEndian(n.AsSpan(4), ctr);
        return n;
    }

    public void Dispose() => _gcm.Dispose();
}
