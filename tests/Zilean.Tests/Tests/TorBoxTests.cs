using DotNet.Testcontainers.Builders;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using Zilean.ApiService.Features.Torznab;

namespace Zilean.Tests.Tests;

public class TorBoxTests
{
    private const string Hit = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Miss = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string Success = $$$$"""{"success":true,"error":null,"data":{"{{{{Hit}}}}":{"size":123}}}""";

    private sealed class Handler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(responses[Requests.Count - 1]);
        }
    }

    private static HttpResponseMessage Response(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json) };

    private static TorrentInfo Torrent(string hash) => new() { InfoHash = hash };

    private static TorBoxFilter Filter(Handler handler, TorBoxCache cache, TorBoxConfiguration options) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") }, options, cache, NullLogger<TorBoxFilter>.Instance);

    [Fact]
    public void EnabledRequiresKeyAndPositiveTtls()
    {
        var config = new ZileanConfiguration();
        config.TorBox.CachedOnly = true;
        config.TorBox.NegativeCacheTtlMinutes = 0;
        config.Validate().Where(e => e.StartsWith("TorBox")).Should().HaveCount(2);
        config.TorBox.CachedOnly = false;
        config.Validate().Should().NotContain(e => e.StartsWith("TorBox"));
    }

    [Fact]
    public async Task DisabledByDefaultSkipsProvider()
    {
        var options = new TorBoxConfiguration();
        using var cache = new TorBoxCache(options, NullLogger<TorBoxCache>.Instance);
        var torrents = new[] { Torrent(Miss) };
        (await Filter(new Handler(), cache, options).FilterAsync(torrents, 0, 1, default)).Should().BeSameAs(torrents);
    }

    [Fact]
    public async Task BatchesDistinctHashesCachesBothAnswersAndPagesAfterFiltering()
    {
        var options = new TorBoxConfiguration { CachedOnly = true };
        using var cache = new TorBoxCache(options, NullLogger<TorBoxCache>.Instance);
        var handler = new Handler(Response(Success));
        var filter = Filter(handler, cache, options);
        TorrentInfo[] torrents = [Torrent(Miss), Torrent(Hit.ToUpperInvariant()), Torrent(Hit)];
        (await filter.FilterAsync(torrents, 1, 1, default)).Should().Equal(torrents[2]);
        (await filter.FilterAsync(torrents, 0, 1, default)).Should().Equal(torrents[1]);
        handler.Requests.Should().ContainSingle().Which.Query.Should().EndWith($"hash={Miss},{Hit}");
    }

    [Fact]
    public async Task ContinuesPastUncachedBatchAndStopsWhenPageIsFull()
    {
        var options = new TorBoxConfiguration { CachedOnly = true };
        using var cache = new TorBoxCache(options, NullLogger<TorBoxCache>.Instance);
        var handler = new Handler(Response("{\"success\":true,\"data\":{}}"), Response(Success));
        var torrents = Enumerable.Range(0, 201).Select(i => Torrent(i.ToString("x40"))).ToArray();
        torrents[100] = Torrent(Hit);
        (await Filter(handler, cache, options).FilterAsync(torrents, 0, 1, default)).Should().Equal(torrents[100]);
        handler.Requests.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(429, "{}")]
    [InlineData(500, "{}")]
    [InlineData(200, "not json")]
    [InlineData(200, "{\"success\":false,\"data\":{}}")]
    [InlineData(200, "{\"success\":true,\"data\":null}")]
    public async Task FailuresKeepKnownHitsAndNeverCacheUnknowns(int status, string json)
    {
        var options = new TorBoxConfiguration { CachedOnly = true };
        using var cache = new TorBoxCache(options, NullLogger<TorBoxCache>.Instance);
        var handler = new Handler(Response(Success), Response(json, (HttpStatusCode)status), Response("{\"success\":true,\"data\":{}}"));
        var filter = Filter(handler, cache, options);
        var hit = Torrent(Hit);
        await filter.FilterAsync([hit], 0, 10, default);
        for (var i = 0; i < 3; i++)
        {
            (await filter.FilterAsync([hit, Torrent(Miss)], 0, 10, default)).Should().Equal(hit);
        }
        handler.Requests.Should().HaveCount(3);
    }

    [Fact]
    public async Task RedisSharesBothAnswersWithIndependentExpirations()
    {
        await using var redis = new ContainerBuilder().WithImage("redis:7-alpine").WithPortBinding(6379, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilPortIsAvailable(6379)).Build();
        await redis.StartAsync();
        var options = new TorBoxConfiguration { CachedOnly = true, RedisConnectionString = $"{redis.Hostname}:{redis.GetMappedPublicPort(6379)}" };
        using var writer = new TorBoxCache(options, NullLogger<TorBoxCache>.Instance);
        using var reader = new TorBoxCache(options, NullLogger<TorBoxCache>.Instance);
        var handler = new Handler(Response(Success));
        TorrentInfo[] torrents = [Torrent(Hit), Torrent(Miss)];
        await Filter(handler, writer, options).FilterAsync(torrents, 0, 10, default);
        (await Filter(handler, reader, options).FilterAsync(torrents, 0, 10, default)).Should().Equal(torrents[0]);
        handler.Requests.Should().ContainSingle();
        using var connection = await ConnectionMultiplexer.ConnectAsync(options.RedisConnectionString);
        var db = connection.GetDatabase();
        (await db.KeyTimeToLiveAsync($"zilean:torbox:{Hit}")).Should().BeCloseTo(TimeSpan.FromHours(6), TimeSpan.FromSeconds(10));
        (await db.KeyTimeToLiveAsync($"zilean:torbox:{Miss}")).Should().BeCloseTo(TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(10));
    }
}
