using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Services.Metrics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AppCharts.Web.Controllers;

public enum Interval { Day, Week, Month }

public enum Basis { Gross, Net }

public enum SeriesMetric { Mrr, Arr, Subscriptions, Customers, Trialing, Arpa }

public record SeriesPoint(DateOnly Date, decimal Value);

public record SeriesDto(Provider? Source, List<SeriesPoint> Points);

public record MovementBucket(DateOnly Date, long New, long Expansion, long Contraction, long Churn, long Reactivation, long Fx,
    long Net, int NewCustomers, int ChurnedCustomers, int ReactivatedCustomers);

/// <summary>
/// One month of <see cref="MetricsController.Monthly"/>, clipped to the requested dates like ChartMogul's export: MRR
/// at the last day, and each movement's amount and distinct customers
/// </summary>
public record MonthlyRow(DateOnly Start, DateOnly End, long Mrr, int Subscriptions, int Customers, long New, int NewCustomers,
    long Expansion, int ExpansionCustomers, long Contraction, int ContractionCustomers, long Churn, int ChurnCustomers,
    long Reactivation, int ReactivationCustomers, long Fx);

public record ChurnBucket(DateOnly Date, int CustomersAtStart, int ChurnedCustomers, decimal? CustomerChurnRate, long MrrAtStart,
    long ChurnMrr, long ContractionMrr, long ExpansionMrr, long ReactivationMrr, decimal? GrossMrrChurnRate, decimal? NetMrrChurnRate);

public enum BreakdownPeriod { ThisMonth, LastMonth, Last30Days, ThisYear, LastYear }

/// <param name="Customers">Distinct customers with this kind of movement in the period</param>
public record BreakdownLine(string Type, int Customers, long Amount);

/// <param name="Scheduled">Subscriptions still paying that are set to cancel (Stripe itself; Apple and Google from the app backend feed), and the MRR they'll take</param>
/// <param name="RetryingCount">Subscriptions whose renewal failed and the store (or Stripe) is still trying to charge, and their MRR</param>
/// <param name="RetryingInChurn">Those of them whose paid period ended in this period, so they're in Churn above until the store collects</param>
/// <param name="RetryingKept">The app keeps them as subscribers until the store gives up (Linked view), so none are in churn</param>
public record BreakdownDto(DateOnly From, DateOnly To, string Currency, List<BreakdownLine> Lines, long Net, int ScheduledCount,
    long Scheduled, int RetryingCount = 0, long Retrying = 0, int RetryingInChurn = 0, long RetryingInChurnMrr = 0,
    bool RetryingKept = false);

/// <param name="FailedSince">When the store first said the renewal failed (null for Stripe, which says past due)</param>
/// <param name="PaidThrough">The day its last paid period ended: from then it counts as churn, unless it's kept until the store gives up
/// (Stripe under ChartMogul rules; everything in the Linked view when the app is set to)</param>
/// <param name="Mrr">What it added to MRR before the renewal failed</param>
/// <param name="InChurn">Counted as churned today: if the store collects, that churn is undone</param>
public record RetryingRow(long SubscriptionId, long CustomerId, string Customer, string? AppUserId, Provider Source, string? Plan,
    DateTime? FailedSince, DateOnly? PaidThrough, long Mrr, bool InChurn);

/// <param name="StoresCovered">Whether Apple and Google are included: their failed renewals come from the app backend's feed</param>
/// <param name="Kept">The app keeps them as subscribers until the store gives up (Linked view only)</param>
public record RetryingDto(DateOnly AsOf, string Currency, int Count, long Mrr, int InChurn, long InChurnMrr, bool StoresCovered,
    List<RetryingRow> Rows, bool Kept = false);

/// <param name="CustomerId">The ledger customer to open (for a linked person, one of their store customers)</param>
/// <param name="Previous">Reactivation: the day they last churned. Churn: the day they came back, if they have</param>
/// <param name="Ends">The day the subscription stops (the end of what was paid for, or of the trial), in the app's time zone</param>
/// <param name="Mrr">What it adds to MRR today, which goes when it ends (0 for a trial)</param>
public record CancellationRow(long SubscriptionId, long CustomerId, string Customer, string? AppUserId, Provider Source, string? Plan,
    bool Trial, DateTime? CancelRequested, DateOnly Ends, long Mrr);

/// <param name="StoresCovered">Whether Apple and Google are included: their cancellations come from the app backend's feed</param>
public record CancellationsDto(DateOnly AsOf, string Currency, int Paying, long Mrr, int Trials, bool StoresCovered,
    List<CancellationRow> Rows);

/// <param name="Subscriptions">Paying today (in today's MRR), set-to-cancel ones included</param>
/// <param name="SetToCancel">Paying today but set to cancel at the end of their period</param>
/// <param name="Trialing">On a free trial today (not yet paying)</param>
/// <param name="Mrr">Today's MRR from this plan</param>
/// <param name="PriceCurrency">The price most of its paying subscriptions last paid, in that payment's own currency (minor units, tax included)</param>
public record PlanRow(Provider Source, string? Product, string? Plan, BillingInterval Interval, int IntervalCount, int Subscriptions,
    int SetToCancel, int Trialing, long Mrr, long MrrPerSubscription, string? PriceCurrency, long? Price, decimal Share);

public record PlansDto(DateOnly AsOf, string Currency, int Subscriptions, int Trialing, long Mrr, List<PlanRow> Plans);

public record BreakdownCustomer(DateOnly Date, string CustomerKey, long? CustomerId, string Label, Provider Source, long Amount,
    DateOnly? Previous, int? GapDays);

