using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Exvs2LmStandin.Replays;

public sealed class Svd1Exception(string message) : Exception(message);

/// <summary>
/// The game's save container, as used by <c>29/replay_store/*.bin</c> and <c>replay_list.json</c>:
/// <code>
/// file = "svd1" | u32 1 | u64 bodyLength | SHA-1(first 16 bytes + body) | body
/// body = u64 check | u32 zlibLength | u16 0x0389 | u16 0x0064 | zlib(JSON)
/// check = CRC-64 of the zlib bytes: reflected, polynomial 0xC96C5795D7870F42 (the ECMA-182 / XZ polynomial),
///         initial value all ones and NO final XOR (so it is not the usual CRC-64/XZ, which inverts the result)
/// </code>
/// Verified against our own save files; zlib level 6 reproduces the game's output. A replay that a cab sends to the
/// LM (ULG 26) is exactly one such <em>body</em>; the cab's ULG 24 carries the same CRC-64 of that whole body.
/// </summary>
public static class Svd1
{
    public const ushort InnerMagic = 0x0389, InnerVersion = 0x0064;
    public const int HeaderLength = 36, InnerHeaderLength = 16;
    /// <summary>The game refuses to inflate more than 64 MiB.</summary>
    public const int MaxJsonBytes = 64 << 20;
    private static readonly byte[] Magic = "svd1"u8.ToArray();
    private static readonly ulong[] Table = BuildTable();

    private static ulong[] BuildTable()
    {
        const ulong poly = 0xC96C5795D7870F42UL;
        var t = new ulong[256];
        for (var i = 0; i < 256; i++)
        {
            var c = (ulong)i;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ poly : c >> 1;
            t[i] = c;
        }
        return t;
    }

    /// <summary>The game's 64-bit check (see the class summary). <paramref name="seed"/> chains calls.</summary>
    public static ulong Crc64(ReadOnlySpan<byte> data, ulong seed = ulong.MaxValue)
    {
        var c = seed;
        foreach (var b in data) c = (c >> 8) ^ Table[(byte)(c ^ b)];
        return c;
    }

    /// <summary>Compresses <paramref name="json"/> into a body (inner header + zlib, level 6).</summary>
    public static byte[] Body(ReadOnlySpan<byte> json)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(json);
        var zl = ms.ToArray();
        var b = new byte[InnerHeaderLength + zl.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(b, Crc64(zl));
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), (uint)zl.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(12), InnerMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(14), InnerVersion);
        zl.CopyTo(b, InnerHeaderLength);
        return b;
    }

    /// <summary>The whole file for one body.</summary>
    public static byte[] Wrap(ReadOnlySpan<byte> body)
    {
        var f = new byte[HeaderLength + body.Length];
        Magic.CopyTo(f, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(f.AsSpan(8), (ulong)body.Length);
        body.CopyTo(f.AsSpan(HeaderLength));
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        sha.AppendData(f, 0, 16);
        sha.AppendData(body);
        sha.GetHashAndReset(f.AsSpan(16, 20));
        return f;
    }

    /// <summary>The body of a file, after checking the magic, version, length and SHA-1.</summary>
    public static byte[] Unwrap(ReadOnlySpan<byte> file)
    {
        if (file.Length < HeaderLength + InnerHeaderLength || !file[..4].SequenceEqual(Magic)) throw new Svd1Exception("not an svd1 file");
        if (BinaryPrimitives.ReadUInt32LittleEndian(file[4..]) != 1) throw new Svd1Exception("unsupported svd1 version");
        var len = BinaryPrimitives.ReadUInt64LittleEndian(file[8..]);
        if (len > (ulong)(file.Length - HeaderLength)) throw new Svd1Exception("svd1 length is wrong");
        var body = file.Slice(HeaderLength, (int)len);
        Span<byte> h = stackalloc byte[20];
        using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1)) { sha.AppendData(file[..16]); sha.AppendData(body); sha.GetHashAndReset(h); }
        if (!h.SequenceEqual(file.Slice(16, 20))) throw new Svd1Exception("svd1 checksum doesn't match");
        return body.ToArray();
    }

    /// <summary>The JSON in a body, after the same checks the game makes (length, magic, version, CRC-64), inflated
    /// with a size cap.</summary>
    public static byte[] Json(ReadOnlySpan<byte> body, int maxJson = MaxJsonBytes)
    {
        if (body.Length <= InnerHeaderLength) throw new Svd1Exception("body is too short");
        var zlen = BinaryPrimitives.ReadInt32LittleEndian(body[8..]);
        if (zlen != body.Length - InnerHeaderLength) throw new Svd1Exception("inner length is wrong");
        if (BinaryPrimitives.ReadUInt16LittleEndian(body[12..]) != InnerMagic || BinaryPrimitives.ReadUInt16LittleEndian(body[14..]) != InnerVersion)
            throw new Svd1Exception("inner header is wrong");
        var zl = body[InnerHeaderLength..];
        if (Crc64(zl) != BinaryPrimitives.ReadUInt64LittleEndian(body)) throw new Svd1Exception("data check doesn't match");
        try
        {
            using var z = new ZLibStream(new MemoryStream(zl.ToArray()), CompressionMode.Decompress);
            using var o = new MemoryStream();
            var buf = new byte[81920];
            int n;
            while ((n = z.Read(buf, 0, buf.Length)) > 0)
            {
                if (o.Length + n > maxJson) throw new Svd1Exception("data is too large");
                o.Write(buf, 0, n);
            }
            return o.ToArray();
        }
        catch (InvalidDataException) { throw new Svd1Exception("data isn't a zlib stream"); }
    }
}
