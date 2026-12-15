using System.Net;
using System.Text;
using AppCharts.Model;
using AppCharts.Services.Fx;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace AppCharts.Tests.Integration;

/// <summary>Which source each currency's rates come from, against a real database and a fake HTTP server</summary>
[TestFixture]
public class FxServiceTests
{
    private const string DefaultDb = "Host=localhost;Database=appcharts_test_fx;Username=appcharts;Password=appcharts";
    private DbContextOptions<AppDbContext> options = null!;

    private class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Urls.Add(request.RequestUri!.ToString());
            return Task.FromResult(respond(request));
        }
    }

    [OneTimeSetUp]
    public async Task Start()
    {
        var cs = Environment.GetEnvironmentVariable("APPCHARTS_TEST_FX_DB") ?? DefaultDb;
        try
        {
            await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(cs) { Database = "postgres" }.ToString());
            await conn.OpenAsync();
        }
        catch (Exception e)
        {
            Assert.Ignore($"No test database ({e.Message})");
        }

        options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(cs).Options;
        await using var db = Db();
        await db.Database.EnsureDeletedAsync();
        await db.Database.MigrateAsync();
    }

    private AppDbContext Db() => new(options, new TenantContext());

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Test]
    public async Task Ecb_currencies_use_frankfurter_and_the_rest_use_currency_api()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var handler = new FakeHandler(r =>
        {
            var url = r.RequestUri!.ToString();
            if (url.EndsWith("/v1/currencies"))
            {
                return Json("""{"USD":"United States Dollar","NZD":"New Zealand Dollar"}""");
            }

            if (url.StartsWith(FxService.BaseUrl))
            {
                return Json($$$$"""{"base":"NZD","rates":{"{{{{today.AddDays(-3):yyyy-MM-dd}}}}":{"USD":0.6}}}""");
            }

            if (url.Contains("currency-api"))
            {
                // Every day has a file with AED; nothing has XYZ
                return Json("""{"date":"x","nzd":{"aed":2.2,"usd":0.6}}""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        await using var db = Db();
        var fx = new FxService(db, new HttpClient(handler), NullLogger<FxService>.Instance);
        await fx.EnsureRatesAsync("NZD", ["USD", "AED", "XYZ", "NZD"], today.AddDays(-3), CancellationToken.None);

        var table = await fx.LoadAsync("NZD", CancellationToken.None);
        Assert.That(table.Convert(600, "USD", today), Is.EqualTo(1000), "USD from ECB");
        Assert.That(table.Convert(220, "AED", today), Is.EqualTo(100), "AED from currency-api");
        Assert.That(table.Convert(100, "XYZ", today), Is.Null, "an unknown currency has no rate, and doesn't throw");

        Assert.That(handler.Urls.Where(u => u.StartsWith(FxService.BaseUrl) && !u.EndsWith("currencies")),
            Has.All.Contains("symbols=USD"), "only ECB currencies are asked of Frankfurter");
        Assert.That(handler.Urls.Count(u => u.Contains("currency-api")), Is.EqualTo(11),
            "one currency-api file per day from 7 days before the first transaction to today");
        Assert.That(await db.FxRates.CountAsync(r => r.Currency == "USD" && r.Date > today.AddDays(-3)), Is.EqualTo(0),
            "currency-api's USD isn't stored over ECB's");
    }

    [Test]
    public async Task A_range_that_frankfurter_starts_a_day_early_doesnt_duplicate_a_stored_rate()
    {
        // Stored up to Friday 2 Jan 2026; the next fetch asks from Saturday and Frankfurter answers from Friday
        await using (var seed = Db())
        {
            seed.FxRates.Add(new AppCharts.Model.Entities.FxRate { Base = "NZD", Currency = "AUD", Date = new DateOnly(2026, 1, 2), Rate = 0.9m });
            await seed.SaveChangesAsync();
        }

        var handler = new FakeHandler(r => r.RequestUri!.ToString().EndsWith("/v1/currencies")
            ? Json("""{"AUD":"Australian Dollar","NZD":"New Zealand Dollar"}""")
            : Json("""{"base":"NZD","rates":{"2026-01-02":{"AUD":0.9},"2026-01-05":{"AUD":0.91}}}"""));

        await using var db = Db();
        var fx = new FxService(db, new HttpClient(handler), NullLogger<FxService>.Instance);
        await fx.EnsureRatesAsync("NZD", ["AUD"], new DateOnly(2026, 1, 9), CancellationToken.None);

        Assert.That(await db.FxRates.CountAsync(r => r.Currency == "AUD" && r.Date == new DateOnly(2026, 1, 2)), Is.EqualTo(1));
        Assert.That(await db.FxRates.AnyAsync(r => r.Currency == "AUD" && r.Date == new DateOnly(2026, 1, 5)), Is.True);
    }

    [Test]
    public void Parses_currency_api_files()
    {
        var json = System.Text.Json.JsonDocument.Parse("""{"date":"2024-03-06","nzd":{"aed":2.25,"usd":0.61,"bad":"x"}}""").RootElement;
        var rates = FxService.ParseFallbackRates(json, "NZD", new DateOnly(2024, 3, 6)).ToList();

        Assert.That(rates.Select(r => r.Currency), Is.EquivalentTo(new[] { "AED", "USD" }));
        Assert.That(rates.Single(r => r.Currency == "AED").Rate, Is.EqualTo(2.25m));
    }
}
