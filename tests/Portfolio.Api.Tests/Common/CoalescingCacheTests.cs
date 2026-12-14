using Microsoft.Extensions.Logging.Abstractions;
using Portfolio.Api.Common;

namespace Portfolio.Api.Tests.Common;

public sealed class CoalescingCacheTests : IDisposable
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan StaleFor = TimeSpan.FromHours(1);

    private readonly ManualTime _time = new();
    private readonly CoalescingCache _cache;

    public CoalescingCacheTests() => _cache = new CoalescingCache(_time, NullLogger<CoalescingCache>.Instance);

    public void Dispose() => _cache.Dispose();

    [Fact]
    public async Task Concurrent_misses_share_a_single_load()
    {
        var loads = 0;
        var release = new TaskCompletionSource<string>();

        var callers = Enumerable.Range(0, 10)
            .Select(_ => _cache.GetOrLoadAsync("key", Ttl, _ =>
            {
                Interlocked.Increment(ref loads);
                return release.Task;
            }, CancellationToken.None))
            .ToList();
        release.SetResult("value");

        Assert.All(await Task.WhenAll(callers), v => Assert.Equal("value", v));
        Assert.Equal(1, loads);
    }

    [Fact]
    public async Task Loaded_value_is_served_from_cache_until_it_expires()
    {
        var loads = 0;
        Task<int> Load(CancellationToken _) => Task.FromResult(++loads);

        await Get(Load);
        var cached = await Get(Load);
        _time.Advance(Ttl);
        var reloaded = await Get(Load);

        Assert.Equal(1, cached);
        Assert.Equal(2, reloaded);
    }

    [Fact]
    public async Task Failed_load_is_not_cached()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Get<int>(_ => throw new InvalidOperationException()));

        Assert.Equal(42, await Get(_ => Task.FromResult(42)));
    }

    [Fact]
    public async Task Expired_value_is_served_while_the_source_is_down_and_the_source_is_retried_later()
    {
        var loads = 0;
        await Get(_ => Task.FromResult("ancienne"));
        _time.Advance(Ttl);

        Task<string> Down(CancellationToken _)
        {
            loads++;
            throw new UpstreamException("Source", "panne");
        }

        var rescued = await Get(Down);
        var meanwhile = await Get(Down);
        _time.Advance(CoalescingCache.RetryDelay);
        var recovered = await Get(_ => Task.FromResult("nouvelle"));

        Assert.Equal("ancienne", rescued);
        Assert.Equal("ancienne", meanwhile);
        Assert.Equal(1, loads);
        Assert.Equal("nouvelle", recovered);
    }

    [Fact]
    public async Task Expired_value_stops_being_served_once_its_stale_window_is_over()
    {
        await Get(_ => Task.FromResult("ancienne"));
        _time.Advance(Ttl + StaleFor);

        await Assert.ThrowsAsync<UpstreamException>(() => Get<string>(_ => throw new UpstreamException("Source", "panne")));
    }

    [Fact]
    public async Task Only_source_failures_fall_back_to_the_expired_value()
    {
        await Get(_ => Task.FromResult("ancienne"));
        _time.Advance(Ttl);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Get<string>(_ => throw new InvalidOperationException()));
    }

    private Task<T> Get<T>(Func<CancellationToken, Task<T>> load) =>
        _cache.GetOrLoadAsync("key", Ttl, load, CancellationToken.None, StaleFor);

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

        public void Advance(TimeSpan by) => _now += by;

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
