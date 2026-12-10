namespace Balsm.Infrastructure.RateLimit;

/// <summary>
/// Fixed-window rate-limit counter store. Implementations must make consume atomic:
/// concurrent calls across threads (and, for distributed stores, across replicas)
/// must never allow more than <c>limit</c> consumptions per window.
/// Selected at composition time — InMemory (Standalone) or Redis (Cloud).
/// </summary>
public interface IRateLimitStore
{
    ValueTask<RateLimitDecision> TryConsumeAsync(string key, int limit, TimeSpan window, CancellationToken ct = default);

    /// <summary>
    /// Whether <paramref name="key"/> has already used up <paramref name="limit"/> in its
    /// current window, without consuming. For limits that count only failures: peek
    /// before the check, consume after a failure.
    /// </summary>
    ValueTask<RateLimitDecision> PeekAsync(string key, int limit, CancellationToken ct = default);

    /// <summary>The count so far in the key's current window, without consuming; 0 when none is open.</summary>
    ValueTask<long> CountAsync(string key, CancellationToken ct = default);
}

public readonly record struct RateLimitDecision(bool Allowed, int RetryAfterSeconds);
