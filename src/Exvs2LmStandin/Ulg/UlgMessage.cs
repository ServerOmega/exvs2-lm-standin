using System.Buffers.Binary;

namespace Exvs2LmStandin.Ulg;

public sealed class UlgMessage
{
    public ushort Id { get; init; }
    public ushort Flag { get; init; }
    public byte[] Body { get; init; } = Array.Empty<byte>();

    public static bool TryParse(ReadOnlySpan<byte> payload, out UlgMessage message)
    {
        message = null!;
        if (payload.Length < 4)
        {
            return false;
        }

        message = new UlgMessage
        {
            Id = BinaryPrimitives.ReadUInt16LittleEndian(payload),
            Flag = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(2, 2)),
            Body = payload.Slice(4).ToArray()
        };
        return true;
    }

    public byte[] ToPayload()
    {
        var data = new byte[4 + Body.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0, 2), Id);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2, 2), Flag);
        Body.CopyTo(data.AsSpan(4));
        return data;
    }
}

public static class UlgIds
{
    public const ushort BootInfoReply = 3;
    public const ushort KeepaliveReply = 4;
    public const ushort EntryCardReply = 5;
    public const ushort EntryPrepareReply = 6;
    public const ushort Keepalive = 8;
    public const ushort BootInfoRequest = 10;
    public const ushort EntryCard = 11;
    public const ushort EntryPrepare = 12;
    public const ushort DecideTeam = 13;
    public const ushort EntryMatching = 14;
    public const ushort NoticeBlackList = 15;
    public const ushort Empty = 16;
    public const ushort RequestLmSchedule = 17;
    public const ushort ReportSoftwareVersion = 22;
    public const ushort NoticeTestModeData = 20;
    public const ushort NoticeTournamentState = 31;
}

/// <summary>
/// Channel-1 c4 payloads are <c>[u32 size (= payload length)][u16 id][u16 flag][body]</c>.
/// </summary>
public static class UlgEnvelope
{
    public static bool TryUnwrap(ReadOnlySpan<byte> payload, out UlgMessage message)
    {
        message = null!;
        if (payload.Length >= 8 && BinaryPrimitives.ReadUInt32LittleEndian(payload) == (uint)payload.Length)
        {
            return UlgMessage.TryParse(payload.Slice(4), out message);
        }

        return false;
    }

    public static byte[] Wrap(UlgMessage message)
    {
        var inner = message.ToPayload();
        var data = new byte[4 + inner.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(data, (uint)data.Length);
        inner.CopyTo(data, 4);
        return data;
    }
}
