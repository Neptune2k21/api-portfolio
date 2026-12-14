using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;

namespace Portfolio.Api.Common;

/// <summary>
/// Cache mémoire devant les API tierces, avec trois garanties :
/// <list type="bullet">
/// <item>les requêtes simultanées sur une même clé à recharger partagent un seul chargement :
/// une rafale de visiteurs ne multiplie jamais les appels à l'API d'en face ;</item>
/// <item>une valeur expirée est gardée encore un temps (<c>staleFor</c>) : si la source tombe pendant ce temps,
/// la dernière valeur connue est resservie au lieu d'une 502, et la source n'est retentée qu'après <see cref="RetryDelay"/> ;</item>
/// <item>le nombre d'entrées est plafonné (<see cref="MaxEntries"/>), quelle que soit la variété des clés demandées.</item>
/// </list>
/// La fraîcheur se lit sur <see cref="TimeProvider"/> ; l'expiration du <see cref="MemoryCache"/> ne sert qu'à libérer la mémoire.
/// </summary>
public sealed class CoalescingCache(TimeProvider time, ILogger<CoalescingCache> logger) : IDisposable
{
    public static readonly TimeSpan DefaultStaleFor = TimeSpan.FromDays(1);
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);
    internal const int MaxEntries = 10_000;

    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = MaxEntries });
    private readonly ConcurrentDictionary<string, Lazy<Task<object?>>> _loads = new();

    /// <param name="ttl">Durée pendant laquelle la valeur est servie sans solliciter la source.</param>
    /// <param name="staleFor">Durée, après <paramref name="ttl"/>, pendant laquelle la valeur dépanne si la source échoue.</param>
    public async Task<T> GetOrLoadAsync<T>(
        string key, TimeSpan ttl, Func<CancellationToken, Task<T>> load, CancellationToken ct, TimeSpan? staleFor = null)
    {
        if (Find(key) is { } entry && time.GetUtcNow() < entry.FreshUntil)
            return (T)entry.Value!;

        var shared = _loads.GetOrAdd(key, _ => new Lazy<Task<object?>>(() => LoadAndStoreAsync(key, ttl, staleFor ?? DefaultStaleFor, load)));
        return (T)(await shared.Value.WaitAsync(ct))!;
    }

    public void Dispose() => _cache.Dispose();

    private async Task<object?> LoadAndStoreAsync<T>(string key, TimeSpan ttl, TimeSpan staleFor, Func<CancellationToken, Task<T>> load)
    {
        try
        {
            // Pas le jeton du premier appelant : d'autres attendent peut-être ce même chargement.
            var value = await load(CancellationToken.None);
            var now = time.GetUtcNow();
            Store(key, new Entry(value, now + ttl, now + ttl + staleFor));
            return value;
        }
        catch (UpstreamException e) when (Find(key) is { } stale)
        {
            logger.LogWarning(e, "{Key} : source en échec, la dernière valeur connue est resservie", key);
            // La fenêtre de secours n'est pas prolongée : une panne qui dure finit par remonter.
            var retryAt = time.GetUtcNow() + RetryDelay;
            Store(key, stale with { FreshUntil = retryAt < stale.StaleUntil ? retryAt : stale.StaleUntil });
            return stale.Value;
        }
        finally
        {
            _loads.TryRemove(key, out _);
        }
    }

    /// <summary>L'entrée, fraîche ou encore utilisable en secours ; null au-delà.</summary>
    private Entry? Find(string key) =>
        _cache.TryGetValue(key, out Entry? entry) && time.GetUtcNow() < entry!.StaleUntil ? entry : null;

    private void Store(string key, Entry entry)
    {
        var keep = entry.StaleUntil - time.GetUtcNow();
        if (keep > TimeSpan.Zero)
            _cache.Set(key, entry, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = keep });
    }

    private sealed record Entry(object? Value, DateTimeOffset FreshUntil, DateTimeOffset StaleUntil);
}
