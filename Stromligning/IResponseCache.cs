namespace Stromligning;

/// <summary>
/// Somewhere to keep the last successful API responses, so <see cref="PriceService"/> can fall
/// back on them when a request fails (rate limit, offline, server error). Implementations should
/// swallow their own storage errors: a cache that can't be read or written just means no fallback.
/// </summary>
public interface IResponseCache
{
    /// <summary>The stored JSON for <paramref name="key"/>, or null.</summary>
    Task<string?> LoadAsync(string key);

    Task SaveAsync(string key, string json);
}

/// <summary>A response as it was stored, with when it was fetched.</summary>
public sealed class CachedResponse<T>
{
    public DateTimeOffset FetchedAt { get; set; }
    public T? Data { get; set; }
}
