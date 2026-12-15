using AppCharts.Model;

namespace AppCharts.Services.Payouts;

/// <summary>A ledger transaction as the forecaster needs it. Net is in the reporting currency.</summary>
public record PayoutTransaction(
    Provider Source,
    long? SubscriptionId,
    TransactionType Type,
    DateTime Occurred,
    DateTime? PeriodStart,
    DateTime? PeriodEnd,
    long? Net,
    bool NetEstimated,
    DateTime? AvailableOn);

public record PayoutSubscription(long Id, Provider Source, SubscriptionStatus Status);

public enum PayoutStatus
{
    /// <summary>Its expected date has passed: it should be in the bank</summary>
    Paid,

    /// <summary>The period is over; the payout is still to come</summary>
    Due,

    /// <summary>The period isn't over: part earned, part expected renewals</summary>
    Accruing
}

/// <param name="Earned">Net already earned in the period (refunds taken off)</param>
/// <param name="Expected">Renewals still due in the period, weighted by how often they renew</param>
/// <param name="NetEstimated">Some of the net is an estimate (Apple from its payout ratio, Google before its earnings report)</param>
public record Payout(
    Provider Source,
    string Label,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    DateOnly ExpectedDate,
    long Earned,
    long Expected,
    int Transactions,
    int ExpectedRenewals,
    PayoutStatus Status,
    bool NetEstimated)
{
    public long Total => Earned + Expected;
}

/// <param name="RenewalRates">Per platform and plan length (annual or not): the share of due renewals that went through</param>
public record PayoutForecast(List<Payout> Payouts, Dictionary<string, decimal> RenewalRates, int MissingFx);

/// <summary>
/// Predicts each store's payouts from the ledger.
///
/// - Apple pays each Apple fiscal month (Sunday to Saturday, 5-4-4 weeks a quarter from the start of October) about 33
///   days after it ends, and always within 45. Sales count in the fiscal month of their Pacific Time date.
/// - Google pays a calendar month's earnings (Pacific Time) around the 15th of the next month.
/// - Stripe pays out each day what became available that day (its balance transaction's available_on): Stripe's
///   default daily schedule.
///
/// A payout whose period isn't over is what's been earned so far plus the renewals due before the period ends, each at
/// its last net amount × how often that platform's renewals of that plan length went through over the past year.
/// </summary>
public static class PayoutForecaster
{
    public const int AppleDaysAfterPeriod = 33;
    public const int GooglePayoutDay = 15;
    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    public static PayoutForecast Forecast(IReadOnlyList<PayoutTransaction> transactions, IReadOnlyList<PayoutSubscription> subscriptions,
        DateOnly today, DateOnly showFrom, DateOnly showTo)
    {
        var now = today.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var rates = RenewalRates(transactions, now);
        var stripeDelay = StripeDelay(transactions);
        var buckets = new Dictionary<(Provider, DateOnly), Bucket>();
        var missingFx = 0;

        Bucket For(Provider source, DateTime occurred, DateTime? availableOn)
        {
            var (start, end, pay, label) = Period(source, occurred, availableOn, stripeDelay);
            if (!buckets.TryGetValue((source, start), out var b))
            {
                b = new Bucket(source, label, start, end, pay);
                buckets[(source, start)] = b;
            }

            return b;
        }

        // Earned
        foreach (var t in transactions)
        {
            if (t.Net == null)
            {
                missingFx++;
                continue;
            }

            var b = For(t.Source, t.Occurred, t.AvailableOn);
            b.Earned += t.Net.Value;
            b.Transactions++;
            b.Estimated |= t.NetEstimated;
        }

        // Expected renewals: each live subscription's next periods, from its last payment, up to the horizon
        var horizon = showTo.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var live = subscriptions.Where(s => s.Status is SubscriptionStatus.Active or SubscriptionStatus.PastDue)
            .ToDictionary(s => s.Id);
        var lastPayments = transactions
            .Where(t => t.Type == TransactionType.Payment && t.SubscriptionId != null && live.ContainsKey(t.SubscriptionId.Value) &&
                        t.PeriodStart != null && t.PeriodEnd > t.PeriodStart && t.Net > 0)
            .GroupBy(t => t.SubscriptionId!.Value)
            .Select(g => g.MaxBy(t => t.PeriodEnd)!);
        foreach (var last in lastPayments)
        {
            var length = last.PeriodEnd!.Value - last.PeriodStart!.Value;
            var rate = Rate(rates, last.Source, length);
            var weight = 1m;
            for (var due = last.PeriodEnd.Value; due <= horizon; due += length)
            {
                weight *= rate;
                if (due < now)
                {
                    continue; // overdue: Apple may still retry it, but it isn't counted on
                }

                var b = For(last.Source, due, last.Source == Provider.Stripe ? due + stripeDelay : null);
                b.Expected += (long)Math.Round(last.Net!.Value * weight);
                b.ExpectedRenewals++;
                b.Estimated |= last.NetEstimated;
            }
        }

        var payouts = buckets.Values
            .Where(b => b.Pay >= showFrom && b.Pay <= showTo)
            .Select(b => new Payout(b.Source, b.Label, b.Start, b.End, b.Pay, b.Earned, b.End >= today ? b.Expected : 0,
                b.Transactions, b.End >= today ? b.ExpectedRenewals : 0,
                Status(b, today), b.Estimated))
            .OrderBy(p => p.ExpectedDate).ThenBy(p => p.Source)
            .ToList();

        return new PayoutForecast(payouts, rates.ToDictionary(r => $"{r.Key.Source.ToString().ToLowerInvariant()}:{(r.Key.Annual ? "annual" : "shorter")}",
            r => Math.Round(r.Value, 3)), missingFx);
    }

