using AppCharts.Model;
using AppCharts.Model.Entities;
using Microsoft.EntityFrameworkCore;

namespace AppCharts.Services.Metrics;

/// <summary>Recomputes an org's derived tables (segments, movements, daily metrics) from its ledger, for both modes</summary>
public class MetricsRebuilder(AppDbContext db, ITenantContext tenant, TimeProvider clock)
{
    public static string CustomerKey(MetricsMode mode, Provider source, long customerId, string? appUserId) =>
        mode == MetricsMode.Linked && !string.IsNullOrEmpty(appUserId)
            ? $"user:{appUserId}"
            : $"{source.ToString().ToLowerInvariant()}:{customerId}";

    /// <summary>A transaction's gross less its tax, in both its own and the reporting currency</summary>
    public static EngineTransaction WithoutTax(EngineTransaction t, long tax)
    {
        if (tax == 0 || t.Gross == 0)
        {
            return t;
        }

        var net = t.Gross - tax;
        return t with
        {
            Gross = net,
            GrossReporting = t.GrossReporting == null ? null : (long)Math.Round((decimal)t.GrossReporting.Value * net / t.Gross)
        };
    }

    /// <summary>One rebuild at a time across the app: each one replaces the derived tables wholesale</summary>
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public async Task RebuildAsync(CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            await RebuildLockedAsync(ct);
        }
        finally
        {
            Gate.Release();
        }
    }

    private async Task RebuildLockedAsync(CancellationToken ct)
    {
        var org = await db.Organizations.SingleAsync(o => o.Id == tenant.OrgId, ct);
        var tz = TimeZoneInfo.FindSystemTimeZoneById(org.TimeZone);
        var today = MetricsEngine.LocalDate(clock.GetUtcNow().UtcDateTime, tz);

        var customers = await db.Customers.AsNoTracking()
            .Select(c => new { c.Id, c.Source, c.AppUserId })
            .ToDictionaryAsync(c => c.Id, ct);
        var subs = await db.Subscriptions.AsNoTracking().ToListAsync(ct);
        var rows = await db.Transactions.AsNoTracking()
            // Pending payments (the app backend saw the store's notification; the store's data doesn't have it yet)
            // count too, unless the app is set not to count them
            .Where(t => t.SubscriptionId != null && (t.Verified || (org.CountPendingSales && t.Provenance == Provenance.BackendHint)))
            .Select(t => new
            {
                t.Source, t.Tax,
                Engine = new EngineTransaction(t.SubscriptionId, t.Type, t.Occurred, t.PeriodStart, t.PeriodEnd, t.Currency,
                    t.Gross, t.GrossReporting, t.NetReporting, t.ExternalId, t.GroupId, t.RefundOf, t.IsFullRefund, true, t.PlanMonths, t.IsProration)
            })
            .ToListAsync(ct);
        var txs = rows.Select(r => r.Engine).ToList();

        // ChartMogul counts Google Play revenue without tax (Apple's with it): under its rules, Google gross is the
        // item price alone. The Linked view keeps what the customer paid.
        var chartMogulTxs = rows.Select(r => r.Source == Provider.Google ? WithoutTax(r.Engine, r.Tax) : r.Engine).ToList();

        // Kept until the store gives up: when each Apple and Google renewal was being retried, from the app backend's feed
        var keep = org.PaymentRetryChurn == PaymentRetryChurn.StoreGivesUp;
        var retries = keep ? await RetriesAsync(subs, ct) : null;

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.MrrSegments.ExecuteDeleteAsync(ct);
        await db.MrrMovements.ExecuteDeleteAsync(ct);
        await db.DailyMetrics.ExecuteDeleteAsync(ct);

        foreach (var mode in Enum.GetValues<MetricsMode>())
        {
            var engineSubs = subs.Select(s =>
            {
                var c = customers[s.CustomerId];
                return new EngineSubscription(s.Id, s.CustomerId, CustomerKey(mode, c.Source, c.Id, c.AppUserId),
                    s.Source, s.Interval, s.IntervalCount, s.Status, s.Started, s.TrialStart, s.TrialEnd, s.Ended);
            }).ToList();

            var result = MetricsEngine.Run(engineSubs, mode == MetricsMode.ChartMogul ? chartMogulTxs : txs, new EngineOptions(mode, today, tz,
                RefundRemovesMrr: org.RefundRemovesMrr, RenewalGraceDays: org.RenewalGraceDays,
                // The ChartMogul view always follows ChartMogul's own rules
                KeepWhileRetrying: keep && mode == MetricsMode.Linked, Retries: retries));

            db.MrrSegments.AddRange(result.Segments.Select(s => new MrrSegment
            {
                Mode = mode, SubscriptionId = s.SubscriptionId, CustomerKey = s.CustomerKey, Source = s.Source,
                Start = s.Start, End = s.End, MrrGross = s.MrrGross, MrrNet = s.MrrNet, NativeKey = s.NativeKey
            }));
            db.MrrMovements.AddRange(result.Movements.Select(m => new MrrMovement
            {
                Mode = mode, Date = m.Date, CustomerKey = m.CustomerKey, Type = m.Type, DeltaGross = m.DeltaGross,
                DeltaNet = m.DeltaNet, Source = m.Source
            }));
            db.DailyMetrics.AddRange(result.Days.Select(d => new DailyMetric
            {
                Mode = mode, Date = d.Date, Source = d.Source, MrrGross = d.MrrGross, MrrNet = d.MrrNet,
                Subscriptions = d.Subscriptions, Customers = d.Customers, Trialing = d.Trialing
            }));
            await db.SaveChangesAsync(ct);

            // Detach only what this added: the caller's tracked rows (its sync run, the connection) must stay tracked
            foreach (var entry in db.ChangeTracker.Entries()
                         .Where(e => e.Entity is MrrSegment or MrrMovement or DailyMetric).ToList())
            {
                entry.State = EntityState.Detached;
            }
        }

        await transaction.CommitAsync(ct);
    }

    /// <summary>Each Apple and Google subscription's payment retry runs</summary>
    private async Task<Dictionary<long, IReadOnlyList<RetryRun>>> RetriesAsync(List<Subscription> subs, CancellationToken ct)
    {
        var feed = new Connectors.Backend.BackendFeed(db);
        var now = clock.GetUtcNow().UtcDateTime;
        var result = new Dictionary<long, IReadOnlyList<RetryRun>>();
        foreach (var store in new[] { Provider.Apple, Provider.Google })
        {
            var runs = await feed.PaymentRetryRunsAsync(store, now, ct);
            if (runs.Count == 0)
            {
                continue;
            }

            foreach (var sub in subs.Where(x => x.Source == store))
            {
                // An Apple resubscribe under a reused original transaction id is "{id}:{first transaction}"
                var key = store == Provider.Apple && sub.ExternalId.IndexOf(':') is var colon and > 0
                    ? sub.ExternalId[..colon]
                    : sub.ExternalId;
                if (runs.TryGetValue(key, out var found))
                {
                    result[sub.Id] = found.Select(r => new RetryRun(r.Failed, r.Settled)).ToList();
                }
            }
        }

        return result;
    }
}
