using System.Buffers.Binary;
using System.Net;

namespace Exvs2LmStandin.Discovery;

/// <summary>
/// 276-byte UDP announce on port 49000. Field layout decoded from our own captures of a real
/// LM and cab (2026-11-14 / 2026-11-17). All integers little-endian.
/// <code>
///  0  u8[4] tag 33 a0 01 00         28 u8[4] tag repeated
///  4  ipv4  announcer address       48 u32  group/session value (cab and its LM match)
///  8  u16   discovery port (49000)  56 u16  role (1 = client/cab, 2 = LM)
/// 12  u32   flag (0 broadcast, 1 = direct reply)
/// 16  u32   total length (0x114)    58 u16  terminal index (cab), 0 for LM
/// 20  u32   version (1)             64 ipv4 announcer address again
/// 24  u16   13   26 u16 30          80 u16  session port (LM 48000, cab 48001+index)
/// </code>
/// Everything else was zero in every capture.
/// </summary>
public sealed class DiscoveryPacket
{
    public const int PacketLength = 276;
    public const int KnownPrefixLength = 10;
    public static readonly byte[] Tag = { 0x33, 0xA0, 0x01, 0x00 };
    public const int DefaultPort = 49000;
    public const ushort LmSessionPort = 48000;
    public const ushort ClientSessionPortBase = 48001;

    public const int FlagOffset = 12;
    public const int LengthOffset = 16;
    public const int VersionOffset = 20;
    public const int ConstAOffset = 24;
    public const int ConstBOffset = 26;
    public const int Tag2Offset = 28;
    public const int GroupOffset = 48;
    public const int RoleOffset = 56;
    public const int IndexOffset = 58;
    public const int Address2Offset = 64;
    public const int SessionPortOffset = 80;

    public const ushort RoleClient = 1;
    public const ushort RoleLm = 2;

    public IPAddress Address { get; init; } = IPAddress.Loopback;
    public ushort Port { get; init; } = DefaultPort;
    public uint Flag { get; init; }
    public uint Group { get; init; }
    public ushort Role { get; init; }
    public ushort TerminalIndex { get; init; }
    public ushort SessionPort { get; init; }

    /// <summary>Raw bytes 10..275 as received (for logging); ignored by <see cref="ToBytes"/>.</summary>
    public byte[] Trailer { get; init; } = new byte[PacketLength - KnownPrefixLength];

    public bool IsLm => Role == RoleLm;
    public bool IsClient => Role == RoleClient;

    public static bool TryParse(ReadOnlySpan<byte> buffer, out DiscoveryPacket packet)
    {
        packet = null!;
        if (buffer.Length != PacketLength)
        {
            return false;
        }

        if (!buffer[..4].SequenceEqual(Tag))
        {
            return false;
        }

        packet = new DiscoveryPacket
        {
            Address = new IPAddress(buffer.Slice(4, 4)),
            Port = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(8, 2)),
            Flag = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(FlagOffset, 4)),
            Group = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(GroupOffset, 4)),
            Role = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(RoleOffset, 2)),
            TerminalIndex = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(IndexOffset, 2)),
            SessionPort = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(SessionPortOffset, 2)),
            Trailer = buffer.Slice(KnownPrefixLength).ToArray()
        };
        return true;
    }

    public byte[] ToBytes()
    {
        var data = new byte[PacketLength];
        var span = data.AsSpan();
        var addr = Address.GetAddressBytes();
        if (addr.Length != 4)
        {
            throw new InvalidOperationException("Discovery announces are IPv4-only.");
        }

        Tag.CopyTo(span);
        addr.CopyTo(span[4..]);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(8, 2), Port);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(FlagOffset, 4), Flag);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(LengthOffset, 4), PacketLength);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(VersionOffset, 4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(ConstAOffset, 2), 13);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(ConstBOffset, 2), 30);
        Tag.CopyTo(span[Tag2Offset..]);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(GroupOffset, 4), Group);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(RoleOffset, 2), Role);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(IndexOffset, 2), TerminalIndex);
        addr.CopyTo(span[Address2Offset..]);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(SessionPortOffset, 2), SessionPort);
        return data;
    }
}
