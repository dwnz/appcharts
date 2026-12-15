using System.Net.Http.Json;
using System.Text.Json;
using AppCharts.Model;
using AppCharts.Model.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AppCharts.Services.Fx;

public interface IFxService
{
    /// <summary>Makes sure rates exist for these currencies from <paramref name="from"/> to today</summary>
    Task EnsureRatesAsync(string reportingCurrency, IReadOnlyCollection<string> currencies, DateOnly from, CancellationToken ct);

    /// <summary>Loads the rates needed for conversions into memory</summary>
    Task<FxTable> LoadAsync(string reportingCurrency, CancellationToken ct);
}

/// <summary>
/// Daily ECB reference rates from Frankfurter. ECB publishes on TARGET working days only, so a weekend or holiday uses
/// the most recent earlier rate (carry-forward). ChartMogul uses Open Exchange Rates, so expect small differences.
///
/// ECB covers about 30 currencies. App stores sell in many more (AED, SAR, VND…), so the rest come from Fawaz Ahmed's
/// free currency-api: one file per day with every currency, from March 2024. A currency neither has is left without a
/// rate: its transactions stay out of MRR and the sync log says how many.
/// </summary>
public class FxService(AppDbContext db, HttpClient http, ILogger<FxService> logger) : IFxService
{
    public const string BaseUrl = "https://api.frankfurter.dev/v1/";

    /// <summary>Tried in order for each day</summary>
    public static readonly string[] FallbackUrls =
    [
        "https://cdn.jsdelivr.net/npm/@fawazahmed0/currency-api@{0}/v1/currencies/{1}.json",
        "https://{0}.currency-api.pages.dev/v1/currencies/{1}.json"
    ];

    public static readonly DateOnly FallbackStart = new(2024, 3, 2);

    /// <summary>
    /// The currencies ECB publishes reference rates in, which are the ones a reporting currency can be: Frankfurter only
    /// converts from one of these
    /// </summary>
    public static readonly string[] ReportingCurrencies =
    [
        "AUD", "BGN", "BRL", "CAD", "CHF", "CNY", "CZK", "DKK", "EUR", "GBP", "HKD", "HUF", "IDR", "ILS", "INR", "ISK", "JPY",
        "KRW", "MXN", "MYR", "NOK", "NZD", "PHP", "PLN", "RON", "SEK", "SGD", "THB", "TRY", "USD", "ZAR"
    ];

    private HashSet<string>? ecbCurrencies;

    private async Task<HashSet<string>> EcbCurrenciesAsync(CancellationToken ct)
    {
        if (ecbCurrencies != null)
        {
            return ecbCurrencies;
        }

        try
        {
            var json = await http.GetFromJsonAsync<Dictionary<string, string>>(BaseUrl + "currencies", ct);
            ecbCurrencies = json?.Keys.Select(k => k.ToUpperInvariant()).ToHashSet() ?? [];
        }
        catch (Exception e) when (e is HttpRequestException or JsonException)
        {
            logger.LogWarning(e, "Couldn't list ECB currencies; using the usual set");
            ecbCurrencies = [.. ReportingCurrencies];
        }

        return ecbCurrencies;
    }

    public async Task EnsureRatesAsync(string reportingCurrency, IReadOnlyCollection<string> currencies, DateOnly from,
        CancellationToken ct)
    {
        var wanted = currencies.Select(c => c.ToUpperInvariant()).Where(c => c != reportingCurrency).Distinct().ToList();
        if (wanted.Count == 0)
        {
            return;
        }

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var ecb = await EcbCurrenciesAsync(ct);
        var fallbackDays = new Dictionary<DateOnly, HashSet<string>>();
        foreach (var currency in wanted)
        {
            var have = await db.FxRates
                .Where(r => r.Base == reportingCurrency && r.Currency == currency)
                .Select(r => (DateOnly?)r.Date)
                .ToListAsync(ct);
            var min = have.Min();
            var max = have.Max();

            // Fetch what's missing at either end. ECB rates start in 1999.
            var ranges = new List<(DateOnly, DateOnly)>();
            var start = from.AddDays(-7);
            if (min == null)
            {
                ranges.Add((start, today));
            }
            else
            {
                if (start < min)
                {
                    ranges.Add((start, min.Value.AddDays(-1)));
                }

                if (max < today)
                {
                    ranges.Add((max.Value.AddDays(1), today));
                }
            }

            foreach (var (a, b) in ranges.Where(r => r.Item1 <= r.Item2))
            {
                if (ecb.Contains(currency))
                {
                    await FetchAsync(reportingCurrency, currency, a, b, ct);
                    continue;
                }

                for (var d = a < FallbackStart ? FallbackStart : a; d <= b; d = d.AddDays(1))
                {
                    fallbackDays.TryAdd(d, []);
                    fallbackDays[d].Add(currency);
                }
            }
        }

        if (fallbackDays.Count > 0)
        {
            logger.LogInformation("Fetching FX for {Currencies} from currency-api: {Days} days",
                string.Join(", ", fallbackDays.Values.SelectMany(c => c).Distinct()), fallbackDays.Count);
            foreach (var (day, dayCurrencies) in fallbackDays.OrderBy(d => d.Key))
            {
                await FetchFallbackAsync(reportingCurrency, day, dayCurrencies, ct);
            }
        }
    }

