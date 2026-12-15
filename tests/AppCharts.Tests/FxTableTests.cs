using System.Text.Json;
using AppCharts.Model.Entities;
using AppCharts.Services.Fx;

namespace AppCharts.Tests;

[TestFixture]
public class FxTableTests
{
    [Test]
    public void Parses_frankfurter_and_carries_rates_over_weekends()
    {
        var json = JsonDocument.Parse("""
            {"amount":1.0,"base":"NZD","start_date":"2026-01-02","end_date":"2026-01-05",
             "rates":{"2026-01-02":{"USD":0.6},"2026-01-05":{"USD":0.625}}}
            """).RootElement;
        var table = new FxTable("NZD", FxService.ParseRates(json, "NZD"));

        Assert.That(table.Convert(600, "USD", new DateOnly(2026, 1, 2)), Is.EqualTo(1000));
        Assert.That(table.Convert(600, "USD", new DateOnly(2026, 1, 4)), Is.EqualTo(1000), "Sunday uses Friday's rate");
        Assert.That(table.Convert(625, "USD", new DateOnly(2026, 1, 5)), Is.EqualTo(1000));
        Assert.That(table.Convert(500, "NZD", new DateOnly(2026, 1, 5)), Is.EqualTo(500));
        Assert.That(table.Convert(100, "EUR", new DateOnly(2026, 1, 5)), Is.Null);
        Assert.That(table.Convert(100, "USD", new DateOnly(2025, 12, 1)), Is.Null, "no rate before the first one");
    }

    [Test]
    public void Handles_zero_decimal_currencies()
    {
        var table = new FxTable("NZD", [new FxRate { Base = "NZD", Currency = "JPY", Date = new DateOnly(2026, 1, 2), Rate = 90m }]);

        Assert.That(table.Convert(900, "JPY", new DateOnly(2026, 1, 2)), Is.EqualTo(1000));
    }
}
