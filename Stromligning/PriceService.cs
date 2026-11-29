using System.Text.Json;

namespace Stromligning;

/// <summary>What to fetch: the customer's companies plus how the result should be shaped.</summary>
/// <param name="SupplierId">Grid company (netselskab) id. Required.</param>
/// <param name="CustomerGroupId">Optional customer group within the grid company.</param>
/// <param name="ProductId">Optional trading company product; without it there is no surcharge.</param>
public sealed record PriceQuery(string SupplierId, string? CustomerGroupId = null, string? ProductId = null)
{
    /// <summary>Average sub-hourly periods into one row per clock hour.</summary>
    public bool Hourly { get; init; } = true;

    /// <summary>Append forecast-based estimates after the last published price.</summary>
    public bool IncludeForecast { get; init; }
}

/// <summary>Cheapest, most expensive and average total price (incl. VAT) over a set of rows.</summary>
public sealed record PriceSummary(PriceRow Cheapest, PriceRow Priciest, double AverageTotal)
{
    /// <summary>kr/kWh saved by using the cheapest period instead of the priciest.</summary>
    public double Saving => Priciest.Total.Total - Cheapest.Total.Total;

    /// <summary><see cref="Saving"/> as a fraction of the priciest total (0..1).</summary>
    public double SavingFraction => Priciest.Total.Total == 0 ? 0 : Saving / Priciest.Total.Total;

    public static PriceSummary? From(IReadOnlyCollection<PriceRow> rows) =>
        rows.Count == 0
            ? null
            : new PriceSummary(
                rows.MinBy(r => r.Total.Total)!,
                rows.MaxBy(r => r.Total.Total)!,
                rows.Average(r => r.Total.Total));
}

/// <summary>The outcome of <see cref="PriceService.GetPricesAsync"/>.</summary>
public sealed class PriceResult
{
    public required PriceQuery Query { get; init; }
    public string? PriceArea { get; init; }

    /// <summary>The requested window; rows only cover what has been published (or forecast).</summary>
    public DateTimeOffset From { get; init; }
    public DateTimeOffset To { get; init; }

    /// <summary>Published prices in time order, followed by forecast rows when requested.</summary>
    public required IReadOnlyList<PriceRow> Rows { get; init; }

    /// <summary>Null when there are no rows.</summary>
    public PriceSummary? Summary { get; init; }

    public DateTimeOffset? ForecastGeneratedAt { get; init; }

    /// <summary>
    /// Set when the forecast was requested but could not be fetched. The published prices are
    /// still returned - a failed forecast should not cost the caller the real prices.
    /// </summary>
    public Exception? ForecastError { get; init; }

    /// <summary>
    /// Set when the published prices could not be fetched and a stored copy from this time is
    /// shown instead (<see cref="PricesError"/> says why).
    /// </summary>
    public DateTimeOffset? PricesCachedAt { get; init; }

    /// <summary>Why the published prices came from the cache; null when they are fresh.</summary>
    public Exception? PricesError { get; init; }

    /// <summary>
    /// Set when the forecast could not be fetched and a stored copy from this time is used
    /// instead (<see cref="ForecastError"/> says why).
    /// </summary>
    public DateTimeOffset? ForecastCachedAt { get; init; }

    public int ForecastCount => Rows.Count(r => r.IsForecast);
}

/// <summary>
/// Fetches prices for "now and onwards" and turns them into display-ready rows: the time
/// window, hourly averaging, merging in the forecast and the summary all live here, so a UI
/// only has to show the result.
/// </summary>
public sealed class PriceService
{
    /// <summary>Window without forecast.</summary>
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromHours(24);

    /// <summary>
    /// Window with forecast. The forecast reaches about 7 days ahead; asking /api/prices for
    /// the same span is harmless because it simply returns what has been published.
    /// </summary>
    public static readonly TimeSpan ForecastWindow = TimeSpan.FromDays(8);

    private static readonly JsonSerializerOptions CacheJson = new(JsonSerializerDefaults.Web);

    private readonly StromligningClient _client;
    private readonly IResponseCache? _cache;

    /// <param name="client">The API client.</param>
    /// <param name="cache">
    /// Optional store for the last successful responses. With one, a failed request (for example
    /// 429 Too Many Requests) falls back on the stored copy and the result says so.
    /// </param>
    public PriceService(StromligningClient client, IResponseCache? cache = null)
    {
        _client = client;
        _cache = cache;
    }

