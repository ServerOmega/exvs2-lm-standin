using System.Buffers.Binary;
using System.Text.Json;
using Exvs2LmStandin.Relay;
using Xunit;

namespace Exvs2LmStandin.Tests;

/// <summary>[2026-11-25 21:53 PT] The journal keeps the cab's answers to LM requests (ctl 0/1, ULG 31) with the 8-byte
/// context they echo, and the context of the LM's own requests, so a boot shows whether the cabs answered. Fake bytes.</summary>
public class LmTrafficJournalAnswersTests
{
    static byte[] Msg(int len, ushort type, ushort flag, byte[] tail)
    {
        var p = new byte[len];
        BinaryPrimitives.WriteUInt32LittleEndian(p, (uint)len);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4), type);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(6), flag);
        tail.CopyTo(p, len - 8);
        return p;
    }

    [Fact]
    public void Ctl0_answers_and_ulg31_are_written_with_their_context()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lmj-" + Guid.NewGuid().ToString("N"));
        var ctx = new byte[] { 0x40, 1, 2, 3, 0xF6, 0x7F, 0, 0 };
        using (var j = new LmTrafficJournal(dir, () => DateTimeOffset.FromUnixTimeSeconds(1_800_000_000)))
        {
            var req = Msg(40, 0, 0, ctx); BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(16), 0x0020E310);
            Assert.True(j.ToCab("port 1", 1, 0, req));
            var ans = Msg(32, 0, 1, ctx); BinaryPrimitives.WriteUInt32LittleEndian(ans.AsSpan(12), 1);
            Assert.True(j.FromCab("port 1", 1, 0, ans));
            Assert.True(j.ToCab("port 1", 1, 2, Msg(240, 3, 0, ctx)));
            Assert.True(j.FromCab("port 1", 1, 2, Msg(32, 31, 1, ctx)));
        }
        var lines = Directory.GetFiles(dir).SelectMany(File.ReadAllLines).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        Directory.Delete(dir, true);
        Assert.Equal(4, lines.Count);
        Assert.All(lines, l => Assert.Equal("400102037f6f0000".Replace("7f6f", "f67f"), l.GetProperty("ctx").GetString()));
        Assert.StartsWith("ctl 0/1 answer +12=1", lines[1].GetProperty("rpc").GetString());
        Assert.Equal(31, lines[3].GetProperty("id").GetInt32());
    }
}
