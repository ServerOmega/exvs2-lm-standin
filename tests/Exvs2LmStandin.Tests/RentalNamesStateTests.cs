using System.Buffers.Binary;
using System.Net;
using Exvs2LmStandin.Lm;
using Xunit;

namespace Exvs2LmStandin.Tests;

/// <summary>
/// EXV-22: the cab state (ULG 8) answers, checked against the official LM recorded through the pass-through on
/// 2026-11-24 (4 cabs, time rental, names kept on match 2). Shapes only; the cab id is a fake one.
/// </summary>
public class RentalNamesStateTests
{
    const uint CabId = 0x99026441; // masked
    readonly LmBootResponder R = new(IPAddress.Parse("192.168.1.245"));

    public RentalNamesStateTests() => LmParity.Register(R, CabId, 0);

    static byte[] State(byte state, byte b32 = 0, uint sub36 = 0)
    {
        var p = new byte[56];
        BinaryPrimitives.WriteUInt32LittleEndian(p, 56);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(16), 0x006D5A80);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(24), CabId);
        p[28] = state;
        p[32] = b32;
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(36), sub36);
        return p;
    }

    static uint U(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o));

    (byte[] Spread, IReadOnlyList<LmOutbound> All) Answer(byte[] req)
    {
        var all = R.OnUlg(req);
        var spread = all.First(o => !o.ToOthers && BinaryPrimitives.ReadUInt16LittleEndian(o.Payload.AsSpan(4)) == 4).Payload;
        return (spread, all);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void In_match_state_8_spreads_6_with_zero_and_the_process_word(byte b32)
    {
        var (s, all) = Answer(State(8, b32));
        Assert.Equal(6, s[28]);
        Assert.Equal(b32, s[32]);
        Assert.Equal(0u, U(s, 36));                                                            // 12-02 capture: 0, not the LM id
        Assert.Equal(LmBootResponder.ProcessWord, U(s, 40));                                   // 12-02 capture: a nonzero per-process word
        Assert.Equal(CabId, U(s, 24));
        Assert.Contains(all, o => o.ToOthers && o.Payload.SequenceEqual(s));                    // every other cab gets it too
        Assert.Contains(all, o => BinaryPrimitives.ReadUInt16LittleEndian(o.Payload.AsSpan(4)) == 31); // and the ack
    }

    [Fact]
    public void After_results_state_5_spreads_10_with_cleared_fields()
    {
        var (s, all) = Answer(State(5));
        Assert.Equal(10, s[28]);
        Assert.Equal(0u, U(s, 32));
        Assert.Equal(0u, U(s, 36));
        Assert.Equal(0u, U(s, 40));
        Assert.Contains(all, o => o.ToOthers && o.Payload.SequenceEqual(s));
    }

    [Theory]
    [InlineData(2u, 0u)]   // 11/27 06:41:42 PT: (0, 2, 0) -> 10 (0, 2, 0)
    [InlineData(1u, 0u)]   // 11/25 23:00 PT:    (0, 1, 0) -> 10 (0, 1, 0)
    [InlineData(2u, 1u)]   // 11/24 22:2x PT:    (0, 2, 1) -> 10 (0, 2, 1)
    public void State_5_carries_its_three_values_as_the_official_lm(uint a1, uint a2)
    {
        // [2026-11-29, EXV-43] The official LM copies a0, a1, a2 as they came (the built-in LM used to send +40 = 1
        // whenever a1 was set).
        var req = State(5, sub36: a1);
        BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(40), a2);
        var (s, _) = Answer(req);
        Assert.Equal(10, s[28]);
        Assert.Equal(0u, U(s, 32));
        Assert.Equal(a1, U(s, 36));
        Assert.Equal(a2, U(s, 40));
    }

    [Fact]
    public void Unchanged_answers_still_match_the_official_lm()
    {
        var two = Answer(State(2, b32: 1)).Spread;
        Assert.Equal(2, two[28]); Assert.Equal(1, two[32]);
        var six = Answer(State(6)).Spread;
        Assert.Equal(11, six[28]); Assert.Equal(0u, U(six, 32)); Assert.Equal(R.LmId, U(six, 36));
        Assert.Equal(3, Answer(State(11)).Spread[28]);                 // exit: the cab leaves the LM's list
        LmParity.Register(R, CabId, 0);
        var ten = R.OnUlg(State(10));                                   // match start: ack only
        Assert.Equal(31, BinaryPrimitives.ReadUInt16LittleEndian(Assert.Single(ten).Payload.AsSpan(4)));
    }

    [Fact]
    public void Time_rental_match_to_match_sequence_spreads_like_the_official_lm()
    {
        // Official run 22:20-22:24: 2, 2(b32 1), 10, 8, 8(b32 1), 5, 8 -> spreads 2, 2, (none), 6, 6, 10, 6.
        var seq = new (byte St, byte B32)[] { (2, 0), (2, 1), (10, 255), (8, 0), (8, 1), (5, 0), (8, 0) };
        var got = seq.Select(x => R.OnUlg(State(x.St, x.B32))
                .Where(o => !o.ToOthers && BinaryPrimitives.ReadUInt16LittleEndian(o.Payload.AsSpan(4)) == 4)
                .Select(o => (int)o.Payload[28]).DefaultIfEmpty(-1).First()).ToArray();
        Assert.Equal(new[] { 2, 2, -1, 6, 6, 10, 6 }, got);
    }
}