/// <param name="SubscriptionsBefore">30 days earlier, for the change</param>
/// <param name="Annual">Paying subscriptions today on a yearly plan (the rest are monthly or shorter)</param>
/// <param name="ChurnedCustomers">Customers whose last subscription on this platform stopped in the last 30 days</param>
/// <param name="CustomersBefore">Customers on this platform 30 days ago, for the churn rate</param>
public record PlatformStats(Provider Source, int Subscriptions, int? SubscriptionsBefore, int Customers, int? CustomersBefore,
    int Trialing, long Mrr, long? MrrBefore, long MrrGross, long MrrNet, int Annual, int NewCustomers, long NewMrr,
    int ChurnedCustomers, long ChurnedMrr, int ReactivatedCustomers);

public record PlatformsDto(DateOnly AsOf, string Currency, List<PlatformStats> Platforms);

public record KpiDto(string Key, decimal Value, decimal? Previous);

/// <summary>
/// Payments the app backend saw the store's notification for that aren't in the store's own data yet: counted, but
/// unconfirmed. Mrr is roughly what they add to today's MRR (each payment over its plan's months).
/// </summary>
public record PendingDto(int Payments, long Mrr, DateTime? Oldest, List<PendingSource> Sources);

public record PendingSource(Provider Source, int Payments, long Mrr);

public record OverviewDto(DateOnly AsOf, string Currency, List<KpiDto> Kpis, DateTime? LastSync, PendingDto? Pending = null);

/// <summary>
/// Reads the derived tables. Money values are minor units of the org's reporting currency (cents). Every endpoint
/// takes mode (chartMogul | linked) and, where money is involved, basis (gross | net).
/// </summary>
[ApiController]
[Route("api/metrics")]
[Authorize]
public class MetricsController(AppDbContext db, ITenantContext tenant, TimeProvider clock) : ControllerBase
{
    /// <summary>
    /// The org and the latest day with metrics: today once today's rebuild has run, otherwise the last day built
    /// (just after midnight, or when a sync failed), so figures never read as zero for want of a row
    /// </summary>
    private async Task<(Organization Org, DateOnly Today)> OrgAsync(MetricsMode mode, CancellationToken ct)
    {
        var org = await db.Organizations.AsNoTracking().SingleAsync(o => o.Id == tenant.OrgId, ct);
        var tz = TimeZoneInfo.FindSystemTimeZoneById(org.TimeZone);
        var today = MetricsEngine.LocalDate(clock.GetUtcNow().UtcDateTime, tz);
        var latest = await db.DailyMetrics.AsNoTracking().Where(d => d.Mode == mode && d.Source == null)
            .MaxAsync(d => (DateOnly?)d.Date, ct);
        return (org, latest != null && latest < today ? latest.Value : today);
    }

    /// <param name="weekStart">The app's first day of the week (Monday or Sunday)</param>
    public static DateOnly BucketStart(DateOnly d, Interval interval, DayOfWeek weekStart = DayOfWeek.Monday) => interval switch
    {
        Interval.Week => d.AddDays(-(((int)d.DayOfWeek - (int)weekStart + 7) % 7)),
        Interval.Month => new DateOnly(d.Year, d.Month, 1),
        _ => d
    };

    private static DateOnly NextBucket(DateOnly start, Interval interval) => interval switch
    {
        Interval.Week => start.AddDays(7),
        Interval.Month => start.AddMonths(1),
        _ => start.AddDays(1)
    };

    private static IEnumerable<(DateOnly Start, DateOnly End)> Buckets(DateOnly from, DateOnly to, Interval interval,
        DayOfWeek weekStart = DayOfWeek.Monday)
    {
        for (var s = BucketStart(from, interval, weekStart); s <= to; s = NextBucket(s, interval))
        {
            yield return (s, NextBucket(s, interval));
        }
    }

    private static decimal Value(DailyMetric? d, SeriesMetric metric, Basis basis)
    {
        if (d == null)
        {
            return 0;
        }

        var mrr = basis == Basis.Net ? d.MrrNet : d.MrrGross;
        return metric switch
        {
            SeriesMetric.Mrr => mrr,
            SeriesMetric.Arr => mrr * 12,
            SeriesMetric.Subscriptions => d.Subscriptions,
            SeriesMetric.Customers => d.Customers,
            SeriesMetric.Trialing => d.Trialing,
            SeriesMetric.Arpa => d.Customers == 0 ? 0 : Math.Round((decimal)mrr / d.Customers),
            _ => 0
        };
    }

