namespace Zilean.Shared.Features.Configuration;

/// <summary>Optional TorBox availability filtering for Torznab searches.</summary>
public class TorBoxConfiguration
{
    /// <summary>Restrict Torznab search results to verified TorBox hits.</summary>
    public bool CachedOnly { get; set; }
    /// <summary>Bearer token for the TorBox API.</summary>
    public string ApiKey { get; set; } = "";
    /// <summary>How long to reuse a confirmed hit.</summary>
    public int PositiveCacheTtlMinutes { get; set; } = 360;
    /// <summary>How long to reuse a confirmed miss.</summary>
    public int NegativeCacheTtlMinutes { get; set; } = 30;
    /// <summary>Optional StackExchange.Redis connection string. Defaults to process-local memory.</summary>
    public string? RedisConnectionString { get; set; }
}
