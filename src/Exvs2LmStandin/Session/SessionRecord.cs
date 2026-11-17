namespace Exvs2LmStandin.Session;

public sealed class SessionRecord
{
    public SessionRecordKind Kind { get; init; }
    public uint Sequence { get; init; }
    public byte Channel { get; init; }
    public byte Subtype { get; init; }
    public byte[] Payload { get; init; } = Array.Empty<byte>();
    public byte[] Raw { get; init; } = Array.Empty<byte>();
}