    [HttpGet("overview")]
    public async Task<OverviewDto> Overview([FromQuery] MetricsMode mode = MetricsMode.Linked, [FromQuery] Basis basis = Basis.Gross,
        CancellationToken ct = default)
    {
        var (org, today) = await OrgAsync(mode, ct);
        var monthAgo = today.AddDays(-30);
        var days = await db.DailyMetrics.AsNoTracking()
            .Where(d => d.Mode == mode && d.Source == null && (d.Date == today || d.Date == monthAgo))
            .ToListAsync(ct);
        var now = days.FirstOrDefault(d => d.Date == today);
        var then = days.FirstOrDefault(d => d.Date == monthAgo);

        var churn = await ChurnBuckets(mode, basis, BucketStart(today, Interval.Month).AddMonths(-3), BucketStart(today, Interval.Month).AddDays(-1), ct);
        var withRate = churn.Where(c => c.CustomerChurnRate != null).ToList();
        var avgChurn = withRate.Count == 0 ? (decimal?)null : withRate.Average(c => c.CustomerChurnRate!.Value);
        var arpa = Value(now, SeriesMetric.Arpa, basis);
        var lastMonth = churn.LastOrDefault();
        var monthBefore = churn.Count > 1 ? churn[^2] : null;

        var kpis = new List<KpiDto>
        {
            new("mrr", Value(now, SeriesMetric.Mrr, basis), then == null ? null : Value(then, SeriesMetric.Mrr, basis)),
            new("arr", Value(now, SeriesMetric.Arr, basis), then == null ? null : Value(then, SeriesMetric.Arr, basis)),
            new("customers", Value(now, SeriesMetric.Customers, basis), then == null ? null : Value(then, SeriesMetric.Customers, basis)),
            new("subscriptions", Value(now, SeriesMetric.Subscriptions, basis), then == null ? null : Value(then, SeriesMetric.Subscriptions, basis)),
            new("trialing", Value(now, SeriesMetric.Trialing, basis), then == null ? null : Value(then, SeriesMetric.Trialing, basis)),
            new("arpa", arpa, then == null ? null : Value(then, SeriesMetric.Arpa, basis)),
            new("customerChurnRate", lastMonth?.CustomerChurnRate ?? 0, monthBefore?.CustomerChurnRate),
            new("netMrrChurnRate", lastMonth?.NetMrrChurnRate ?? 0, monthBefore?.NetMrrChurnRate),
            new("ltv", avgChurn is > 0 ? Math.Round(arpa / avgChurn.Value) : 0, null)
        };

        // The app backend's feed is read every few minutes: "last sync" means the stores' data
        var lastSync = await db.Connections.AsNoTracking().Where(c => c.Provider != Provider.Backend && c.Provider != Provider.ChartMogul)
            .MaxAsync(c => (DateTime?)c.LastSync, ct);
        return new OverviewDto(today, org.ReportingCurrency, kpis, lastSync, org.CountPendingSales ? await PendingAsync(basis, ct) : null);
    }

    private async Task<PendingDto?> PendingAsync(Basis basis, CancellationToken ct)
    {
        var nowUtc = clock.GetUtcNow().UtcDateTime;
        var rows = await db.Transactions.AsNoTracking()
            .Where(t => t.Provenance == Provenance.BackendHint && t.Type == TransactionType.Payment && t.PeriodEnd > nowUtc)
            .Select(t => new { t.Source, t.Occurred, t.PeriodStart, t.PeriodEnd, t.PlanMonths, t.GrossReporting, t.NetReporting })
            .ToListAsync(ct);
        if (rows.Count == 0)
        {
            return null;
        }

        long Monthly(decimal? months, DateTime? start, DateTime? end, long? amount)
        {
            var m = months is > 0 ? months.Value : start != null && end != null ? Math.Max(0.25m, (decimal)(end.Value - start.Value).TotalDays / 30.44m) : 1;
            return (long)Math.Round((amount ?? 0) / m);
        }

        var values = rows.Select(r => (r.Source, Mrr: Monthly(r.PlanMonths, r.PeriodStart, r.PeriodEnd,
            basis == Basis.Net ? r.NetReporting : r.GrossReporting))).ToList();
        return new PendingDto(rows.Count, values.Sum(v => v.Mrr), rows.Min(r => r.Occurred),
            values.GroupBy(v => v.Source).OrderBy(g => g.Key)
                .Select(g => new PendingSource(g.Key, g.Count(), g.Sum(v => v.Mrr))).ToList());
    }

    [HttpGet("series")]
    public async Task<List<SeriesDto>> Series([FromQuery] SeriesMetric metric = SeriesMetric.Mrr, [FromQuery] DateOnly? from = null,
        [FromQuery] DateOnly? to = null, [FromQuery] Interval interval = Interval.Month, [FromQuery] MetricsMode mode = MetricsMode.Linked,
        [FromQuery] Basis basis = Basis.Gross, [FromQuery] bool bySource = false, CancellationToken ct = default)
    {
        var (org, today) = await OrgAsync(mode, ct);
        var end = to == null || to > today ? today : to.Value;
        var start = from ?? end.AddMonths(-12);
        var rows = await db.DailyMetrics.AsNoTracking()
            .Where(d => d.Mode == mode && d.Date >= start && d.Date <= end && (bySource ? d.Source != null : d.Source == null))
            .ToListAsync(ct);

        return rows.GroupBy(r => r.Source)
            .DefaultIfEmpty()
            .Select(g =>
            {
                var byDate = g?.ToDictionary(r => r.Date) ?? [];
                var points = Buckets(start, end, interval, org.WeekStart).Select(b =>
                {
                    var last = b.End.AddDays(-1) > end ? end : b.End.AddDays(-1);
                    return new SeriesPoint(b.Start, Value(byDate.GetValueOrDefault(last), metric, basis));
                }).ToList();
                return new SeriesDto(g?.Key, points);
            })
            .ToList();
    }

