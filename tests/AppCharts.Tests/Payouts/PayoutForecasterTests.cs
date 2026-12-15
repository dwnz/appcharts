using AppCharts.Model;
using AppCharts.Services.Payouts;

namespace AppCharts.Tests.Payouts;

[TestFixture]
public class PayoutForecasterTests
{
    // Apple's published fiscal calendar for its 2025 fiscal year
    [TestCase("2024-10-15", "2024-09-29", "2024-11-02", "2024-10-01")]
    [TestCase("2024-11-03", "2024-11-03", "2024-11-30", "2024-11-01")]
    [TestCase("2024-12-28", "2024-12-01", "2024-12-28", "2024-12-01")]
    [TestCase("2025-01-01", "2024-12-29", "2025-02-01", "2025-01-01")]
    [TestCase("2025-03-30", "2025-03-30", "2025-05-03", "2025-04-01")]
    [TestCase("2025-09-27", "2025-08-31", "2025-09-27", "2025-09-01")]
    [TestCase("2025-09-28", "2025-09-28", "2025-11-01", "2025-10-01")]
    public void Apple_fiscal_months(string day, string start, string end, string month)
    {
        var p = PayoutForecaster.AppleFiscalMonth(DateOnly.Parse(day));
        Assert.That(p, Is.EqualTo((DateOnly.Parse(start), DateOnly.Parse(end), DateOnly.Parse(month))));
    }

    private static readonly DateOnly Today = new(2026, 12, 12);
    private static DateTime At(string date) => DateTime.Parse(date + "T20:00:00Z").ToUniversalTime();

    private static PayoutTransaction Pay(Provider source, long sub, string start, string end, long net, DateTime? availableOn = null) =>
        new(source, sub, TransactionType.Payment, At(start), At(start), At(end), net, false, availableOn);

    [Test]
    public void Apple_pays_the_fiscal_month_33_days_after_it_ends()
    {
        // 20:00 UTC on 1 Nov is 1 Nov in California: fiscal November 2026 runs 1 to 28 Nov
        var f = PayoutForecaster.Forecast([Pay(Provider.Apple, 1, "2026-11-01", "2027-11-01", 6800)],
            [new PayoutSubscription(1, Provider.Apple, SubscriptionStatus.Active)], Today, Today.AddDays(-60), Today.AddDays(60));

        var p = f.Payouts.Single();
        Assert.That(p.PeriodStart, Is.EqualTo(new DateOnly(2026, 11, 1)));
        Assert.That(p.PeriodEnd, Is.EqualTo(new DateOnly(2026, 11, 28)));
        Assert.That(p.ExpectedDate, Is.EqualTo(new DateOnly(2026, 12, 31)));
        Assert.That(p.Earned, Is.EqualTo(6800));
        Assert.That(p.Status, Is.EqualTo(PayoutStatus.Due));
        Assert.That(p.Label, Is.EqualTo("Fiscal November 2026"));
    }

    [Test]
    public void Google_pays_the_month_on_the_15th_with_refunds_taken_off()
    {
        var f = PayoutForecaster.Forecast([
            Pay(Provider.Google, 1, "2026-10-03", "2027-10-03", 7000),
            new PayoutTransaction(Provider.Google, 1, TransactionType.Refund, At("2026-10-20"), null, null, -7000, false, null),
            Pay(Provider.Google, 2, "2026-10-21", "2027-10-21", 5000),
        ], [new PayoutSubscription(2, Provider.Google, SubscriptionStatus.Active)], Today, Today.AddDays(-60), Today.AddDays(60));

        var p = f.Payouts.Single();
        Assert.That(p.ExpectedDate, Is.EqualTo(new DateOnly(2026, 11, 15)));
        Assert.That(p.Earned, Is.EqualTo(5000));
        Assert.That(p.Status, Is.EqualTo(PayoutStatus.Paid));
    }

    [Test]
    public void Accruing_period_adds_renewals_still_due_at_the_measured_rate()
    {
        var txs = new List<PayoutTransaction>();
        var subs = new List<PayoutSubscription>();
        // Last year's annual renewals: 8 of 10 renewed (they're the rate sample)
        for (var i = 0; i < 10; i++)
        {
            txs.Add(Pay(Provider.Google, 100 + i, "2025-03-05", "2026-03-05", 5000));
            if (i < 8)
            {
                txs.Add(Pay(Provider.Google, 100 + i, "2026-03-05", "2027-03-05", 5000));
            }
        }

        // Earned this month, and one annual renewal still due on 20 Dec
        txs.Add(Pay(Provider.Google, 1, "2026-12-02", "2027-12-02", 6000));
        txs.Add(Pay(Provider.Google, 2, "2025-12-20", "2026-12-20", 5000));
        subs.Add(new PayoutSubscription(2, Provider.Google, SubscriptionStatus.Active));

        var f = PayoutForecaster.Forecast(txs, subs, Today, Today, Today.AddDays(60));

        var p = f.Payouts.Single(x => x.PeriodStart == new DateOnly(2026, 12, 1));
        Assert.That(p.Status, Is.EqualTo(PayoutStatus.Accruing));
        Assert.That(p.ExpectedDate, Is.EqualTo(new DateOnly(2027, 1, 15)));
        Assert.That(p.Earned, Is.EqualTo(6000));
        Assert.That(p.Expected, Is.EqualTo(4000)); // 5000 × 80%
        Assert.That(p.ExpectedRenewals, Is.EqualTo(1));
        Assert.That(f.RenewalRates["google:annual"], Is.EqualTo(0.8m));
    }

    [Test]
    public void Stripe_pays_out_what_becomes_available_each_day_and_cancelled_subscriptions_dont_renew()
    {
        var available = DateTime.Parse("2026-12-14T00:00:00Z").ToUniversalTime();
        var f = PayoutForecaster.Forecast([
            Pay(Provider.Stripe, 1, "2026-12-10", "2027-01-10", 900, available),
            Pay(Provider.Stripe, 2, "2026-11-20", "2026-12-20", 900, DateTime.Parse("2026-11-24T00:00:00Z").ToUniversalTime()),
        ], [
            new PayoutSubscription(1, Provider.Stripe, SubscriptionStatus.Active),
            new PayoutSubscription(2, Provider.Stripe, SubscriptionStatus.Cancelled)
        ], Today, Today, Today.AddDays(40));

        var first = f.Payouts.First();
        Assert.That(first.ExpectedDate, Is.EqualTo(new DateOnly(2026, 12, 14)));
        Assert.That(first.Earned, Is.EqualTo(900));
        Assert.That(first.Status, Is.EqualTo(PayoutStatus.Due), "earned and held by Stripe");
        // Subscription 1 renews on 10 Jan and is available 4 days later; subscription 2 is cancelled
        var renewal = f.Payouts.Single(p => p.Expected > 0);
        Assert.That(renewal.ExpectedDate, Is.EqualTo(new DateOnly(2027, 1, 14)));
        Assert.That(renewal.Expected, Is.EqualTo(720)); // the default 80%: too few renewals to measure
        Assert.That(renewal.Status, Is.EqualTo(PayoutStatus.Accruing));
    }
}
