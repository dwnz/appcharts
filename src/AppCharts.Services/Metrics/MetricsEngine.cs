using AppCharts.Model;

namespace AppCharts.Services.Metrics;

public record EngineSubscription(
    long Id,
    long CustomerId,
    string CustomerKey,
    Provider Source,
    BillingInterval Interval,
    int IntervalCount,
    SubscriptionStatus Status,
    DateTime Started,
    DateTime? TrialStart,
    DateTime? TrialEnd,
    DateTime? Ended);

public record EngineTransaction(
    long? SubscriptionId,
    TransactionType Type,
    DateTime Occurred,
    DateTime? PeriodStart,
    DateTime? PeriodEnd,
    string Currency,
    long Gross,
    long? GrossReporting,
    long? NetReporting,
    string ExternalId,
    string? GroupId,
    string? RefundOf,
    bool IsFullRefund,
    bool Verified,
    decimal? PlanMonths = null,
    bool IsProration = false);

/// <summary>One stretch of a store retrying a failed renewal: until it collected or gave up (null: still retrying)</summary>
public record RetryRun(DateTime Failed, DateTime? Settled);

/// <param name="RefundRemovesMrr">Linked mode: a full refund or chargeback removes MRR from its date</param>
/// <param name="RenewalGraceDays">How long after a period ends an active subscription's renewal is still treated as pending</param>
/// <param name="KeepWhileRetrying">Keep a subscription's MRR while its renewal is being retried, until the store gives up:
/// Stripe while past due, Apple and Google through <paramref name="Retries"/></param>
/// <param name="Retries">Apple and Google retry runs by subscription id, from the app backend's feed</param>
public record EngineOptions(MetricsMode Mode, DateOnly Today, TimeZoneInfo TimeZone, bool RefundRemovesMrr = true,
    int RenewalGraceDays = MetricsEngine.DefaultRenewalGraceDays, bool KeepWhileRetrying = false,
    IReadOnlyDictionary<long, IReadOnlyList<RetryRun>>? Retries = null);

public record Segment(
    long SubscriptionId,
    string CustomerKey,
    Provider Source,
    DateOnly Start,
    DateOnly End,
    long MrrGross,
    long MrrNet,
    string NativeKey);

public record Movement(DateOnly Date, string CustomerKey, MovementType Type, long DeltaGross, long DeltaNet, Provider Source);

public record DayMetric(DateOnly Date, Provider? Source, long MrrGross, long MrrNet, int Subscriptions, int Customers, int Trialing);

public record EngineResult(IReadOnlyList<Segment> Segments, IReadOnlyList<Movement> Movements, IReadOnlyList<DayMetric> Days);

/// <summary>
/// Turns the ledger into MRR. Pure: no database, no clock (Today comes in through the options), so it can be tested
/// against hand-worked examples and rerun from scratch after every sync.
///
/// Rules (see the plan for why):
/// - A subscription contributes MRR for each verified payment's service period, normalised to a month
///   (annual / 12, weekly × 52 / 12) using that payment's own plan. Payments starting the same day add up
///   (several items). A proration is scaled to a full period's price. Trials and zero-price periods contribute nothing.
/// - An active subscription whose period ended in the last few days is kept live through today: its renewal is due
///   but not imported yet.
/// - MRR is converted at the payment's date (GrossReporting), so it doesn't wobble mid-period.
/// - An ended subscription stops at its end date, even mid-period (immediate cancellation).
/// - ChartMogul mode: refunds never remove MRR, and a past-due subscription keeps its last MRR until it ends.
/// - Linked mode: a full refund removes MRR from the refund date (switchable); a partial refund never does. A renewal
///   the store is retrying churns when the paid period ends, or (switchable) stays until the store gives up.
/// - Days are calendar days in the org's time zone. A segment covers [Start, End).
/// - Movements are per customer and per day, so a same-day plan switch is expansion or contraction, not churn + new.
/// </summary>
public static class MetricsEngine
{
    public static EngineResult Run(
        IReadOnlyCollection<EngineSubscription> subscriptions,
        IReadOnlyCollection<EngineTransaction> transactions,
        EngineOptions options)
    {
        var bySub = transactions
            .Where(t => t.Verified && t.SubscriptionId != null)
            .GroupBy(t => t.SubscriptionId!.Value)
            .ToDictionary(g => g.Key, g => g.ToList());

        var segments = new List<Segment>();
        foreach (var sub in subscriptions)
        {
            segments.AddRange(BuildSegments(sub, bySub.GetValueOrDefault(sub.Id) ?? [], options));
        }

        var movements = BuildMovements(segments, options.Today);
        var days = BuildDays(segments, subscriptions, options);
        return new EngineResult(segments, movements, days);
    }