    [HttpGet("movements")]
    public async Task<List<MovementBucket>> Movements([FromQuery] DateOnly? from = null, [FromQuery] DateOnly? to = null,
        [FromQuery] Interval interval = Interval.Month, [FromQuery] MetricsMode mode = MetricsMode.Linked,
        [FromQuery] Basis basis = Basis.Gross, [FromQuery] Provider? source = null, CancellationToken ct = default)
    {
        var (org, today) = await OrgAsync(mode, ct);
        var end = to == null || to > today ? today : to.Value;
        var start = from ?? end.AddMonths(-12);
        var bucketStart = BucketStart(start, interval, org.WeekStart);
        var rows = await db.MrrMovements.AsNoTracking()
            .Where(m => m.Mode == mode && m.Date >= bucketStart && m.Date <= end && (source == null || m.Source == source))
            .ToListAsync(ct);

        return Buckets(start, end, interval, org.WeekStart).Select(b =>
        {
            var inBucket = rows.Where(m => m.Date >= b.Start && m.Date < b.End).ToList();
            long Sum(MovementType t) => inBucket.Where(m => m.Type == t).Sum(m => basis == Basis.Net ? m.DeltaNet : m.DeltaGross);
            int Count(MovementType t) => inBucket.Count(m => m.Type == t);
            var parts = new[] { Sum(MovementType.New), Sum(MovementType.Expansion), Sum(MovementType.Contraction), Sum(MovementType.Churn), Sum(MovementType.Reactivation), Sum(MovementType.Fx) };
            return new MovementBucket(b.Start, parts[0], parts[1], parts[2], parts[3], parts[4], parts[5], parts.Sum(),
                Count(MovementType.New), Count(MovementType.Churn), Count(MovementType.Reactivation));
        }).ToList();
    }

    /// <summary>
    /// Month by month, laid out like ChartMogul's MRR movements export, for the stores given (all when none). The first
    /// and last months are clipped to from and to, as ChartMogul clips them.
    /// </summary>
    [HttpGet("monthly")]
    public async Task<List<MonthlyRow>> Monthly([FromQuery] DateOnly from, [FromQuery] DateOnly? to = null,
        [FromQuery] MetricsMode mode = MetricsMode.ChartMogul, [FromQuery] Basis basis = Basis.Gross,
        [FromQuery(Name = "source")] Provider[]? sources = null, CancellationToken ct = default)
    {
        var (_, today) = await OrgAsync(mode, ct);
        var end = to == null || to > today ? today : to.Value;
        var all = sources == null || sources.Length == 0;
        var picked = sources ?? [];
        var daily = await db.DailyMetrics.AsNoTracking()
            .Where(d => d.Mode == mode && d.Date >= from && d.Date <= end &&
                        (all ? d.Source == null : d.Source != null && picked.Contains(d.Source.Value)))
            .ToListAsync(ct);
        var moves = await db.MrrMovements.AsNoTracking()
            .Where(m => m.Mode == mode && m.Date >= from && m.Date <= end && (all || picked.Contains(m.Source)))
            .ToListAsync(ct);

        return Buckets(from, end, Interval.Month).Select(b =>
        {
            var start = b.Start < from ? from : b.Start;
            var last = b.End.AddDays(-1) > end ? end : b.End.AddDays(-1);
            var day = daily.Where(d => d.Date == last).ToList();
            var inMonth = moves.Where(m => m.Date >= start && m.Date <= last).ToList();
            long Sum(MovementType t) => inMonth.Where(m => m.Type == t).Sum(m => basis == Basis.Net ? m.DeltaNet : m.DeltaGross);
            int People(MovementType t) => inMonth.Where(m => m.Type == t).Select(m => m.CustomerKey).Distinct().Count();
            return new MonthlyRow(start, last, day.Sum(d => basis == Basis.Net ? d.MrrNet : d.MrrGross), day.Sum(d => d.Subscriptions),
                day.Sum(d => d.Customers), Sum(MovementType.New), People(MovementType.New), Sum(MovementType.Expansion),
                People(MovementType.Expansion), Sum(MovementType.Contraction), People(MovementType.Contraction),
                Sum(MovementType.Churn), People(MovementType.Churn), Sum(MovementType.Reactivation), People(MovementType.Reactivation),
                Sum(MovementType.Fx));
        }).ToList();
    }

    /// <summary>MRR movements in a period by kind, like ChartMogul's MRR breakdown, plus cancellations still to come</summary>
    /// <summary>
    /// Subscriptions set to cancel: still paying (and in today's MRR) until their period ends, plus trials set to end
    /// without converting. Stripe says so itself; Apple and Google from the app backend's notifications.
    /// </summary>
    [HttpGet("cancellations")]
    public async Task<CancellationsDto> Cancellations([FromQuery] MetricsMode mode = MetricsMode.Linked, [FromQuery] Basis basis = Basis.Gross,
        CancellationToken ct = default)
    {
        var (org, today) = await OrgAsync(mode, ct);
        var tz = TimeZoneInfo.FindSystemTimeZoneById(org.TimeZone);
        var now = clock.GetUtcNow().UtcDateTime;

        var subs = await db.Subscriptions.AsNoTracking()
            .Where(s => s.Status == SubscriptionStatus.Cancelled ||
                        (s.Status == SubscriptionStatus.Trialing && s.CancelRequested != null && s.TrialEnd > now))
            .Select(s => new
            {
                s.Id, s.CustomerId, s.Source, s.Status, s.Plan, s.Product, s.CancelRequested, s.TrialEnd,
                s.Customer.Email, s.Customer.Name, s.Customer.ExternalId, s.Customer.AppUserId
            })
            .ToListAsync(ct);
        var ids = subs.Select(s => s.Id).ToList();
        var paying = (await db.MrrSegments.AsNoTracking()
                .Where(x => x.Mode == mode && x.Start <= today && x.End > today && ids.Contains(x.SubscriptionId))
                .Select(x => new { x.SubscriptionId, x.End, Mrr = basis == Basis.Net ? x.MrrNet : x.MrrGross })
                .ToListAsync(ct))
            .GroupBy(x => x.SubscriptionId)
            .ToDictionary(g => g.Key, g => (End: g.Max(x => x.End), Mrr: g.Sum(x => x.Mrr)));

        var rows = new List<CancellationRow>();
        foreach (var s in subs)
        {
            var trial = s.Status == SubscriptionStatus.Trialing;
            var customer = s.Email ?? s.Name ?? s.ExternalId;
            if (trial)
            {
                rows.Add(new CancellationRow(s.Id, s.CustomerId, customer, s.AppUserId, s.Source, s.Plan ?? s.Product, true,
                    s.CancelRequested, MetricsEngine.LocalDate(s.TrialEnd!.Value, tz), 0));
            }
            else if (paying.TryGetValue(s.Id, out var p))
            {
                // A cancelled subscription with nothing paid for today has already ended in the metrics
                rows.Add(new CancellationRow(s.Id, s.CustomerId, customer, s.AppUserId, s.Source, s.Plan ?? s.Product, false,
                    s.CancelRequested, p.End, p.Mrr));
            }
        }

        rows = rows.OrderBy(r => r.Ends).ThenByDescending(r => r.Mrr).ThenBy(r => r.SubscriptionId).ToList();
        var storesCovered = await db.Connections.AsNoTracking().AnyAsync(c => c.Provider == Provider.Backend, ct);
        return new CancellationsDto(today, org.ReportingCurrency, rows.Count(r => !r.Trial), rows.Where(r => !r.Trial).Sum(r => r.Mrr),
            rows.Count(r => r.Trial), storesCovered, rows);
    }