    private async Task FetchFallbackAsync(string baseCurrency, DateOnly day, HashSet<string> currencies, CancellationToken ct)
    {
        foreach (var template in FallbackUrls)
        {
            var url = string.Format(template, day.ToString("yyyy-MM-dd"), baseCurrency.ToLowerInvariant());
            try
            {
                using var response = await http.GetAsync(url, ct);
                if (!response.IsSuccessStatusCode)
                {
                    continue;
                }

                var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                var rates = ParseFallbackRates(json, baseCurrency, day).Where(r => currencies.Contains(r.Currency)).ToList();
                var have = (await db.FxRates.Where(r => r.Base == baseCurrency && r.Date == day && currencies.Contains(r.Currency))
                    .Select(r => r.Currency).ToListAsync(ct)).ToHashSet();
                db.FxRates.AddRange(rates.Where(r => !have.Contains(r.Currency)));
                await db.SaveChangesAsync(ct);
                return;
            }
            catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogWarning("FX fallback {Url} failed: {Message}", url, e.Message);
            }
        }

        // No file for the day: conversions carry the nearest earlier rate forward up to 10 days
    }

    /// <summary>Parses currency-api's shape: {"date":"2024-03-06","nzd":{"aed":2.25,"usd":0.61}} (1 NZD = 2.25 AED)</summary>
    public static IEnumerable<FxRate> ParseFallbackRates(JsonElement json, string baseCurrency, DateOnly day)
    {
        if (!json.TryGetProperty(baseCurrency.ToLowerInvariant(), out var rates) || rates.ValueKind != JsonValueKind.Object)
        {
            yield break;
        }

        foreach (var rate in rates.EnumerateObject())
        {
            if (rate.Value.ValueKind == JsonValueKind.Number && rate.Value.TryGetDecimal(out var value) && value > 0)
            {
                yield return new FxRate { Base = baseCurrency, Currency = rate.Name.ToUpperInvariant(), Date = day, Rate = value };
            }
        }
    }

    private async Task FetchAsync(string baseCurrency, string currency, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var url = $"{BaseUrl}{from:yyyy-MM-dd}..{to:yyyy-MM-dd}?base={baseCurrency}&symbols={currency}";
        logger.LogInformation("Fetching FX {Base}->{Currency} {From}..{To}", baseCurrency, currency, from, to);
        using var response = await http.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Exchange rates request failed ({(int)response.StatusCode}) for {currency}");
        }

        var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        // Frankfurter starts a range that begins on a weekend or holiday at the working day before it, which can be a
        // day already stored: check against the dates it returned, not the ones asked for
        var rates = ParseRates(json, baseCurrency).Where(r => r.Currency == currency).DistinctBy(r => r.Date).ToList();
        if (rates.Count == 0)
        {
            return;
        }

        var first = rates.Min(r => r.Date);
        var last = rates.Max(r => r.Date);
        var existing = (await db.FxRates.Where(r => r.Base == baseCurrency && r.Currency == currency &&
                                                    r.Date >= first && r.Date <= last)
            .Select(r => r.Date).ToListAsync(ct)).ToHashSet();
        db.FxRates.AddRange(rates.Where(r => !existing.Contains(r.Date)));
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Parses Frankfurter's time-series shape: {"base":"NZD","rates":{"2024-01-02":{"USD":0.62}}}</summary>
    public static IEnumerable<FxRate> ParseRates(JsonElement json, string baseCurrency)
    {
        if (!json.TryGetProperty("rates", out var rates))
        {
            yield break;
        }

        foreach (var day in rates.EnumerateObject())
        {
            var date = DateOnly.Parse(day.Name);
            foreach (var rate in day.Value.EnumerateObject())
            {
                yield return new FxRate { Base = baseCurrency, Currency = rate.Name, Date = date, Rate = rate.Value.GetDecimal() };
            }
        }
    }

    public async Task<FxTable> LoadAsync(string reportingCurrency, CancellationToken ct)
    {
        var rates = await db.FxRates.AsNoTracking().Where(r => r.Base == reportingCurrency).ToListAsync(ct);
        return new FxTable(reportingCurrency, rates);
    }
}

/// <summary>In-memory rates for one reporting currency</summary>
public class FxTable
{
    private readonly Dictionary<string, (DateOnly[] Dates, decimal[] Rates)> byCurrency;

    public FxTable(string reportingCurrency, IEnumerable<FxRate> rates)
    {
        ReportingCurrency = reportingCurrency;
        byCurrency = rates.GroupBy(r => r.Currency).ToDictionary(g => g.Key, g =>
        {
            var ordered = g.OrderBy(r => r.Date).ToArray();
            return (ordered.Select(r => r.Date).ToArray(), ordered.Select(r => r.Rate).ToArray());
        });
    }

    public string ReportingCurrency { get; }

    /// <summary>
    /// Converts minor units of <paramref name="currency"/> to minor units of the reporting currency, at the latest rate
    /// on or before <paramref name="date"/> (looking back up to 10 days). Null when no rate is known.
    /// </summary>
    public long? Convert(long minor, string currency, DateOnly date)
    {
        currency = currency.ToUpperInvariant();
        if (currency == ReportingCurrency)
        {
            return minor;
        }

        if (!byCurrency.TryGetValue(currency, out var series))
        {
            return null;
        }

        var i = Array.BinarySearch(series.Dates, date);
        if (i < 0)
        {
            i = ~i - 1;
        }

        if (i < 0 || date.DayNumber - series.Dates[i].DayNumber > 10)
        {
            return null;
        }

        var major = Money.ToMajor(minor, currency) / series.Rates[i];
        return Money.ToMinor(major, ReportingCurrency);
    }
}
