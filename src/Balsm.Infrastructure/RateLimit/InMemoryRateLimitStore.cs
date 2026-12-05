using Microsoft.Extensions.Caching.Memory;

namespace Balsm.Infrastructure.RateLimit;

/// <summary>
/// In-process fixed-window store for Standalone (single-host) deployments.
/// Interlocked increment keeps the counter atomic under concurrency; the entry
/// evicts itself at window end so a new window starts at zero.
/// </summary>
public sealed class InMemoryRateLimitStore(IMemoryCache cache) : IRateLimitStore
{
    // IMemoryCache.GetOrCreate is not atomic: callers that miss together each
    // build their own counter, each counter starts at zero, and a burst gets
    // past the limit. Creating under one lock gives them all the same counter.
    private readonly Lock _create = new();

    private sealed class Counter
    {
        public int Count;
        public DateTimeOffset Expires;
    }

    public ValueTask<RateLimitDecision> TryConsumeAsync(string key, int limit, TimeSpan window, CancellationToken ct = default)
    {
        Counter counter;
        lock (_create)
        {
            counter = cache.GetOrCreate(key, entry =>
            {
                var expires = DateTimeOffset.UtcNow.Add(window);
                entry.AbsoluteExpiration = expires;
                return new Counter { Expires = expires };
            })!;
        }

        var count = Interlocked.Increment(ref counter.Count);
        if (count > limit)
        {
            var retryAfterSeconds = Math.Max(1, (int)(counter.Expires - DateTimeOffset.UtcNow).TotalSeconds);
            return ValueTask.FromResult(new RateLimitDecision(false, retryAfterSeconds));
        }

        return ValueTask.FromResult(new RateLimitDecision(true, 0));
    }

    public ValueTask<RateLimitDecision> PeekAsync(string key, int limit, CancellationToken ct = default)
    {
        if (cache.TryGetValue(key, out Counter? counter) && counter is not null &&
            Volatile.Read(ref counter.Count) >= limit && counter.Expires > DateTimeOffset.UtcNow)
        {
            var retryAfterSeconds = Math.Max(1, (int)(counter.Expires - DateTimeOffset.UtcNow).TotalSeconds);
            return ValueTask.FromResult(new RateLimitDecision(false, retryAfterSeconds));
        }

        return ValueTask.FromResult(new RateLimitDecision(true, 0));
    }

    public ValueTask<long> CountAsync(string key, CancellationToken ct = default) =>
        ValueTask.FromResult(cache.TryGetValue(key, out Counter? counter) ? (long)Volatile.Read(ref counter!.Count) : 0L);
}