    /// <summary>
    /// Stripe's day "period" is when the money becomes available: it's due once earned, and accruing only for renewals
    /// still to be charged
    /// </summary>
    private static PayoutStatus Status(Bucket b, DateOnly today) =>
        b.Pay < today ? PayoutStatus.Paid
        : b.Source == Provider.Stripe ? b.ExpectedRenewals > 0 ? PayoutStatus.Accruing : PayoutStatus.Due
        : b.End < today ? PayoutStatus.Due : PayoutStatus.Accruing;

    private sealed class Bucket(Provider source, string label, DateOnly start, DateOnly end, DateOnly pay)
    {
        public Provider Source { get; } = source;
        public string Label { get; } = label;
        public DateOnly Start { get; } = start;
        public DateOnly End { get; } = end;
        public DateOnly Pay { get; } = pay;
        public long Earned { get; set; }
        public long Expected { get; set; }
        public int Transactions { get; set; }
        public int ExpectedRenewals { get; set; }
        public bool Estimated { get; set; }
    }

    /// <summary>The period a transaction is paid out in: (first day, last day, expected payout date, label)</summary>
    public static (DateOnly Start, DateOnly End, DateOnly Pay, string Label) Period(Provider source, DateTime occurred,
        DateTime? availableOn, TimeSpan stripeDelay)
    {
        switch (source)
        {
            case Provider.Apple:
            {
                var (start, end, month) = AppleFiscalMonth(PacificDate(occurred));
                return (start, end, end.AddDays(AppleDaysAfterPeriod), $"Fiscal {month:MMMM yyyy}");
            }
            case Provider.Google:
            {
                var day = PacificDate(occurred);
                var start = new DateOnly(day.Year, day.Month, 1);
                var end = start.AddMonths(1).AddDays(-1);
                return (start, end, start.AddMonths(1).AddDays(GooglePayoutDay - 1), $"{start:MMMM yyyy}");
            }
            default:
            {
                var day = DateOnly.FromDateTime(availableOn ?? occurred + stripeDelay);
                return (day, day, day, "Available " + day.ToString("d MMM yyyy"));
            }
        }
    }

