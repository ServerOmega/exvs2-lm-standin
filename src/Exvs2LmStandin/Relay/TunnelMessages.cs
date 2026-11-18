using System.Buffers.Binary;
using System.Net;

namespace Exvs2LmStandin.Relay;

public enum TunnelType : byte
{
    RelayInfo = 1, // relay -> hub: LAN IP the cabs see as the LM, seats
    CabUp = 2,     // relay -> hub: a cab's link is up (key, cab IP, cab session port)
    CabDown = 3,   // relay -> hub: link gone or reset
    App = 4,       // both: one reliable LM message for a cab (kind + payload)
    Ping = 5,      // both: keepalive / RTT probe (u64 sender time, ms)
    Pong = 6,
    List = 7,        // relay -> hub: which LMs can I join? (no body)
    ListReply = 8,   // hub -> relay: JSON array of LmListing
    Join = 9,        // relay -> hub: JSON JoinRequest (lm id, optional join code)
    JoinResult = 10, // hub -> relay: JSON JoinResult
    CabRefused = 11, // hub -> relay: this cab gets no seat on the LM (UTF-8 reason); answer it locally
    Resync = 12,     // relay -> hub: a cab's last boot/state/card message again (App layout) after a reconnect; hub updates state, sends nothing
    SeatControl = 13,       // control client -> hub: JSON SeatControlRequest (control token only)
    SeatControlResult = 14, // hub -> control client: JSON SeatControlResult
    SeatCommand = 15,       // hub -> relay: JSON SeatCommand (only to relays that joined with caps "seat1")
    SeatReport = 16,        // relay -> hub: JSON SeatReport (only after a JoinResult with seatControl)
}

/// <summary>One message inside the encrypted tunnel. Encoding: type u8, key u16, then per type.</summary>
public sealed record TunnelMessage(TunnelType Type, ushort Key = 0, IPAddress? Address = null, ushort Port = 0, byte Kind = 0, byte[]? Payload = null, long Time = 0)
{
    public const int MaxPayload = 256 * 1024;

    public static TunnelMessage RelayInfo(IPAddress lanIp, ushort seats) => new(TunnelType.RelayInfo, Address: lanIp, Port: seats);
    public static TunnelMessage CabUp(ushort key, IPAddress ip, ushort port) => new(TunnelType.CabUp, key, ip, port);
    public static TunnelMessage CabDown(ushort key) => new(TunnelType.CabDown, key);
    public static TunnelMessage App(ushort key, byte kind, byte[] payload) => new(TunnelType.App, key, Kind: kind, Payload: payload);
    public static TunnelMessage Ping(long t) => new(TunnelType.Ping, Time: t);
    public static TunnelMessage Pong(long t) => new(TunnelType.Pong, Time: t);
    public static TunnelMessage Data(TunnelType type, byte[] body, ushort key = 0) => new(type, key, Payload: body);

    /// <summary>Types that carry a length-prefixed body (App layout).</summary>
    public static bool HasBody(TunnelType t) => t is TunnelType.App or TunnelType.List or TunnelType.ListReply or TunnelType.Join or TunnelType.JoinResult or TunnelType.CabRefused or TunnelType.Resync
        or TunnelType.SeatControl or TunnelType.SeatControlResult or TunnelType.SeatCommand or TunnelType.SeatReport;

    public byte[] Encode()
    {
        switch (Type)
        {
            case TunnelType.RelayInfo:
            case TunnelType.CabUp:
            {
                var b = new byte[9];
                b[0] = (byte)Type; BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(1), Key);
                (Address ?? IPAddress.Any).GetAddressBytes().CopyTo(b, 3);
                BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(7), Port);
                return b;
            }
            case TunnelType.CabDown:
            {
                var b = new byte[3];
                b[0] = (byte)Type; BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(1), Key);
                return b;
            }
            case var t when HasBody(t):
            {
                var p = Payload ?? Array.Empty<byte>();
                var b = new byte[8 + p.Length];
                b[0] = (byte)Type; BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(1), Key);
                b[3] = Kind;
                BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), p.Length);
                p.CopyTo(b, 8);
                return b;
            }
            default:
            {
                var b = new byte[11];
                b[0] = (byte)Type; BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(1), Key);
                BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(3), Time);
                return b;
            }
        }
    }

    public static bool TryDecode(ReadOnlySpan<byte> b, out TunnelMessage m)
    {
        m = null!;
        if (b.Length < 3) return false;
        var type = (TunnelType)b[0];
        var key = BinaryPrimitives.ReadUInt16LittleEndian(b.Slice(1));
        switch (type)
        {
            case TunnelType.RelayInfo:
            case TunnelType.CabUp:
                if (b.Length != 9) return false;
                m = new TunnelMessage(type, key, new IPAddress(b.Slice(3, 4)), BinaryPrimitives.ReadUInt16LittleEndian(b.Slice(7)));
                return true;
            case TunnelType.CabDown:
                if (b.Length != 3) return false;
                m = new TunnelMessage(type, key);
                return true;
            case var t when HasBody(t):
            {
                if (b.Length < 8) return false;
                var len = BinaryPrimitives.ReadInt32LittleEndian(b.Slice(4));
                if (len < 0 || len > MaxPayload || b.Length != 8 + len) return false;
                m = new TunnelMessage(type, key, Kind: b[3], Payload: b.Slice(8).ToArray());
                return true;
            }
            case TunnelType.Ping:
            case TunnelType.Pong:
                if (b.Length != 11) return false;
                m = new TunnelMessage(type, key, Time: BinaryPrimitives.ReadInt64LittleEndian(b.Slice(3)));
                return true;
            default:
                return false;
        }
    }
}
