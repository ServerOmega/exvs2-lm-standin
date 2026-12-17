using System.Buffers.Binary;
using System.Net;

namespace Exvs2LmStandin.Lm;

/// <summary>
/// [2026-12-07, EXPERIMENTAL] Where the LM tells a cab another terminal can be reached. Two LM messages carry another
/// cab's address (IPv4 in network order, then its session port as a little-endian u32):
/// <list type="bullet">
/// <item>ULG 3 (LGAddTarget, 240 B): address at +36, port at +52;</item>
/// <item>the live 9r terminal table (3688 B): in each listed 204 B record (slots from +16, slot count at +3280),
/// address at +12, port at +28.</item>
/// </list>
/// On a real LAN that is the cab's own LAN address. Cabs in two homes on one shared hub LM can't reach each other's LAN
/// addresses, so a hub can show each cab the other home's cabs at an address it can reach instead. <paramref name="map"/>
/// decides: null keeps the address. Nothing else in the message changes, and the same array comes back when nothing
/// changed.
/// </summary>
public static class PeerAddressRewrite
{
    public const int Info3Ip = 36, Info3Port = 52;
    public const int RecordIp = 12, RecordPort = LmLocalGroup.OffPort;

    public static byte[] Apply(byte kind, byte[] payload, Func<IPAddress, ushort, IPEndPoint?> map)
    {
        if (kind != 2 || payload.Length < 8) return payload;
        var id = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(4));
        var flag = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(6));
        byte[]? r = null;
        if (id == 3 && flag == 0 && payload.Length >= Info3Port + 4)
            Swap(ref r, payload, Info3Ip, Info3Port, map);
        else if (id == 9 && flag == 1 && payload.Length == LmBootResponder.TerminalTableSize)
        {
            var count = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(LmBootResponder.Table9Count)), (uint)LmBootResponder.Table9Slots);
            for (var k = 0; k < count; k++)
            {
                var slot = LmBootResponder.Table9Slot0 + k * LmBootResponder.Table9SlotSize;
                if (BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(slot)) == 0) continue; // no terminal id: unused
                Swap(ref r, payload, slot + RecordIp, slot + RecordPort, map);
            }
        }
        return r ?? payload;
    }

    private static void Swap(ref byte[]? r, byte[] src, int ipOff, int portOff, Func<IPAddress, ushort, IPEndPoint?> map)
    {
        var ip = new IPAddress(src.AsSpan(ipOff, 4));
        var port = BinaryPrimitives.ReadUInt32LittleEndian(src.AsSpan(portOff));
        if (port is 0 or > ushort.MaxValue || ip.Equals(IPAddress.Any)) return;
        if (map(ip, (ushort)port) is not { } to || to.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return;
        if (to.Address.Equals(ip) && to.Port == port) return;
        r ??= (byte[])src.Clone();
        to.Address.GetAddressBytes().CopyTo(r, ipOff);
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(portOff), (uint)to.Port);
    }

    /// <summary>An address another home can send to: a public IPv4 address (an IPv4-mapped IPv6 one too). Null for
    /// private, loopback, link-local, carrier-grade NAT (100.64/10), unspecified, multicast and IPv6 addresses,
    /// e.g. a relay that reaches the hub through a tunnel.</summary>
    public static IPAddress? PublicIPv4(IPAddress? a)
    {
        if (a is null) return null;
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (a.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return null;
        var b = a.GetAddressBytes();
        if (b[0] is 0 or 10 or 127 || b[0] >= 224) return null;
        if (b[0] == 169 && b[1] == 254) return null;
        if (b[0] == 172 && b[1] is >= 16 and <= 31) return null;
        if (b[0] == 192 && b[1] == 168) return null;
        if (b[0] == 100 && b[1] is >= 64 and <= 127) return null;
        return a;
    }
}
