using Microsoft.JSInterop;
using Stromligning;

namespace ElForecast.Services;

/// <summary>
/// Keeps the last successful price and forecast responses in localStorage, so a failed fetch
/// (typically 429 Too Many Requests) can still show the latest data we had.
/// </summary>
public sealed class LocalStorageResponseCache : IResponseCache
{
    private const string Prefix = "elforecast.cache.";

    private readonly IJSRuntime _js;

    public LocalStorageResponseCache(IJSRuntime js) => _js = js;

    public async Task<string?> LoadAsync(string key)
    {
        try
        {
            return await _js.InvokeAsync<string?>("elForecast.storageGet", Prefix + key);
        }
        catch (JSException)
        {
            return null;
        }
    }

    public async Task SaveAsync(string key, string json)
    {
        try
        {
            await _js.InvokeVoidAsync("elForecast.storageSet", Prefix + key, json);
        }
        catch (JSException)
        {
            // No fallback next time, but nothing to bother the user with now.
        }
    }
}
