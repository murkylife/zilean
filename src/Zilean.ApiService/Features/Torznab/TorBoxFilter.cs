namespace Zilean.ApiService.Features.Torznab;

/// <summary>Only confirmed TorBox hits count towards a Torznab page.</summary>
public sealed class TorBoxFilter(HttpClient client, TorBoxConfiguration options, TorBoxCache cache, ILogger<TorBoxFilter> logger)
{
    private const int BatchSize = 100;
    internal bool Enabled => options.CachedOnly;

    /// <summary>Preserve search order and omit unverified torrents when filtering is enabled.</summary>
    public async Task<TorrentInfo[]> FilterAsync(TorrentInfo[] torrents, int offset, int limit, CancellationToken ct)
    {
        if (!Enabled)
        {
            return torrents;
        }

        var candidates = torrents.Where(t => t.InfoHash is { Length: 40 } && t.InfoHash.All(char.IsAsciiHexDigit))
            .Select(t => (Torrent: t, Hash: t.InfoHash.ToLowerInvariant())).ToArray();
        var known = await cache.ReadAsync([.. candidates.Select(t => t.Hash).Distinct()], ct);
        var page = new List<TorrentInfo>();
        var providerAvailable = true;
        foreach (var group in candidates.Chunk(BatchSize))
        {
            ct.ThrowIfCancellationRequested();
            var missing = group.Select(t => t.Hash).Distinct().Where(h => !known.ContainsKey(h)).ToArray();
            if (providerAvailable && missing.Length > 0)
            {
                var hits = await CheckAsync(missing, ct);
                if (hits == null)
                {
                    // Stop sending requests on failure, but keep serving valid local hits.
                    providerAvailable = false;
                }
                else
                {
                    foreach (var hash in missing)
                    {
                        known[hash] = hits.Contains(hash);
                    }

                    await cache.WriteAsync(missing, known, ct);
                }
            }

            foreach (var candidate in group)
            {
                if (!known.GetValueOrDefault(candidate.Hash))
                {
                    continue;
                }

                if (offset > 0)
                {
                    offset--;
                    continue;
                }
                page.Add(candidate.Torrent);
                if (page.Count == limit)
                {
                    return [.. page];
                }
            }
        }
        return [.. page];
    }

    private async Task<HashSet<string>?> CheckAsync(string[] hashes, CancellationToken ct)
    {
        try
        {
            using var response = await client.GetAsync($"checkcached?format=object&hash={string.Join(',', hashes)}", ct);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<CheckResponse>(ct);
            if (result is not { Success: true, Data: not null, Error: null })
            {
                throw new JsonException();
            }

            var hits = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (hash, item) in result.Data)
            {
                if (item?.Size is not long size || !hashes.Contains(hash, StringComparer.OrdinalIgnoreCase))
                {
                    throw new JsonException();
                }

                if (size > 0)
                {
                    hits.Add(hash);
                }
            }
            return hits;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException or IOException ||
                                   ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("TorBox check failed ({Reason}); omitting unverified results", (ex as HttpRequestException)?.StatusCode?.ToString() ?? ex.GetType().Name);
            return null;
        }
    }

    private sealed record CheckResponse(bool Success, JsonElement? Error, Dictionary<string, CachedTorrent?>? Data);
    private sealed record CachedTorrent(long? Size);
}