    private static DateOnly PacificDate(DateTime utc) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Pacific));

    /// <summary>Apple's fiscal year ends on the last Saturday of September</summary>
    private static DateOnly FiscalYearEnd(int year)
    {
        var d = new DateOnly(year, 9, 30);
        while (d.DayOfWeek != DayOfWeek.Saturday)
        {
            d = d.AddDays(-1);
        }

        return d;
    }

    /// <summary>
    /// The Apple fiscal month a day falls in: months of 5, 4 and 4 weeks each quarter from the Sunday after the last
    /// Saturday of September, with September running to the year's last Saturday. Month is named by its calendar month.
    /// </summary>
    public static (DateOnly Start, DateOnly End, DateOnly Month) AppleFiscalMonth(DateOnly day)
    {
        var fiscalYear = day > FiscalYearEnd(day.Year) ? day.Year + 1 : day.Year;
        var start = FiscalYearEnd(fiscalYear - 1).AddDays(1);
        var yearEnd = FiscalYearEnd(fiscalYear);
        int[] weeks = [5, 4, 4, 5, 4, 4, 5, 4, 4, 5, 4, 4];
        for (var i = 0; i < 12; i++)
        {
            var end = i == 11 ? yearEnd : start.AddDays(weeks[i] * 7 - 1);
            var month = new DateOnly(fiscalYear - 1, 10, 1).AddMonths(i);
            if (day <= end)
            {
                return (start, end, month);
            }

            start = end.AddDays(1);
        }

        throw new InvalidOperationException("Unreachable: the year's last month ends at the year end");
    }

    /// <summary>
    /// Share of renewals that went through, per platform and annual or shorter plans: payments whose period ended
    /// between a year and 60 days ago (long enough for Apple's retries), and whether the subscription paid again
    /// within 60 days of that.
    /// </summary>
    private static Dictionary<(Provider Source, bool Annual), decimal> RenewalRates(IReadOnlyList<PayoutTransaction> transactions,
        DateTime now)
    {
        var bySub = transactions.Where(t => t.Type == TransactionType.Payment && t.SubscriptionId != null && t.PeriodStart != null &&
                                            t.PeriodEnd > t.PeriodStart)
            .GroupBy(t => t.SubscriptionId!.Value)
            .ToDictionary(g => g.Key, g => g.OrderBy(t => t.PeriodStart).ToList());
        var counts = new Dictionary<(Provider, bool), (int Due, int Renewed)>();
        foreach (var payments in bySub.Values)
        {
            foreach (var p in payments.Where(p => p.PeriodEnd >= now.AddDays(-365) && p.PeriodEnd <= now.AddDays(-60)))
            {
                var key = (p.Source, IsAnnual(p.PeriodEnd!.Value - p.PeriodStart!.Value));
                var renewed = payments.Any(n => n.Occurred > p.Occurred && n.Occurred >= p.PeriodEnd!.Value.AddDays(-5) &&
                                                n.Occurred <= p.PeriodEnd.Value.AddDays(60));
                var c = counts.GetValueOrDefault(key);
                counts[key] = (c.Due + 1, c.Renewed + (renewed ? 1 : 0));
            }
        }

        return counts.Where(c => c.Value.Due >= 10).ToDictionary(c => c.Key, c => (decimal)c.Value.Renewed / c.Value.Due);
    }

    private static bool IsAnnual(TimeSpan length) => length.TotalDays > 250;

    /// <summary>When too few renewals were due to measure: a typical share for subscription apps</summary>
    private const decimal DefaultRenewalRate = 0.8m;

    private static decimal Rate(Dictionary<(Provider Source, bool Annual), decimal> rates, Provider source, TimeSpan length) =>
        rates.TryGetValue((source, IsAnnual(length)), out var r) ? r : DefaultRenewalRate;

    /// <summary>How long Stripe usually holds a payment before it's available (median), for renewals still to come</summary>
    private static TimeSpan StripeDelay(IReadOnlyList<PayoutTransaction> transactions)
    {
        var delays = transactions.Where(t => t.Source == Provider.Stripe && t.AvailableOn != null && t.Net > 0)
            .Select(t => t.AvailableOn!.Value - t.Occurred).Order().ToList();
        return delays.Count == 0 ? TimeSpan.FromDays(4) : delays[delays.Count / 2];
    }
}
