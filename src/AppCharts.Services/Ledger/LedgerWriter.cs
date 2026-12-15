using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Services.Fx;
using Microsoft.EntityFrameworkCore;

namespace AppCharts.Services.Ledger;

public record LedgerWriteResult(int Customers, int Subscriptions, int Transactions, int Removed, int MissingFx,
    IReadOnlyList<string>? MissingFxCurrencies = null);

/// <summary>
/// Writes a connector's normalised batch into the ledger. The batch is everything the connection knows (it's built
/// from all the latest raw versions), so transactions missing from it are removed. Customer and subscription ids stay
/// stable across rebuilds.
/// </summary>
public class LedgerWriter(AppDbContext db, IFxService fx)
{
    public async Task<LedgerWriteResult> WriteAsync(Connection connection, Organization org, NormalizedBatch batch,
        CancellationToken ct)
    {
        // Exchange rates first: every currency seen, from the earliest transaction
        if (batch.Transactions.Count > 0)
        {
            var currencies = batch.Transactions.Select(t => t.Currency)
                .Concat(batch.Transactions.Where(t => t.NetCurrency != null).Select(t => t.NetCurrency!))
                .Distinct().ToList();
            var from = DateOnly.FromDateTime(batch.Transactions.Min(t => t.Occurred));
            await fx.EnsureRatesAsync(org.ReportingCurrency, currencies, from, ct);
        }

        var rates = await fx.LoadAsync(org.ReportingCurrency, ct);

        // Customers
        var customers = await db.Customers.Where(c => c.ConnectionId == connection.Id).ToDictionaryAsync(c => c.ExternalId, ct);
        foreach (var n in batch.Customers)
        {
            if (!customers.TryGetValue(n.ExternalId, out var c))
            {
                c = new Customer { ConnectionId = connection.Id, Source = connection.Provider, ExternalId = n.ExternalId };
                db.Customers.Add(c);
                customers[n.ExternalId] = c;
            }

            c.Email = n.Email ?? c.Email;
            c.Name = n.Name ?? c.Name;
            c.AppUserId = n.AppUserId ?? c.AppUserId;
            c.FirstSeen = c.FirstSeen == default || n.FirstSeen < c.FirstSeen ? n.FirstSeen : c.FirstSeen;
        }

        await db.SaveChangesAsync(ct);

        // Subscriptions
        var subs = await db.Subscriptions.Where(s => s.ConnectionId == connection.Id).ToDictionaryAsync(s => s.ExternalId, ct);
        foreach (var n in batch.Subscriptions)
        {
            if (!customers.TryGetValue(n.CustomerExternalId, out var customer))
            {
                continue;
            }

            if (!subs.TryGetValue(n.ExternalId, out var s))
            {
                s = new Subscription { ConnectionId = connection.Id, Source = connection.Provider, ExternalId = n.ExternalId };
                db.Subscriptions.Add(s);
                subs[n.ExternalId] = s;
            }

            s.CustomerId = customer.Id;
            s.Product = n.Product;
            s.Plan = n.Plan;
            s.Interval = n.Interval;
            s.IntervalCount = n.IntervalCount;
            s.Status = n.Status;
            s.Started = n.Started;
            s.TrialStart = n.TrialStart;
            s.TrialEnd = n.TrialEnd;
            s.CancelRequested = n.CancelRequested;
            s.Ended = n.Ended;
        }

        await db.SaveChangesAsync(ct);

        // Transactions
        var txs = await db.Transactions.Where(t => t.ConnectionId == connection.Id).ToDictionaryAsync(t => t.ExternalId, ct);
        var seen = new HashSet<string>();
        var missingFx = 0;
        var missingCurrencies = new SortedSet<string>();
        foreach (var n in batch.Transactions)
        {
            if (!customers.TryGetValue(n.CustomerExternalId, out var customer) || !seen.Add(n.ExternalId))
            {
                continue;
            }

            if (!txs.TryGetValue(n.ExternalId, out var t))
            {
                t = new Transaction { ConnectionId = connection.Id, Source = connection.Provider, ExternalId = n.ExternalId };
                db.Transactions.Add(t);
            }

            var date = DateOnly.FromDateTime(n.Occurred);
            t.CustomerId = customer.Id;
            t.SubscriptionId = n.SubscriptionExternalId != null && subs.TryGetValue(n.SubscriptionExternalId, out var sub) ? sub.Id : null;
            t.GroupId = n.GroupId;
            t.Type = n.Type;
            t.Occurred = n.Occurred;
            t.PeriodStart = n.PeriodStart;
            t.PeriodEnd = n.PeriodEnd;
            t.Currency = n.Currency;
            t.Gross = n.Gross;
            t.Tax = n.Tax;
            t.Net = n.Net;
            t.NetCurrency = n.NetCurrency;
            t.NetEstimated = n.NetEstimated;
            t.RefundOf = n.RefundOf;
            t.IsFullRefund = n.IsFullRefund;
            t.Provenance = n.Provenance;
            t.Verified = n.Verified;
            t.PlanMonths = n.PlanMonths;
            t.IsProration = n.IsProration;
            t.AvailableOn = n.AvailableOn;
            t.GrossReporting = rates.Convert(n.Gross, n.Currency, date);
            t.NetReporting = n.Net != null && n.NetCurrency != null ? rates.Convert(n.Net.Value, n.NetCurrency, date) : null;
            if (t.GrossReporting == null)
            {
                missingFx++;
                missingCurrencies.Add(n.Currency);
            }
        }

        var removed = txs.Values.Where(t => !seen.Contains(t.ExternalId)).ToList();
        db.Transactions.RemoveRange(removed);
        await db.SaveChangesAsync(ct);

        // The batch is the connection's whole ledger: subscriptions and customers it no longer has go too (Apple's
        // report subscribers, for example, once the transaction histories replace them)
        var keptSubs = batch.Subscriptions.Select(x => x.ExternalId)
            .Concat(batch.Transactions.Where(x => x.SubscriptionExternalId != null).Select(x => x.SubscriptionExternalId!)).ToHashSet();
        db.Subscriptions.RemoveRange(subs.Values.Where(x => !keptSubs.Contains(x.ExternalId)));
        var keptCustomers = batch.Customers.Select(x => x.ExternalId)
            .Concat(batch.Subscriptions.Select(x => x.CustomerExternalId))
            .Concat(batch.Transactions.Select(x => x.CustomerExternalId)).ToHashSet();
        db.Customers.RemoveRange(customers.Values.Where(x => !keptCustomers.Contains(x.ExternalId)));
        await db.SaveChangesAsync(ct);

        return new LedgerWriteResult(batch.Customers.Count, batch.Subscriptions.Count, seen.Count, removed.Count, missingFx,
            missingCurrencies.ToList());
    }
}
