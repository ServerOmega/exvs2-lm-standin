namespace Exvs2LmStandin.Replays;

/// <summary>
/// Builds a game folder whose 29/replay_store holds only one replay, with a valid replay_list.json
/// (same format the official LM writes). Used by watch-only mode so a cab that reads a list, or
/// that pulls the offered file, sees just the chosen match.
/// </summary>
public static class WatchStore
{
    public sealed record Prepared(string GameFolder, string FileName, byte[] Body, ulong Crc, int Size, string Message);

    /// <summary>The svd1 body of a saved replay file, or the body itself if the path is already a body.</summary>
    public static byte[] LoadBody(string path)
    {
        var bytes = File.ReadAllBytes(path);
        try { return Svd1.Unwrap(bytes); }
        catch (Svd1Exception)
        {
            try { _ = Svd1.Json(bytes); return bytes; }
            catch (Svd1Exception ex) { throw new Svd1Exception($"not a replay file: {ex.Message}"); }
        }
    }

    /// <summary>Writes one replay into an empty (or new) game folder and returns the stored body (CRC/size
    /// of that body). Existing files in the folder's replay_store are left in place and the new entry is
    /// added at the front of the list; pass a fresh folder to offer only this replay.</summary>
    public static Prepared Prepare(string gameFolder, string replayPath)
    {
        var body = LoadBody(replayPath);
        Directory.CreateDirectory(gameFolder);
        var writer = new ReplayStoreWriter(gameFolder);
        var r = writer.Save(body);
        if (!r.Saved && r.File is null) throw new InvalidOperationException(r.Message);
        var stored = r.File is { } name ? Svd1.Unwrap(File.ReadAllBytes(Path.Combine(writer.StoreDir, name))) : body;
        return new Prepared(gameFolder, r.File ?? "", stored, Svd1.Crc64(stored), stored.Length, r.Message);
    }

    /// <summary>A new empty folder under <see cref="Path.GetTempPath"/> for a one-replay watch store.</summary>
    public static string NewTempFolder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-replay-watch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}