    /// <summary>
    /// The plans people are on: every store product and plan with a subscription paying today or on a trial, with its
    /// subscriptions, MRR and price
    /// </summary>
    [HttpGet("plans")]
    public async Task<PlansDto> Plans([FromQuery] MetricsMode mode = MetricsMode.Linked, [FromQuery] Basis basis = Basis.Gross,
        CancellationToken ct = default)
    {
        var (org, today) = await OrgAsync(mode, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var paying = (await db.MrrSegments.AsNoTracking()
                .Where(x => x.Mode == mode && x.Start <= today && x.End > today)
                .Select(x => new { x.SubscriptionId, Mrr = basis == Basis.Net ? x.MrrNet : x.MrrGross })
                .ToListAsync(ct))
            .GroupBy(x => x.SubscriptionId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Mrr));
        var ids = paying.Keys.ToList();
        var subs = await db.Subscriptions.AsNoTracking()
            .Where(s => ids.Contains(s.Id) || (s.Status == SubscriptionStatus.Trialing && s.TrialEnd > now))
            .Select(s => new { s.Id, s.Source, s.Product, s.Plan, s.Interval, s.IntervalCount, s.Status })
            .ToListAsync(ct);
        var prices = (await db.Transactions.AsNoTracking()
                .Where(t => t.SubscriptionId != null && ids.Contains(t.SubscriptionId.Value) && t.Type == TransactionType.Payment && t.Gross > 0)
                .GroupBy(t => t.SubscriptionId!.Value)
                .Select(g => g.OrderByDescending(t => t.Occurred).Select(t => new { t.SubscriptionId, t.Currency, t.Gross }).First())
                .ToListAsync(ct))
            .ToDictionary(p => p.SubscriptionId!.Value, p => (p.Currency, p.Gross));

        var total = paying.Values.Sum();
        var plans = subs
            .GroupBy(s => (s.Source, s.Product, s.Plan, s.Interval, s.IntervalCount))
            .Select(g =>
            {
                var live = g.Where(s => paying.ContainsKey(s.Id)).ToList();
                var mrr = live.Sum(s => paying[s.Id]);
                var price = live.Where(s => prices.ContainsKey(s.Id)).Select(s => prices[s.Id])
                    .GroupBy(p => p).OrderByDescending(p => p.Count()).ThenBy(p => p.Key.Gross).Select(p => ((string, long)?)p.Key)
                    .FirstOrDefault();
                return new PlanRow(g.Key.Source, g.Key.Product, g.Key.Plan, g.Key.Interval, g.Key.IntervalCount, live.Count,
                    live.Count(s => s.Status == SubscriptionStatus.Cancelled), g.Count(s => !paying.ContainsKey(s.Id)), mrr,
                    live.Count == 0 ? 0 : (long)Math.Round((decimal)mrr / live.Count), price?.Item1, price?.Item2,
                    total == 0 ? 0 : Math.Round((decimal)mrr / total, 4));
            })
            .OrderByDescending(p => p.Mrr).ThenByDescending(p => p.Trialing).ThenBy(p => p.Source).ThenBy(p => p.Plan ?? p.Product)
            .ToList();
        return new PlansDto(today, org.ReportingCurrency, plans.Sum(p => p.Subscriptions), plans.Sum(p => p.Trialing), total, plans);
    }

