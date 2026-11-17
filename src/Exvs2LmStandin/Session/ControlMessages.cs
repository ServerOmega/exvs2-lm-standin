using System.Buffers.Binary;

namespace Exvs2LmStandin.Session;

/// <summary>
/// EXPERIMENTAL. Kind-0 <c>c4</c> records: session control messages that run right after the
/// link is up, before any ULG traffic. Payload: <c>[u32 size][u16 type][u16 flag][...]</c>;
/// a request has flag 0 and the answer repeats the type with flag 1.
/// Layouts copied from a p2p connection setup (2026-11-15) and an LM session (2026-11-13),
/// with pointer-looking fields (…f77f0000) left zero.
/// <code>
/// type 2 request (initiator, 48 B): +32 connParam u32, +36 channel u32, +28 sender id
/// type 2 reply   (responder, 40 B): +16 connParam, +20 channel, +24 channel
/// type 0 request (40 B):            +24 peer id, +28 connParam
/// other T reply  (32 B):            +12 connParam, +16 channel   (seen for T = 3, 13)
/// type 0 reply   (32 B):            +12 1, +16 connParam
/// </code>
/// </summary>
public static class ControlMessages
{
    public const byte Kind = 0;
    public const ushort TypeHello = 2;
    public const ushort TypeSession = 0;

    public sealed record Control(ushort Type, ushort Flag, byte[] Payload)
    {
        public uint U32(int offset) => Payload.Length >= offset + 4 ? BinaryPrimitives.ReadUInt32LittleEndian(Payload.AsSpan(offset, 4)) : 0;
    }

    public static bool TryParse(ReadOnlySpan<byte> payload, out Control control)
    {
        control = null!;
        if (payload.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(payload) != (uint)payload.Length)
        {
            return false;
        }

        control = new Control(
            BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(4, 2)),
            BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(6, 2)),
            payload.ToArray());
        return true;
    }

    private static byte[] Build(int size, ushort type, ushort flag, params (int Offset, uint Value)[] fields)
    {
        var data = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(data, (uint)size);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4, 2), type);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6, 2), flag);
        foreach (var (o, v) in fields)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(o, 4), v);
        }

        return data;
    }

    public static byte[] HelloReply(uint connParam, uint channel) =>
        Build(40, TypeHello, 1, (16, connParam), (20, channel), (24, channel));

    public static byte[] SessionRequest(uint peerId, uint connParam) =>
        Build(40, TypeSession, 0, (24, peerId), (28, connParam));

    public static byte[] SessionReply(uint connParam) =>
        Build(32, TypeSession, 1, (12, 1), (16, connParam));

    public static byte[] GenericReply(ushort type, uint connParam, uint channel) =>
        Build(32, type, 1, (12, connParam), (16, channel));

    /// <summary>Replies to a request (flag 0); null for replies or unparseable payloads.</summary>
    public static byte[]? ReplyTo(Control request, uint connParam, uint channel)
    {
        if (request.Flag != 0)
        {
            return null;
        }

        return request.Type switch
        {
            TypeHello => HelloReply(request.U32(32), request.U32(36) != 0 ? request.U32(36) : channel),
            TypeSession => SessionReply(connParam),
            _ => GenericReply(request.Type, connParam, channel)
        };
    }
}
