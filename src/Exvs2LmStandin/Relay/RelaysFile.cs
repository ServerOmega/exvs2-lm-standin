namespace Exvs2LmStandin.Relay;

/// <summary>The hub's --relays-file: one relay per line. Tokens are never logged.</summary>
public static class RelaysFile
{
    /// <summary>Lines "relayId token [lm1,lm2]"; no list (or "*") = any LM.</summary>
    public static (Dictionary<string, byte[]> Tokens, Dictionary<string, IReadOnlySet<string>> Allowed) Parse(IEnumerable<string> lines, string name)
    {
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var allowed = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length is < 2 or > 3) throw new ArgumentException($"{name}: each line needs \"relayId token [lm1,lm2]\"");
            map[parts[0]] = TunnelCrypto.TokenBytes(parts[1]);
            if (parts.Length == 3 && parts[2] != "*")
                allowed[parts[0]] = parts[2].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        }
        if (map.Count == 0) throw new ArgumentException($"{name} has no relays");
        return (map, allowed);
    }

}