    [HttpGet("breakdown")]
    public async Task<BreakdownDto> Breakdown([FromQuery] BreakdownPeriod period = BreakdownPeriod.ThisMonth,
        [FromQuery] MetricsMode mode = MetricsMode.Linked, [FromQuery] Basis basis = Basis.Gross, [FromQuery] Provider? source = null,
        CancellationToken ct = default)
    {
        var (org, today) = await OrgAsync(mode, ct);
        var (from, to) = Period(period, today);
        var rows = await db.MrrMovements.AsNoTracking()
            .Where(m => m.Mode == mode && m.Date >= from && m.Date <= to && (source == null || m.Source == source))
            .Select(m => new { m.Type, m.CustomerKey, Delta = basis == Basis.Net ? m.DeltaNet : m.DeltaGross })
            .ToListAsync(ct);

        var lines = new[] { MovementType.New, MovementType.Expansion, MovementType.Contraction, MovementType.Churn, MovementType.Reactivation, MovementType.Fx }
            .Select(t =>
            {
                var ofType = rows.Where(r => r.Type == t).ToList();
                return new BreakdownLine(t.ToString(), ofType.Select(r => r.CustomerKey).Distinct().Count(), ofType.Sum(r => r.Delta));
            }).ToList();

        // Cancellations set for the end of a billing period that falls in what's left of this period (as ChartMogul):
        // still paying, so still in today's MRR. None for a period that's over.
        var periodEnd = PeriodEnd(period, today);
        var cancelling = db.Subscriptions.AsNoTracking().Where(x => x.Status == SubscriptionStatus.Cancelled).Select(x => x.Id);
        var scheduled = await db.MrrSegments.AsNoTracking()
            .Where(x => x.Mode == mode && x.Start <= today && x.End > today && x.End <= periodEnd &&
                        (source == null || x.Source == source) && cancelling.Contains(x.SubscriptionId))
            .Select(x => new { x.SubscriptionId, Mrr = basis == Basis.Net ? x.MrrNet : x.MrrGross })
            .ToListAsync(ct);

        var retryingDto = await RetryingAsync(mode, basis, ct);
        var retrying = retryingDto.Rows.Where(r => source == null || r.Source == source).ToList();
        var churnedNow = retrying.Where(r => r.InChurn && r.PaidThrough >= from && r.PaidThrough <= to).ToList();
        return new BreakdownDto(from, to, org.ReportingCurrency, lines, lines.Sum(l => l.Amount),
            scheduled.Select(x => x.SubscriptionId).Distinct().Count(), -scheduled.Sum(x => x.Mrr),
            retrying.Count, retrying.Sum(r => r.Mrr), churnedNow.Count, churnedNow.Sum(r => r.Mrr), retryingDto.Kept);
    }

    /// <summary>
    /// Subscriptions whose renewal failed and are still being retried: Apple's billing retry and Google's grace period
    /// and account hold (from the app backend's feed), and Stripe's past due. By default appcharts counts them as churned
    /// once their paid period ends and undoes it if the store collects; ChartMogul (and appcharts, if the app is set to)
    /// keeps them until the store gives up.
    /// </summary>
    [HttpGet("retrying")]
    public Task<RetryingDto> Retrying([FromQuery] MetricsMode mode = MetricsMode.Linked, [FromQuery] Basis basis = Basis.Gross,
        CancellationToken ct = default) => RetryingAsync(mode, basis, ct);

