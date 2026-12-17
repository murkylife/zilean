using Microsoft.Extensions.Caching.Memory;
using StackExchange.Redis;

namespace Zilean.ApiService.Features.Torznab;

internal static class TorBoxRegistration
{
    public static IServiceCollection AddTorBox(this IServiceCollection services, TorBoxConfiguration options)
    {
        services.AddSingleton(options);
        services.AddSingleton<TorBoxCache>();
        services.AddHttpClient<TorBoxFilter>(client =>
        {
            client.BaseAddress = new Uri("https://api.torbox.app/v1/api/torrents/");
            client.Timeout = TimeSpan.FromSeconds(10);
            if (options.CachedOnly)
            {
                client.DefaultRequestHeaders.Authorization = new("Bearer", options.ApiKey);
            }
        });
        return services;
    }
}

/// <summary>Per-hash availability shared across searches, with separate positive and negative TTLs.</summary>
public sealed class TorBoxCache : IDisposable
{
    private readonly TorBoxConfiguration _options;
    private readonly ILogger<TorBoxCache> _logger;
    private readonly MemoryCache? _memory;
    private readonly ConnectionMultiplexer? _redis;

    /// <summary>Use one shared Redis connection or a bounded in-process cache.</summary>
    public TorBoxCache(TorBoxConfiguration options, ILogger<TorBoxCache> logger)
    {
        _options = options;
        _logger = logger;
        if (!options.CachedOnly)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(options.RedisConnectionString))
        {
            _memory = new MemoryCache(new MemoryCacheOptions { SizeLimit = 100_000 });
            return;
        }

        var config = ConfigurationOptions.Parse(options.RedisConnectionString);
        config.AbortOnConnectFail = false;
        config.BacklogPolicy = BacklogPolicy.FailFast;
        _redis = ConnectionMultiplexer.Connect(config);
    }

    private static RedisKey Key(string hash) => $"zilean:torbox:{hash}";

    internal async Task<Dictionary<string, bool>> ReadAsync(string[] hashes, CancellationToken ct)
    {
        var hits = new Dictionary<string, bool>();
        if (_memory != null)
        {
            foreach (var hash in hashes)
            {
                if (_memory.TryGetValue(hash, out bool cached))
                {
                    hits[hash] = cached;
                }
            }
        }
        else if (_redis is { IsConnected: true } && hashes.Length > 0)
        {
            try
            {
                var values = await _redis.GetDatabase().StringGetAsync([.. hashes.Select(Key)]).WaitAsync(ct);
                for (var i = 0; i < values.Length; i++)
                {
                    if (values[i] == "1" || values[i] == "0")
                    {
                        hits[hashes[i]] = values[i] == "1";
                    }
                }
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
                _logger.LogWarning("TorBox Redis lookup failed; checking TorBox directly");
            }
        }
        return hits;
    }

    internal async Task WriteAsync(string[] hashes, Dictionary<string, bool> results, CancellationToken ct)
    {
        TimeSpan Ttl(bool cached)
        {
            return TimeSpan.FromMinutes(cached ? _options.PositiveCacheTtlMinutes : _options.NegativeCacheTtlMinutes);
        }

        if (_memory != null)
        {
            foreach (var hash in hashes)
            {
                _memory.Set(hash, results[hash], new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(Ttl(results[hash])));
            }
        }
        else if (_redis is { IsConnected: true })
        {
            try
            {
                var db = _redis.GetDatabase();
                await Task.WhenAll(hashes.Select(hash => db.StringSetAsync(Key(hash), results[hash] ? "1" : "0", Ttl(results[hash])))).WaitAsync(ct);
            }
            catch (Exception ex) when (ex is RedisException or TimeoutException)
            {
                _logger.LogWarning("TorBox Redis write failed; returning verified results without caching");
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _memory?.Dispose();
        _redis?.Dispose();
    }
}
