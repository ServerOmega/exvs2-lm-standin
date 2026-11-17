namespace Exvs2LmStandin.Session;

public enum SessionRecordKind
{
    /// <summary><c>c4</c> record with kind 2 (reliable message).</summary>
    Message,
    /// <summary><c>c1 01</c>: cumulative ack (channel, highest sequence received).</summary>
    Ack,
    /// <summary>Anything else (other c4 kinds, ff frames, undecodable tails).</summary>
    Other,
    /// <summary><c>c1 02</c>: connect request from the initiator (8 bytes).</summary>
    Connect,
    /// <summary><c>c1 03</c>: connect accept from the responder (36 bytes).</summary>
    Accept,
    /// <summary><c>c1 05</c>: 24-byte ping (byte +16 != 0) or pong (byte +16 == 0).</summary>
    Ping
}