    /// <summary>
    /// Prices from the top of the current hour - so the period in progress is included - for
    /// <see cref="DefaultWindow"/>, or <see cref="ForecastWindow"/> when the forecast is on.
    /// </summary>
    /// <param name="query">Which companies, and how to shape the rows.</param>
    /// <param name="ct">Cancels the whole operation (a forecast timeout does not).</param>
    /// <param name="now">Overrides the current time; mainly for tests.</param>
    public async Task<PriceResult> GetPricesAsync(PriceQuery query, CancellationToken ct,
        DateTimeOffset? now = null)
    {
        var from = StartOfHour(now ?? DateTimeOffset.Now);
        var to = from + (query.IncludeForecast ? ForecastWindow : DefaultWindow);

        DateTimeOffset? pricesCachedAt = null;
        Exception? pricesError = null;
        var pricesKey = $"prices|{query.SupplierId}|{query.CustomerGroupId}|{query.ProductId}";

        PriceResponse response;
        try
        {
            response = await _client.GetPricesAsync(
                query.SupplierId, query.CustomerGroupId, query.ProductId, from, to, ct).ConfigureAwait(false);
            await SaveAsync(pricesKey, response).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsFetchFailure(ex, ct))
        {
            var cached = await LoadAsync<PriceResponse>(pricesKey).ConfigureAwait(false);
            if (cached?.Data is null)
                throw;

            // Only what is still ahead of us is of any use.
            response = cached.Data;
            response.Prices = response.Prices.Where(p => p.Date >= from && p.Date < to).ToList();
            if (response.Prices.Count == 0)
                throw;

            pricesCachedAt = cached.FetchedAt;
            pricesError = ex;
        }

        var rows = response.Prices.Select(PriceRow.From).OrderBy(r => r.Start).ToList();
        if (query.Hourly)
            rows = PriceRow.ToHourly(rows);

        DateTimeOffset? forecastGeneratedAt = null;
        DateTimeOffset? forecastCachedAt = null;
        Exception? forecastError = null;

        if (query.IncludeForecast)
        {
            if (string.IsNullOrWhiteSpace(response.PriceArea))
            {
                forecastError = new StromligningApiException("The price response did not include a price area.");
            }
            else
            {
                var forecastKey = $"forecast|{response.PriceArea}";
                ForecastResponse? forecast = null;
                try
                {
                    forecast = await _client.GetForecastAsync(response.PriceArea, ct).ConfigureAwait(false);
                    await SaveAsync(forecastKey, forecast).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsFetchFailure(ex, ct))
                {
                    forecastError = ex;
                    var cached = await LoadAsync<ForecastResponse>(forecastKey).ConfigureAwait(false);
                    if (cached?.Data is not null)
                    {
                        forecast = cached.Data;
                        forecastCachedAt = cached.FetchedAt;
                    }
                }

                if (forecast is not null)
                {
                    forecastGeneratedAt = forecast.GeneratedAt;
                    rows.AddRange(PriceRow.FromForecast(rows, forecast.Prices));
                }
            }
        }

        return new PriceResult
        {
            Query = query,
            PriceArea = response.PriceArea,
            From = from,
            To = to,
            Rows = rows,
            Summary = PriceSummary.From(rows),
            ForecastGeneratedAt = forecastGeneratedAt,
            ForecastError = forecastError,
            ForecastCachedAt = forecastCachedAt,
            PricesCachedAt = pricesCachedAt,
            PricesError = pricesError
        };
    }

    // HttpClient's timeout surfaces as OperationCanceledException without the caller cancelling.
    private static bool IsFetchFailure(Exception ex, CancellationToken ct) =>
        ex is HttpRequestException or StromligningApiException or JsonException ||
        (ex is OperationCanceledException && !ct.IsCancellationRequested);

    private async Task SaveAsync<T>(string key, T data)
    {
        if (_cache is null)
            return;
        var entry = new CachedResponse<T> { FetchedAt = DateTimeOffset.Now, Data = data };
        await _cache.SaveAsync(key, JsonSerializer.Serialize(entry, CacheJson)).ConfigureAwait(false);
    }

    private async Task<CachedResponse<T>?> LoadAsync<T>(string key)
    {
        if (_cache is null)
            return null;
        try
        {
            var json = await _cache.LoadAsync(key).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<CachedResponse<T>>(json, CacheJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static DateTimeOffset StartOfHour(DateTimeOffset value) =>
        new(value.Year, value.Month, value.Day, value.Hour, 0, 0, value.Offset);
}
