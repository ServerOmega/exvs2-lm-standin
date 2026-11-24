using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Exvs2LmStandin.Relay;
using Exvs2LmStandin.Replays;
using Xunit;

namespace Exvs2LmStandin.Tests;

/// <summary>[2026-11-24] What a real cab sends: the replay nested under m_FileData in a send record (seen live: the bare
/// ".data.m_BattleInfo" check refused every replay with "no battle info").</summary>
public class ReplaySendRecordTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "standin-sendrec-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }
    private string Game => Path.Combine(_dir, "game");
    private string Store => Path.Combine(Game, "29", "replay_store");

    /// <summary>The cab's record: the replay's ".data.X" keys become ".data.m_FileData.X", plus the record fields.</summary>
    public static byte[] Record(byte[] replayJson, int category = 0, int dataType = 1)
    {
        using var doc = JsonDocument.Parse(replayJson);
        var st = new Dictionary<string, JsonElement>();
        foreach (var p in doc.RootElement.GetProperty("storage").EnumerateObject())
            st[".data.m_FileData." + p.Name[".data.".Length..]] = p.Value.Clone();
        var extra = new Dictionary<string, object>
        {
            [".data.m_DataType"] = new { type = 1, value = dataType },
            [".data.m_Category"] = new { type = 1, value = category },
            [".data.m_IsNeedUpload"] = new { type = 1, value = 1 },
            [".data.m_IsForceUpload"] = new { type = 1, value = 0 },
        };
        var all = new Dictionary<string, object>();
        foreach (var (k, v) in extra) all[k] = v;
        foreach (var (k, v) in st) all[k] = v;
        return JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["format_version"] = 1, ["storage"] = all }, new JsonSerializerOptions { WriteIndented = true });
    }

    private static Dictionary<string, JsonElement> Storage(byte[] file)
    {
        using var doc = JsonDocument.Parse(Svd1.Json(Svd1.Unwrap(file)));
        return doc.RootElement.GetProperty("storage").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
    }

    [Fact]
    public void SendRecord_IsUnwrapped_AndSavedRootedAtData_LikeTheOfficialLm()
    {
        var replay = CabReplay.Json(1795546311, "PLAYER-A", pad: 40);
        var w = new ReplayStoreWriter(Game) { BackupDir = Path.Combine(_dir, "bk") };
        var r = w.Save(Svd1.Body(Record(replay, category: 0)));
        Assert.True(r.Saved && r.ListUpdated, r.Message);
        Assert.Equal("20261124_185151_00000000.bin", r.File);                 // save time from the nested replay
        Assert.Contains("send record: DataType 1, Category 0", r.Message);

        var saved = Storage(File.ReadAllBytes(Path.Combine(Store, r.File!)));
        using var bare = JsonDocument.Parse(replay);
        var want = bare.RootElement.GetProperty("storage").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetRawText());
        Assert.Equal(want.Keys.OrderBy(k => k, StringComparer.Ordinal), saved.Keys.OrderBy(k => k, StringComparer.Ordinal)); // same keys as a bare replay
        Assert.All(want, kv => Assert.Equal(kv.Value, saved[kv.Key].GetRawText()));
        Assert.DoesNotContain(saved.Keys, k => k.Contains("m_FileData") || k.Contains("m_DataType") || k.Contains("m_Category"));

        Assert.Equal(new[] { r.File }, ReplayStoreWriter.ListedFiles(Game));
        using var list = JsonDocument.Parse(Svd1.Json(Svd1.Unwrap(File.ReadAllBytes(Path.Combine(Store, ReplayStoreWriter.ListFile)))));
        var ls = list.RootElement.GetProperty("storage");
        Assert.Equal(25, ls.GetProperty(".list.m_FileList.[0].m_BattleInfo.m_StageNetowrkId").GetProperty("value").GetInt32());
        Assert.Equal(13, ls.GetProperty(".list.m_FileList.[0].m_GameVersion.m_Major").GetProperty("value").GetInt32());
        Assert.False(ls.TryGetProperty(".list.m_FileList.[0].m_FileData.m_BattleInfo.m_StageNetowrkId", out _));
    }

    [Fact]
    public void BareReplay_IsStillSavedByteForByte()
    {
        var body = Svd1.Body(CabReplay.Json());
        var r = new ReplayStoreWriter(Game).Save(body);
        Assert.True(r.Saved, r.Message);
        Assert.Equal(Svd1.Wrap(body), File.ReadAllBytes(Path.Combine(Store, r.File!)));
        Assert.DoesNotContain("send record", r.Message);
    }

    [Fact]
    public void Unrecognised_IsRefused_WithKeyNames_AndKeptForALook_UpToTheCap()
    {
        var json = Encoding.UTF8.GetBytes("{\"format_version\":1,\"storage\":{\".data.m_Other.[3].m_X\":{\"type\":1,\"value\":7},\".data.m_Other.[4].m_X\":{\"type\":1,\"value\":8}}}");
        var rej = Path.Combine(_dir, "rejected");
        var w = new ReplayStoreWriter(Game) { RejectDir = rej, RejectsKept = 2, Now = () => DateTimeOffset.FromUnixTimeMilliseconds(1795546311000 + Random.Shared.Next(1, 1_000_000)) };
        var ex = Assert.Throws<Svd1Exception>(() => w.Save(Svd1.Body(json)));
        Assert.Contains("no battle info", ex.Message);
        Assert.Contains(".data.m_Other.[]", ex.Message);                   // names only, indices folded
        Assert.DoesNotContain("7", ex.Message.Split("keys:")[1].Split(')')[0]); // no values
        Assert.Contains("kept a copy as replay-", ex.Message);
        Assert.Throws<Svd1Exception>(() => w.Save(Svd1.Body(json)));
        Assert.Throws<Svd1Exception>(() => w.Save(Svd1.Body(json)));
        Assert.Equal(2, Directory.GetFiles(rej, "replay-*.svdbody").Length);  // capped; nothing deleted
        Assert.Equal(Svd1.Body(json), File.ReadAllBytes(Directory.GetFiles(rej).First()));
        Assert.False(Directory.Exists(Store));
    }

    [Fact]
    public async Task Relay_SavesWhatARealCabSends()
    {
        var log = new List<string>();
        await using var relay = new RelayNode(new RelayOptions
        {
            LanIp = IPAddress.Parse("127.0.0.2"), HubHost = "", RelayId = "sendrec-test", SessionPort = 0, Discovery = false,
            ReplayFolder = Game, ReplayBackupDir = Path.Combine(_dir, "bk"), ReplayRejectDir = Path.Combine(_dir, "rejected"),
            Info = s => { lock (log) log.Add(s); }, Warn = s => { lock (log) log.Add(s); }, Debug = _ => { },
        });
        relay.Start();
        await using var cab = new RelayEndToEndTests.SimCab(new IPEndPoint(IPAddress.Parse("127.0.0.2"), relay.SessionPort));
        await cab.ConnectAsync();
        var body = Svd1.Body(Record(CabReplay.Json(pad: 200)));
        await cab.SendAsync(2, CabReplay.Check(3, body));
        await cab.WaitFor(2);
        var ups = CabReplay.Updates(3, body);
        foreach (var u in ups) await cab.SendAsync(2, u);
        await cab.WaitFor(2 + ups.Count);
        var sw = Stopwatch.StartNew();
        while (relay.ReplaysSaved == 0 && sw.ElapsedMilliseconds < 5000) await Task.Delay(10);
        Assert.Equal(1, relay.ReplaysSaved);
        Assert.Equal(new[] { "20261124_185151_00000000.bin" }, ReplayStoreWriter.ListedFiles(Game));
        lock (log) Assert.DoesNotContain(log, l => l.Contains("not saved"));
        Assert.False(Directory.Exists(Path.Combine(_dir, "rejected")));
    }
}
