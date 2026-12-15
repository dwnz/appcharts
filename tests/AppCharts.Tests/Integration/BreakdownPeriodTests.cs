using AppCharts.Web.Controllers;

namespace AppCharts.Tests.Integration;

[TestFixture]
public class BreakdownPeriodTests
{
    private static readonly DateOnly Today = new(2026, 3, 15);

    [TestCase(BreakdownPeriod.ThisMonth, "2026-03-01", "2026-03-15")]
    [TestCase(BreakdownPeriod.LastMonth, "2026-02-01", "2026-02-28")]
    [TestCase(BreakdownPeriod.Last30Days, "2026-02-14", "2026-03-15")]
    [TestCase(BreakdownPeriod.ThisYear, "2026-01-01", "2026-03-15")]
    [TestCase(BreakdownPeriod.LastYear, "2025-01-01", "2025-12-31")]
    public void Periods_are_whole_days_in_org_time(BreakdownPeriod period, string from, string to) =>
        Assert.That(MetricsController.Period(period, Today), Is.EqualTo((DateOnly.Parse(from), DateOnly.Parse(to))));
}