    /// <summary>How many months one billing period lasts</summary>
    public static decimal Months(BillingInterval interval, int count)
    {
        count = Math.Max(count, 1);
        return interval switch
        {
            BillingInterval.Day => count * 12m / 365m,
            BillingInterval.Week => count * 12m / 52m,
            BillingInterval.Month => count,
            BillingInterval.Year => count * 12m,
            _ => count
        };
    }

    public static DateOnly LocalDate(DateTime utc, TimeZoneInfo tz)
    {
        var u = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(u, tz));
    }

    /// <summary>
    /// How many months a payment's plan lasts: from the price that was charged when known, otherwise from the length
    /// of a full period, otherwise the subscription's current plan. A subscription can change plan, so its current
    /// interval can't be used for old payments.
    /// </summary>
    public static decimal PaymentMonths(EngineTransaction p, EngineSubscription sub)
    {
        if (p.PlanMonths is > 0)
        {
            return p.PlanMonths.Value;
        }

        if (!p.IsProration && p.PeriodStart != null && p.PeriodEnd != null)
        {
            var days = (p.PeriodEnd.Value - p.PeriodStart.Value).TotalDays;
            decimal? fromLength = days switch
            {
                >= 6 and <= 8 => 12m / 52m,
                >= 27 and <= 32 => 1,
                >= 58 and <= 63 => 2,
                >= 88 and <= 93 => 3,
                >= 180 and <= 186 => 6,
                >= 360 and <= 370 => 12,
                >= 725 and <= 735 => 24,
                _ => null
            };
            if (fromLength != null)
            {
                return fromLength.Value;
            }
        }

        return Months(sub.Interval, sub.IntervalCount);
    }

    private const decimal DaysPerMonth = 365.25m / 12m;

    /// <summary>
    /// A payment's amount as a monthly amount. A proration pays for part of a period at the new price, so it's
    /// scaled up to what a full period would cost before dividing.
    /// </summary>
    private static long Monthly(long amount, EngineTransaction p, decimal months, IEnumerable<EngineTransaction> all)
    {
        var full = (decimal)amount;
        if (p.IsProration && p.PeriodStart != null && p.PeriodEnd != null)
        {
            var days = (decimal)(p.PeriodEnd.Value - p.PeriodStart.Value).TotalDays;

            // Stripe prorates against the period being changed, which ends when the proration does: use its length
            // when we have it, so the scaled price matches the next full renewal exactly
            var period = all.FirstOrDefault(t => t.Type == TransactionType.Payment && !t.IsProration &&
                                                 t.PeriodStart < p.PeriodStart && t.PeriodEnd != null &&
                                                 Math.Abs((t.PeriodEnd.Value - p.PeriodEnd.Value).TotalHours) < 1);
            var fullDays = period != null
                ? (decimal)(period.PeriodEnd!.Value - period.PeriodStart!.Value).TotalDays
                : months * DaysPerMonth;
            if (days > 0 && days < fullDays)
            {
                full = amount * fullDays / days;
            }
        }

        return (long)Math.Round(full / months, MidpointRounding.AwayFromZero);
    }

    private static List<Segment> BuildSegments(EngineSubscription sub, List<EngineTransaction> txs, EngineOptions o)
    {
        // Payments that start the same day are one period: a subscription with several items, or a proration
        // invoiced alongside the new plan. They add up.
        var groups = txs
            .Where(t => t.Type == TransactionType.Payment && t.PeriodStart != null && t.PeriodEnd != null &&
                        t.GrossReporting is > 0)
            .GroupBy(t => LocalDate(t.PeriodStart!.Value, o.TimeZone))
            .OrderBy(g => g.Key)
            .ToList();

        var result = new List<(Segment Segment, List<EngineTransaction> Txs)>();
        foreach (var group in groups)
        {
            var payments = group.ToList();
            var start = group.Key;
            var end = payments.Max(p => LocalDate(p.PeriodEnd!.Value, o.TimeZone));
            if (end <= start)
            {
                continue;
            }

            long gross = 0, net = 0;
            var native = new List<string>();
            foreach (var p in payments)
            {
                var months = PaymentMonths(p, sub);
                gross += Monthly(p.GrossReporting!.Value, p, months, txs);
                net += Monthly(p.NetReporting ?? p.GrossReporting.Value, p, months, txs);
                native.Add($"{p.Currency}:{p.Gross}/{months:0.####}{(p.IsProration ? "p" : "")}");
            }

            // A later period replaces what's left of an earlier one (plan change part-way through a period)
            for (var i = 0; i < result.Count; i++)
            {
                if (result[i].Segment.End > start)
                {
                    result[i] = (result[i].Segment with { End = start }, result[i].Txs);
                }
            }

            result.Add((new Segment(sub.Id, sub.CustomerKey, sub.Source, start, end, gross, net,
                string.Join("+", native.Order())), payments));
        }

        result.RemoveAll(r => r.Segment.End <= r.Segment.Start);

        // Refunds: only the refund that completes a full refund removes MRR, from its date
        if (o.Mode == MetricsMode.Linked && o.RefundRemovesMrr)
        {
            foreach (var refund in txs.Where(t => t.Type is TransactionType.Refund or TransactionType.Chargeback &&
                                                   (t.IsFullRefund || t.Type == TransactionType.Chargeback) &&
                                                   t.RefundOf != null))
            {
                var on = LocalDate(refund.Occurred, o.TimeZone);
                for (var i = 0; i < result.Count; i++)
                {
                    var (seg, segTxs) = result[i];
                    if (!segTxs.Any(tx => tx.ExternalId == refund.RefundOf || tx.GroupId == refund.RefundOf))
                    {
                        continue;
                    }

                    var cut = on < seg.Start ? seg.Start : on;
                    if (cut < seg.End)
                    {
                        result[i] = (seg with { End = cut }, segTxs);
                    }
                }
            }

            result.RemoveAll(r => r.Segment.End <= r.Segment.Start);
        }

        var segments = result.Select(r => r.Segment).OrderBy(s => s.Start).ToList();

        if (segments.Count > 0)
        {
            var last = segments[^1];
            DateOnly? keepUntil = null;
            if ((o.Mode == MetricsMode.ChartMogul || o.KeepWhileRetrying) && sub.Source == Provider.Stripe)
            {
                // ChartMogul keeps a past-due subscription's MRR until it's cancelled (Stripe cancels it once its
                // retries run out), and so does the Linked view when set to keep subscriptions until the store gives up
                keepUntil = sub.Ended != null
                    ? LocalDate(sub.Ended.Value, o.TimeZone)
                    : sub.Status == SubscriptionStatus.PastDue
                        ? o.Today.AddDays(1)
                        : null;
            }

            // The store says it's still active and its period has just ended: the renewal is due but not in the
            // ledger yet (it's charged later in the day, or after this sync). Keep it live through today rather
            // than reporting churn that tomorrow's sync would undo. Only recently ended periods count, so a
            // subscription the store forgot to update doesn't stay live for ever.
            if (sub.Status == SubscriptionStatus.Active && sub.Ended == null && last.End <= o.Today &&
                last.End >= o.Today.AddDays(-o.RenewalGraceDays))
            {
                keepUntil = keepUntil == null || keepUntil < o.Today.AddDays(1) ? o.Today.AddDays(1) : keepUntil;
            }

            if (keepUntil > last.End)
            {
                segments[^1] = last with { End = keepUntil.Value };
            }
        }

        if (sub.Ended != null)
        {
            // An immediate cancellation stops MRR on the day it ends, even mid-period
            var ended = LocalDate(sub.Ended.Value, o.TimeZone);
            segments = segments
                .Where(s => s.Start < ended)
                .Select(s => s.End > ended ? s with { End = ended } : s)
                .ToList();
        }

        if (o.KeepWhileRetrying && o.Retries?.GetValueOrDefault(sub.Id) is { Count: > 0 } runs)
        {
            segments = KeepWhileRetrying(segments, runs, o);
        }

        return Merge(segments);
    }

    /// <summary>The default for <see cref="EngineOptions.RenewalGraceDays"/></summary>
    public const int DefaultRenewalGraceDays = 3;

    /// <summary>How far a failed renewal can be from the end of a paid period and still be that period's renewal</summary>
    public const int RetryMatchDays = 7;

    /// <summary>
    /// Stretches each paid period whose renewal failed until the store collected (the next period starts) or gave up.
    /// The store's data reads such a subscription as ended once the period passes, so this runs after the end date
    /// is applied.
    /// </summary>
    private static List<Segment> KeepWhileRetrying(List<Segment> segments, IReadOnlyList<RetryRun> runs, EngineOptions o)
    {
        var result = segments.OrderBy(s => s.Start).ToList();
        for (var i = 0; i < result.Count; i++)
        {
            var seg = result[i];
            DateOnly? next = i + 1 < result.Count ? result[i + 1].Start : null;
            if (next <= seg.End)
            {
                continue;
            }

            foreach (var run in runs)
            {
                var failed = LocalDate(run.Failed, o.TimeZone);
                if (failed < seg.End.AddDays(-RetryMatchDays) || failed > seg.End.AddDays(RetryMatchDays))
                {
                    continue;
                }

                // Still retrying: live through today, like a renewal that's due
                var until = run.Settled != null ? LocalDate(run.Settled.Value, o.TimeZone) : o.Today.AddDays(1);
                if (next != null && until > next)
                {
                    until = next.Value;
                }

                if (until > seg.End)
                {
                    seg = seg with { End = until };
                }
            }

            result[i] = seg;
        }

        return result;
    }

    /// <summary>Joins back-to-back segments with the same values (ordinary renewals) to keep the table small</summary>
    private static List<Segment> Merge(List<Segment> segments)
    {
        var merged = new List<Segment>();
        foreach (var s in segments)
        {
            if (merged.Count > 0)
            {
                var last = merged[^1];
                if (last.End == s.Start && last.MrrGross == s.MrrGross && last.MrrNet == s.MrrNet &&
                    last.NativeKey == s.NativeKey)
                {
                    merged[^1] = last with { End = s.End };
                    continue;
                }
            }

            merged.Add(s);
        }

        return merged;
    }

    private record CustomerState(long Gross, long Net, string Signature, Provider Source)
    {
        public static readonly CustomerState Empty = new(0, 0, "", Provider.Stripe);
    }

    private static List<Movement> BuildMovements(List<Segment> segments, DateOnly today)
    {
        var movements = new List<Movement>();
        foreach (var customer in segments.GroupBy(s => s.CustomerKey))
        {
            var list = customer.ToList();
            var dates = list.SelectMany(s => new[] { s.Start, s.End })
                .Where(d => d <= today)
                .Distinct()
                .Order()
                .ToList();

            var previous = CustomerState.Empty;
            var hadMrr = false;
            foreach (var date in dates)
            {
                var current = StateOn(list, date);
                if (current.Gross == previous.Gross && current.Net == previous.Net && current.Signature == previous.Signature)
                {
                    continue;
                }

                var dGross = current.Gross - previous.Gross;
                var dNet = current.Net - previous.Net;
                MovementType? type = null;
                if (previous.Gross == 0 && current.Gross > 0)
                {
                    type = hadMrr ? MovementType.Reactivation : MovementType.New;
                    hadMrr = true;
                }
                else if (previous.Gross > 0 && current.Gross == 0)
                {
                    type = MovementType.Churn;
                }
                else if (previous.Gross > 0 && current.Gross > 0 && (dGross != 0 || dNet != 0))
                {
                    // Same subscriptions at the same native prices: only the exchange rate or the fee moved. Net-only
                    // changes are recorded too, so net movements add up to net MRR.
                    type = current.Signature == previous.Signature || dGross == 0
                        ? MovementType.Fx
                        : dGross > 0 ? MovementType.Expansion : MovementType.Contraction;
                }

                if (type != null)
                {
                    var source = type == MovementType.Churn ? previous.Source : current.Source;
                    movements.Add(new Movement(date, customer.Key, type.Value, dGross, dNet, source));
                }

                previous = current;
            }
        }

        return movements.OrderBy(m => m.Date).ThenBy(m => m.CustomerKey).ToList();
    }

    private static CustomerState StateOn(List<Segment> customerSegments, DateOnly date)
    {
        var live = customerSegments.Where(s => s.Start <= date && date < s.End).ToList();
        if (live.Count == 0)
        {
            return CustomerState.Empty;
        }

        var signature = string.Join("|", live.Select(s => $"{s.SubscriptionId}:{s.NativeKey}").Order());
        var source = live.OrderByDescending(s => s.MrrGross).First().Source;
        return new CustomerState(live.Sum(s => s.MrrGross), live.Sum(s => s.MrrNet), signature, source);
    }

    private static List<DayMetric> BuildDays(List<Segment> segments, IReadOnlyCollection<EngineSubscription> subs,
        EngineOptions o)
    {
        var trials = subs
            .Where(s => s.TrialStart != null && s.TrialEnd != null)
            .Select(s =>
            {
                var start = LocalDate(s.TrialStart!.Value, o.TimeZone);
                var end = LocalDate(s.TrialEnd!.Value, o.TimeZone);
                if (s.Ended != null)
                {
                    var ended = LocalDate(s.Ended.Value, o.TimeZone);
                    if (ended < end)
                    {
                        end = ended;
                    }
                }

                return (s.Source, Start: start, End: end);
            })
            .Where(t => t.End > t.Start)
            .ToList();

        var starts = segments.Select(s => s.Start).Concat(trials.Select(t => t.Start)).ToList();
        if (starts.Count == 0)
        {
            return [];
        }

        var first = starts.Min();
        var last = o.Today;
        if (first > last)
        {
            return [];
        }

        var dayCount = last.DayNumber - first.DayNumber + 1;
        var result = new List<DayMetric>();
        Provider?[] scopes = [null, .. segments.Select(s => s.Source).Concat(trials.Select(t => t.Source)).Distinct().Order().Cast<Provider?>()];

        foreach (var scope in scopes)
        {
            var scoped = segments.Where(s => scope == null || s.Source == scope).ToList();
            var gross = new long[dayCount + 1];
            var net = new long[dayCount + 1];
            var subCount = new int[dayCount + 1];
            var customerCount = new int[dayCount + 1];
            var trialCount = new int[dayCount + 1];

            void AddRange<T>(T[] arr, DateOnly start, DateOnly end, Func<T, T, T> add, T value)
            {
                var a = Math.Max(start.DayNumber - first.DayNumber, 0);
                var b = Math.Min(end.DayNumber - first.DayNumber, dayCount);
                if (b <= a)
                {
                    return;
                }

                arr[a] = add(arr[a], value);
                arr[b] = add(arr[b], Negate(value));
            }

            foreach (var s in scoped)
            {
                AddRange(gross, s.Start, s.End, (x, y) => x + y, s.MrrGross);
                AddRange(net, s.Start, s.End, (x, y) => x + y, s.MrrNet);
            }

            // Live subscriptions and customers: union each one's segments so overlaps aren't double counted
            foreach (var (start, end) in scoped.GroupBy(s => s.SubscriptionId).SelectMany(g => Union(g)))
            {
                AddRange(subCount, start, end, (x, y) => x + y, 1);
            }

            foreach (var (start, end) in scoped.GroupBy(s => s.CustomerKey).SelectMany(g => Union(g)))
            {
                AddRange(customerCount, start, end, (x, y) => x + y, 1);
            }

            // Trial days (a trial ends when the first paid period starts, so the two don't overlap)
            foreach (var t in trials.Where(t => scope == null || t.Source == scope))
            {
                AddRange(trialCount, t.Start, t.End, (x, y) => x + y, 1);
            }

            long g = 0, n = 0;
            int sc = 0, cc = 0, tc = 0;
            for (var i = 0; i < dayCount; i++)
            {
                g += gross[i];
                n += net[i];
                sc += subCount[i];
                cc += customerCount[i];
                tc += trialCount[i];
                result.Add(new DayMetric(first.AddDays(i), scope, g, n, sc, cc, tc));
            }
        }

        return result;
    }

    private static T Negate<T>(T value) => value switch
    {
        long l => (T)(object)(-l),
        int i => (T)(object)(-i),
        _ => throw new NotSupportedException()
    };

    private static IEnumerable<(DateOnly Start, DateOnly End)> Union(IEnumerable<Segment> segments)
    {
        DateOnly? curStart = null, curEnd = null;
        foreach (var s in segments.Where(s => s.MrrGross > 0).OrderBy(s => s.Start))
        {
            if (curStart == null)
            {
                (curStart, curEnd) = (s.Start, s.End);
            }
            else if (s.Start <= curEnd)
            {
                if (s.End > curEnd)
                {
                    curEnd = s.End;
                }
            }
            else
            {
                yield return (curStart.Value, curEnd!.Value);
                (curStart, curEnd) = (s.Start, s.End);
            }
        }

        if (curStart != null)
        {
            yield return (curStart.Value, curEnd!.Value);
        }
    }
}
