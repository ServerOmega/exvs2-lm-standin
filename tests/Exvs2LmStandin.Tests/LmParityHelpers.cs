using System.Buffers.Binary;
using Exvs2LmStandin.Lm;

namespace Exvs2LmStandin.Tests;

/// <summary>[2026-11-29, EXV-43] Test helpers: the official LM only acts on a terminal it registered (ULG 9).</summary>
internal static class LmParity
{
    public static byte[] Ulg(ushort id, int len, uint cab, Action<byte[]>? fill = null)
    {
        var p = new byte[len];
        BinaryPrimitives.WriteUInt32LittleEndian(p, (uint)len);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4), id);
        if (len >= 28) BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(24), cab);
        fill?.Invoke(p);
        return p;
    }

    /// <summary>ULG 9 (entry target) for <paramref name="cab"/> at seat <paramref name="index"/>.</summary>
    public static byte[] Terminal9(uint cab, uint index) => Ulg(9, 64, cab, p =>
    {
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(28), index);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(32), 0x0A01A8C0u + (index << 24));
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(48), 48000 + index);
    });

    public static IReadOnlyList<LmOutbound> Register(LmBootResponder r, uint cab, uint index) => r.OnUlg(Terminal9(cab, index));
}