    private async Task<RetryingDto> RetryingAsync(MetricsMode mode, Basis basis, CancellationToken ct)
    {
        var (org, today) = await OrgAsync(mode, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var feed = new AppCharts.Services.Connectors.Backend.BackendFeed(db);
        var apple = await feed.PaymentRetriesAsync(Provider.Apple, now, ct);
        var google = await feed.PaymentRetriesAsync(Provider.Google, now, ct);
        var appleIds = apple.Keys.ToList();
        var googleIds = google.Keys.ToList();

        var subs = await db.Subscriptions.AsNoTracking()
            // A store subscription in retry reads as ended in the store's data once its period has passed: the feed
            // is what says it's still being retried
            .Where(s => (s.Status == SubscriptionStatus.PastDue && s.Ended == null) ||
                        (s.Source == Provider.Apple && appleIds.Contains(s.ExternalId)) ||
                        (s.Source == Provider.Google && googleIds.Contains(s.ExternalId)))
            .Select(s => new
            {
                s.Id, s.CustomerId, s.Source, s.ExternalId, s.Status, s.Plan, s.Product,
                s.Customer.Email, s.Customer.Name, CustomerExternalId = s.Customer.ExternalId, s.Customer.AppUserId
            })
            .ToListAsync(ct);
        var ids = subs.Select(s => s.Id).ToList();
        var last = (await db.MrrSegments.AsNoTracking()
                .Where(x => x.Mode == mode && ids.Contains(x.SubscriptionId) && x.Start <= today)
                .Select(x => new { x.SubscriptionId, x.Start, x.End, Mrr = basis == Basis.Net ? x.MrrNet : x.MrrGross })
                .ToListAsync(ct))
            .GroupBy(x => x.SubscriptionId)
            .ToDictionary(g => g.Key, g => g.OrderBy(x => x.End).Last());

        // What was paid for: a subscription kept until the store gives up has its MRR stretched past this
        var tz = TimeZoneInfo.FindSystemTimeZoneById(org.TimeZone);
        var paidThrough = (await db.Transactions.AsNoTracking()
                .Where(t => t.SubscriptionId != null && ids.Contains(t.SubscriptionId.Value) && t.Type == TransactionType.Payment &&
                            t.PeriodEnd != null && (t.Verified || (org.CountPendingSales && t.Provenance == Provenance.BackendHint)))
                .GroupBy(t => t.SubscriptionId!.Value)
                .Select(g => new { Id = g.Key, End = g.Max(t => t.PeriodEnd!.Value) })
                .ToListAsync(ct))
            .ToDictionary(x => x.Id, x => MetricsEngine.LocalDate(x.End, tz));

        var rows = subs.Select(s =>
            {
                var segment = last.GetValueOrDefault(s.Id);
                DateTime? failed = s.Source switch
                {
                    Provider.Apple when apple.TryGetValue(s.ExternalId, out var a) => a,
                    Provider.Google when google.TryGetValue(s.ExternalId, out var g) => g,
                    _ => null
                };
                return new RetryingRow(s.Id, s.CustomerId, s.Email ?? s.Name ?? s.CustomerExternalId, s.AppUserId, s.Source, s.Plan ?? s.Product,
                    failed, paidThrough.TryGetValue(s.Id, out var paid) ? paid : segment?.End, segment?.Mrr ?? 0,
                    segment == null || segment.End <= today);
            })
            .OrderBy(r => r.PaidThrough).ThenByDescending(r => r.Mrr).ThenBy(r => r.SubscriptionId)
            .ToList();
        var inChurn = rows.Where(r => r.InChurn).ToList();
        var storesCovered = await db.Connections.AsNoTracking().AnyAsync(c => c.Provider == Provider.Backend, ct);
        return new RetryingDto(today, org.ReportingCurrency, rows.Count, rows.Sum(r => r.Mrr), inChurn.Count, inChurn.Sum(r => r.Mrr),
            storesCovered, rows, mode == MetricsMode.Linked && org.PaymentRetryChurn == PaymentRetryChurn.StoreGivesUp);
    }

    /// <summary>
    /// The customers behind one line of the breakdown. For a reactivation, when they last churned; for a churn, when
    /// they came back, if they have. A short gap usually means a renewal that went through late, not a real return.
    /// </summary>
    [HttpGet("breakdown/customers")]
    public async Task<List<BreakdownCustomer>> BreakdownCustomers([FromQuery] MovementType type,
        [FromQuery] BreakdownPeriod period = BreakdownPeriod.ThisMonth, [FromQuery] MetricsMode mode = MetricsMode.Linked,
        [FromQuery] Basis basis = Basis.Gross, [FromQuery] Provider? source = null, CancellationToken ct = default)
    {
        var (_, today) = await OrgAsync(mode, ct);
        var (from, to) = Period(period, today);
        var rows = await db.MrrMovements.AsNoTracking()
            .Where(m => m.Mode == mode && m.Type == type && m.Date >= from && m.Date <= to && (source == null || m.Source == source))
            .OrderBy(m => m.Date).ThenBy(m => m.CustomerKey)
            .ToListAsync(ct);
        var keys = rows.Select(r => r.CustomerKey).Distinct().ToList();

        // The other half of a churn and return
        var pairType = type == MovementType.Reactivation ? MovementType.Churn : MovementType.Reactivation;
        var pairs = type is MovementType.Reactivation or MovementType.Churn
            ? (await db.MrrMovements.AsNoTracking()
                .Where(m => m.Mode == mode && m.Type == pairType && keys.Contains(m.CustomerKey))
                .Select(m => new { m.CustomerKey, m.Date }).ToListAsync(ct))
                .ToLookup(m => m.CustomerKey, m => m.Date)
            : null;

        // Customer key: "user:<app user id>" or "<source>:<customer id>"
        var appUserIds = keys.Where(k => k.StartsWith("user:", StringComparison.Ordinal)).Select(k => k["user:".Length..]).ToList();
        var ids = keys.Select(k => k.Split(':')).Where(p => p[0] != "nav" && long.TryParse(p[1], out _)).Select(p => long.Parse(p[1])).ToList();
        var customers = await db.Customers.AsNoTracking()
            .Where(c => ids.Contains(c.Id) || (c.AppUserId != null && appUserIds.Contains(c.AppUserId)))
            .Select(c => new { c.Id, c.Email, c.Name, c.ExternalId, c.AppUserId, c.Source })
            .ToListAsync(ct);

        return rows.Select(r =>
        {
            var c = r.CustomerKey.StartsWith("user:", StringComparison.Ordinal)
                ? customers.Where(x => x.AppUserId == r.CustomerKey["user:".Length..]).OrderBy(x => x.Source == r.Source ? 0 : 1).FirstOrDefault()
                : customers.FirstOrDefault(x => r.CustomerKey == $"{x.Source.ToString().ToLowerInvariant()}:{x.Id}");
            var label = c == null
                ? r.CustomerKey
                : c.Email ?? c.Name ?? (c.AppUserId != null ? $"User {c.AppUserId}" : c.ExternalId);
            DateOnly? previous = null;
            if (pairs != null)
            {
                var dates = pairs[r.CustomerKey];
                previous = type == MovementType.Reactivation
                    ? dates.Where(d => d < r.Date).Select(d => (DateOnly?)d).Max()
                    : dates.Where(d => d > r.Date).Select(d => (DateOnly?)d).Min();
            }

            return new BreakdownCustomer(r.Date, r.CustomerKey, c?.Id, label, r.Source, basis == Basis.Net ? r.DeltaNet : r.DeltaGross,
                previous, previous == null ? null : Math.Abs(r.Date.DayNumber - previous.Value.DayNumber));
        }).ToList();
    }

    private static DateOnly PeriodEnd(BreakdownPeriod period, DateOnly today) => period switch
    {
        BreakdownPeriod.ThisMonth => new DateOnly(today.Year, today.Month, 1).AddMonths(1).AddDays(-1),
        BreakdownPeriod.ThisYear => new DateOnly(today.Year, 12, 31),
        _ => today
    };

    public static (DateOnly From, DateOnly To) Period(BreakdownPeriod period, DateOnly today)
    {
        var month = new DateOnly(today.Year, today.Month, 1);
        return period switch
        {
            BreakdownPeriod.LastMonth => (month.AddMonths(-1), month.AddDays(-1)),
            BreakdownPeriod.Last30Days => (today.AddDays(-29), today),
            BreakdownPeriod.ThisYear => (new DateOnly(today.Year, 1, 1), today),
            BreakdownPeriod.LastYear => (new DateOnly(today.Year - 1, 1, 1), new DateOnly(today.Year - 1, 12, 31)),
            _ => (month, today)
        };
    }

    /// <summary>
    /// Each platform today, with 30 days ago for comparison and its new, churned and returning customers over those
    /// 30 days. In linked mode, someone on two platforms counts on each.
    /// </summary>
    [HttpGet("platforms")]
    public async Task<PlatformsDto> Platforms([FromQuery] MetricsMode mode = MetricsMode.Linked, [FromQuery] Basis basis = Basis.Gross,
        CancellationToken ct = default)
    {
        var (org, today) = await OrgAsync(mode, ct);
        var before = today.AddDays(-30);
        var days = await db.DailyMetrics.AsNoTracking()
            .Where(d => d.Mode == mode && d.Source != null && (d.Date == today || d.Date == before))
            .ToListAsync(ct);
        var moves = await db.MrrMovements.AsNoTracking()
            .Where(m => m.Mode == mode && m.Date > before && m.Date <= today)
            .Select(m => new { m.Source, m.Type, m.CustomerKey, Delta = basis == Basis.Net ? m.DeltaNet : m.DeltaGross })
            .ToListAsync(ct);

        // Plan mix from the subscriptions paying today
        var live = await db.MrrSegments.AsNoTracking()
            .Where(x => x.Mode == mode && x.Start <= today && x.End > today)
            .Join(db.Subscriptions.AsNoTracking(), x => x.SubscriptionId, s => s.Id, (x, s) => new { x.Source, x.SubscriptionId, s.Interval })
            .Distinct()
            .ToListAsync(ct);

        var platforms = new[] { Provider.Stripe, Provider.Apple, Provider.Google }
            .Select(source =>
            {
                var now = days.FirstOrDefault(d => d.Source == source && d.Date == today);
                var then = days.FirstOrDefault(d => d.Source == source && d.Date == before);
                var mine = moves.Where(m => m.Source == source).ToList();
                int Count(MovementType t) => mine.Where(m => m.Type == t).Select(m => m.CustomerKey).Distinct().Count();
                long Sum(MovementType t) => mine.Where(m => m.Type == t).Sum(m => m.Delta);
                long? Mrr(DailyMetric? d) => d == null ? null : basis == Basis.Net ? d.MrrNet : d.MrrGross;
                return new PlatformStats(source, now?.Subscriptions ?? 0, then?.Subscriptions, now?.Customers ?? 0, then?.Customers,
                    now?.Trialing ?? 0, Mrr(now) ?? 0, Mrr(then), now?.MrrGross ?? 0, now?.MrrNet ?? 0,
                    live.Count(x => x.Source == source && x.Interval == BillingInterval.Year),
                    Count(MovementType.New), Sum(MovementType.New), Count(MovementType.Churn), Sum(MovementType.Churn),
                    Count(MovementType.Reactivation));
            })
            .Where(p => p.Subscriptions > 0 || p.SubscriptionsBefore > 0 || p.Trialing > 0)
            .ToList();

        return new PlatformsDto(today, org.ReportingCurrency, platforms);
    }

    [HttpGet("churn")]
    public async Task<List<ChurnBucket>> Churn([FromQuery] DateOnly? from = null, [FromQuery] DateOnly? to = null,
        [FromQuery] MetricsMode mode = MetricsMode.Linked, [FromQuery] Basis basis = Basis.Gross, CancellationToken ct = default)
    {
        var (_, today) = await OrgAsync(mode, ct);
        var end = to == null || to > today ? today : to.Value;
        return await ChurnBuckets(mode, basis, from ?? end.AddMonths(-12), end, ct);
    }

    /// <summary>
    /// Monthly churn, as ChartMogul defines it: customer churn = customers lost in the month / customers at its start;
    /// net MRR churn = (churn + contraction − expansion − reactivation) / MRR at its start. Exchange-rate moves are
    /// left out of both.
    /// </summary>
    private async Task<List<ChurnBucket>> ChurnBuckets(MetricsMode mode, Basis basis, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var buckets = Buckets(from, to, Interval.Month).ToList();
        if (buckets.Count == 0)
        {
            return [];
        }

        var startDays = buckets.Select(b => b.Start.AddDays(-1)).ToList();
        var first = buckets[0].Start;
        var days = await db.DailyMetrics.AsNoTracking()
            .Where(d => d.Mode == mode && d.Source == null && startDays.Contains(d.Date))
            .ToDictionaryAsync(d => d.Date, ct);
        var moves = await db.MrrMovements.AsNoTracking()
            .Where(m => m.Mode == mode && m.Date >= first && m.Date <= to)
            .ToListAsync(ct);

        return buckets.Select(b =>
        {
            var atStart = days.GetValueOrDefault(b.Start.AddDays(-1));
            var customers = atStart?.Customers ?? 0;
            var mrr = atStart == null ? 0 : basis == Basis.Net ? atStart.MrrNet : atStart.MrrGross;
            var inMonth = moves.Where(m => m.Date >= b.Start && m.Date < b.End).ToList();
            long Abs(MovementType t) => Math.Abs(inMonth.Where(m => m.Type == t).Sum(m => basis == Basis.Net ? m.DeltaNet : m.DeltaGross));
            var churned = inMonth.Count(m => m.Type == MovementType.Churn);
            var churnMrr = Abs(MovementType.Churn);
            var contraction = Abs(MovementType.Contraction);
            var expansion = Abs(MovementType.Expansion);
            var reactivation = Abs(MovementType.Reactivation);
            return new ChurnBucket(b.Start, customers, churned,
                customers == 0 ? null : Math.Round((decimal)churned / customers, 4),
                mrr, churnMrr, contraction, expansion, reactivation,
                mrr == 0 ? null : Math.Round((decimal)(churnMrr + contraction) / mrr, 4),
                mrr == 0 ? null : Math.Round((decimal)(churnMrr + contraction - expansion - reactivation) / mrr, 4));
        }).ToList();
    }
}
