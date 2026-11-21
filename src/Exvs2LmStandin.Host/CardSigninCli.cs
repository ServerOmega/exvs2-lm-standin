using System.Collections.Concurrent;
using System.Security.Cryptography;
using Exvs2LmStandin.Relay;

/// <summary>[2026-11-20] Hub options for card sign-in: --card-signin FILE and --hub-key-file FILE.</summary>
static class CardSigninCli
{
    /// <summary>Null when --card-signin isn't given. Url issuers are fetched now and every 10 minutes.</summary>
    public static CardSigninOptions? FromArgs(string? file, string? hubKeyFile, Action<string> info, Action<string> warn, CancellationToken stop)
    {
        if (file is null) return null;
        var cfg = CardIssuersFile.Parse(File.ReadAllText(file));
        var keys = new ConcurrentDictionary<string, ECDsa>(cfg.StaticKeys(), StringComparer.Ordinal);
        var urls = cfg.Issuers.Where(e => e.PublicKey is null && !string.IsNullOrWhiteSpace(e.Url)).Select(e => (e.Iss, Url: e.Url!.Trim())).ToList();
        foreach (var (_, u) in urls)
        {
            if (!Uri.TryCreate(u, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) throw new ArgumentException($"--card-signin: '{u}' is not an http(s) URL");
            if (uri.Scheme == "http" && !uri.IsLoopback) warn($"card sign-in: issuer URL {uri.Host} is plain http; put that matchmaker's publicKey in the file instead (a man in the middle could swap the key)");
        }
        if (keys.IsEmpty && urls.Count == 0) throw new ArgumentException("--card-signin: the file lists no issuers (matchmakers whose passes this hub accepts)");
        var hubKey = CardSignin.LoadOrCreateKey(hubKeyFile ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file))!, "hub-identity.key"));
        if (urls.Count > 0)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            FetchAll(http, urls, keys, info, warn).GetAwaiter().GetResult();
            _ = Task.Run(async () =>
            {
                using var h = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                while (!stop.IsCancellationRequested)
                {
                    try { await Task.Delay(TimeSpan.FromMinutes(10), stop); } catch (OperationCanceledException) { return; }
                    await FetchAll(h, urls, keys, info, warn);
                }
            });
        }
        var opts = new CardSigninOptions
        {
            HubKey = hubKey,
            IssuerKey = iss => keys.TryGetValue(iss, out var k) ? k : null,
            MaxCabsPerCard = Math.Clamp(cfg.MaxCabsPerCard ?? 2, 1, 16),
            MaxCardsPerIp = Math.Clamp(cfg.MaxCardsPerIp ?? 4, 1, 256),
            MaxCardRelays = Math.Clamp(cfg.MaxCardRelays ?? 32, 1, 4096),
            HandshakesPerIpPerMinute = Math.Clamp(cfg.HandshakesPerIpPerMinute ?? 12, 1, 600),
            BannedCards = cfg.BannedCards.Where(CardSignin.IsPassId).ToHashSet(StringComparer.Ordinal),
        };
        info($"  card sign-in: on; trusted matchmakers: {string.Join(", ", keys.Keys.Concat(urls.Where(u => u.Iss is not null && !keys.ContainsKey(u.Iss)).Select(u => u.Iss + " (not fetched yet)")))}; " +
             $"up to {opts.MaxCabsPerCard} seat(s) per card, {opts.MaxCardsPerIp} card(s) per address, {opts.MaxCardRelays} cards in all");
        info($"  hub key fingerprint (put it in the matchmaker's Master server settings): {CardSignin.Fingerprint(CardSignin.PublicKey(hubKey))}");
        return opts;
    }

    static async Task FetchAll(HttpClient http, List<(string? Iss, string Url)> urls, ConcurrentDictionary<string, ECDsa> keys, Action<string> info, Action<string> warn)
    {
        foreach (var (iss, url) in urls)
        {
            try
            {
                var k = CardIssuersFile.ParseIssuerKey(await http.GetStringAsync(url));
                if (k is null || !CardSignin.IsIssuer(k.Iss) || k.Alg != "ES256") { warn($"card sign-in: {SafeHost(url)} gave no pass key"); continue; }
                if (iss is not null && iss != k.Iss) { warn($"card sign-in: {SafeHost(url)} says it is '{k.Iss}', the file says '{iss}'; not trusted"); continue; }
                var pub = CardSignin.ImportPublic(CardSignin.FromB64(k.PublicKey));
                if (pub is null) { warn($"card sign-in: {SafeHost(url)} gave a bad key"); continue; }
                var had = keys.TryGetValue(k.Iss, out var old);
                if (had && old!.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(pub.ExportSubjectPublicKeyInfo())) continue;
                keys[k.Iss] = pub;
                info($"card sign-in: {(had ? "new" : "got")} pass key for '{k.Iss}'");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                warn($"card sign-in: can't fetch the pass key from {SafeHost(url)} ({(ex is TaskCanceledException ? "timed out" : ex.GetType().Name)}); retrying in 10 minutes");
            }
        }
    }

    static string SafeHost(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : "the issuer URL";
}
