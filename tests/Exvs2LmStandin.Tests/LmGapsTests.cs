using System.Buffers.Binary;
using System.Net;
using Exvs2LmStandin.Lm;
using Xunit;

namespace Exvs2LmStandin.Tests;

/// <summary>
/// GAPS-20261124: small answers checked against the official LM recorded through the pass-through on 2026-11-24
/// (4 cabs, time rental). Shapes only; the ids and the request tails are fake.
/// </summary>
public class LmGapsTests
{
    const uint CabId = 0x99026441; // masked
    static readonly byte[] Tail = { 0x40, 0x01, 0x11, 0x22, 0xF6, 0x7F, 0, 0 };

    static byte[] Call(ushort id, int len, Action<byte[]>? fill = null)
    {
        var p = new byte[len];
        BinaryPrimitives.WriteUInt32LittleEndian(p, (uint)len);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4), id);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(24), CabId);
        fill?.Invoke(p);
        Tail.CopyTo(p, len - 8);
        return p;
    }

    static ushort Id(byte[] b) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(4));
    static ushort Flag(byte[] b) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(6));
    static uint U(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o));
    static LmBootResponder New()
    {
        var r = new LmBootResponder(IPAddress.Parse("192.168.1.245"));
        LmParity.Register(r, CabId, 0); // [2026-11-29] the official LM acts only on registered terminals
        return r;
    }

    [Theory]
    [InlineData(2)]
    [InlineData(8)]
    [InlineData(10)]
    public void State_return_31_echoes_the_request_tail(byte state)
    {
        var outs = New().OnUlg(Call(8, 56, p => p[28] = state));
        var ret = Assert.Single(outs, o => Id(o.Payload) == 31).Payload;
        Assert.Equal(32, ret.Length);
        Assert.Equal(1, Flag(ret));
        Assert.Equal(Tail, ret[24..32]);
        Assert.All(ret[8..24], b => Assert.Equal(0, b));
    }

    [Fact]
    public void Entry_prepare_6_is_spread_to_the_other_cabs_and_31_echoes_the_tail()
    {
        var req = Call(12, 160, p => System.Text.Encoding.ASCII.GetBytes("Pilot").CopyTo(p, 36));
        var outs = New().OnUlg(req);
        Assert.Equal(3, outs.Count);
        var six = outs[0];
        Assert.False(six.ToOthers);
        Assert.Equal(6, Id(six.Payload));
        Assert.Equal(req[24..152], six.Payload[24..152]);              // name and choices as the cab sent them
        Assert.Equal(Tail, outs[1].Payload[24..32]);
        Assert.Equal(31, Id(outs[1].Payload));
        Assert.True(outs[2].ToOthers);
        Assert.Equal(six.Payload, outs[2].Payload);
        Assert.NotSame(six.Payload, outs[2].Payload);
    }

    [Theory]
    [InlineData(27, 3400, 1u)]
    [InlineData(29, 1104, 0u)]
    public void Live_calls_get_a_31_return(ushort id, int len, uint plus12)
    {
        var outs = New().OnUlg(Call(id, len));
        // 12-02: with the live monitor on (default) a 27 also gets the id 28 to this cab and every other cab, before its 31
        Assert.Equal(id == 27 ? 2 : 0, outs.Count(o => Id(o.Payload) == 28));
        var ret = Assert.Single(outs, o => Id(o.Payload) == 31);
        Assert.False(ret.ToOthers);
        Assert.Equal(31, Id(ret.Payload));
        Assert.Equal(1, Flag(ret.Payload));
        Assert.Equal(plus12, U(ret.Payload, 12));
        Assert.Equal(Tail, ret.Payload[24..32]);
    }
}
