using AppCharts.Model;
using AppCharts.Services.Metrics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AppCharts.Web.Controllers;

public record CustomerRow(long Id, Provider Source, string ExternalId, string? Email, string? Name, string? AppUserId,
    DateTime FirstSeen, long Mrr, long TotalPaid, string Status);

public record CustomerPage(List<CustomerRow> Items, int Total, int Page, int PageSize);

public record CustomerDetail(CustomerRow Customer, List<CustomerRow> Linked, List<object> Subscriptions, List<object> Transactions,
    List<object> Movements);

/// <summary>Money is minor units of the reporting currency. Current MRR is from the ChartMogul-mode segments (per source).</summary>
[ApiController]
[Route("api/customers")]
[Authorize]
public class CustomersController(AppDbContext db, ITenantContext tenant, TimeProvider clock) : ControllerBase
{
    private async Task<DateOnly> TodayAsync(CancellationToken ct)
    {
        var org = await db.Organizations.AsNoTracking().SingleAsync(o => o.Id == tenant.OrgId, ct);
        return MetricsEngine.LocalDate(clock.GetUtcNow().UtcDateTime, TimeZoneInfo.FindSystemTimeZoneById(org.TimeZone));
    }

    [HttpGet]
    public async Task<CustomerPage> List([FromQuery] string? search, [FromQuery] Provider? source, [FromQuery] bool activeOnly = false,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 50, [FromQuery] string? sort = null, [FromQuery] string? dir = null,
        CancellationToken ct = default)
    {
        var rows = await Rows(ct);
        IEnumerable<CustomerRow> q = rows;
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim();
            q = q.Where(r => (r.Email?.Contains(s, StringComparison.OrdinalIgnoreCase) ?? false) ||
                             (r.Name?.Contains(s, StringComparison.OrdinalIgnoreCase) ?? false) ||
                             r.ExternalId.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                             r.AppUserId == s);
        }

        if (source != null)
        {
            q = q.Where(r => r.Source == source);
        }

        if (activeOnly)
        {
            q = q.Where(r => r.Mrr > 0);
        }

        var list = Sorted(q, sort, string.Equals(dir, "desc", StringComparison.OrdinalIgnoreCase)).ToList();
        pageSize = Math.Clamp(pageSize, 1, 200);
        page = Math.Max(page, 1);
        return new CustomerPage(list.Skip((page - 1) * pageSize).Take(pageSize).ToList(), list.Count, page, pageSize);
    }

    /// <summary>
    /// The list sorted by a column (customer, source, status, user, firstSeen, mrr or totalPaid), blanks last; with no
    /// column, or one it doesn't know, the biggest customers first
    /// </summary>
    public static IEnumerable<CustomerRow> Sorted(IEnumerable<CustomerRow> rows, string? sort, bool descending)
    {
        var byDefault = rows.OrderByDescending(r => r.Mrr).ThenByDescending(r => r.TotalPaid).ThenBy(r => r.Id);
        return sort?.ToLowerInvariant() switch
        {
            "customer" => By(r => r.Email ?? r.Name ?? r.ExternalId),
            "source" => By(r => r.Source.ToString()),
            "status" => By(r => r.Status),
            "user" => By(r => r.AppUserId),
            "firstseen" => ByValue(r => r.FirstSeen),
            "mrr" => ByValue(r => r.Mrr),
            "totalpaid" => ByValue(r => r.TotalPaid),
            _ => byDefault
        };

        // Text compares as people read it: case ignored, and numbers inside by value ("user 9" before "user 10")
        IEnumerable<CustomerRow> By(Func<CustomerRow, string?> key)
        {
            var blanks = rows.Where(r => string.IsNullOrEmpty(key(r)));
            var filled = rows.Where(r => !string.IsNullOrEmpty(key(r)));
            var sorted = descending ? filled.OrderByDescending(key, NaturalOrder) : filled.OrderBy(key, NaturalOrder);
            return sorted.ThenBy(r => r.Id).Concat(blanks.OrderBy(r => r.Id));
        }

        IEnumerable<CustomerRow> ByValue<T>(Func<CustomerRow, T> key) =>
            (descending ? rows.OrderByDescending(key) : rows.OrderBy(key)).ThenBy(r => r.Id);
    }

    private static readonly StringComparer NaturalOrder = CreateNaturalOrder();

    // Numeric ordering needs ICU; without it (invariant globalization), plain case-insensitive order
    private static StringComparer CreateNaturalOrder()
    {
        try
        {
            var comparer = StringComparer.Create(System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.NumericOrdering);
            comparer.Compare("a1", "a2");
            return comparer;
        }
        catch (Exception e) when (e is PlatformNotSupportedException or ArgumentException)
        {
            return StringComparer.OrdinalIgnoreCase;
        }
    }

    private async Task<List<CustomerRow>> Rows(CancellationToken ct, long? onlyId = null, string? appUserId = null)
    {
        var today = await TodayAsync(ct);
        var customers = await db.Customers.AsNoTracking()
            .Where(c => (onlyId == null && appUserId == null) || c.Id == onlyId || (appUserId != null && c.AppUserId == appUserId))
            .ToListAsync(ct);
        var mrr = await db.MrrSegments.AsNoTracking()
            .Where(s => s.Mode == MetricsMode.ChartMogul && s.Start <= today && today < s.End)
            .GroupBy(s => s.CustomerKey)
            .Select(g => new { g.Key, Mrr = g.Sum(s => s.MrrGross) })
            .ToDictionaryAsync(x => x.Key, x => x.Mrr, ct);
        var paid = await db.Transactions.AsNoTracking()
            .Where(t => (t.Verified || t.Provenance == Provenance.BackendHint) && t.GrossReporting != null)
            .GroupBy(t => t.CustomerId)
            .Select(g => new { g.Key, Total = g.Sum(t => t.GrossReporting!.Value) })
            .ToDictionaryAsync(x => x.Key, x => x.Total, ct);
        var everPaid = await db.MrrSegments.AsNoTracking()
            .Where(s => s.Mode == MetricsMode.ChartMogul)
            .Select(s => s.CustomerKey).Distinct().ToListAsync(ct);
        var everPaidSet = everPaid.ToHashSet();
        var trialing = await db.Subscriptions.AsNoTracking()
            .Where(s => s.Status == SubscriptionStatus.Trialing)
            .Select(s => s.CustomerId).Distinct().ToListAsync(ct);
        var trialingSet = trialing.ToHashSet();

        return customers.Select(c =>
        {
            var key = MetricsRebuilder.CustomerKey(MetricsMode.ChartMogul, c.Source, c.Id, null);
            var m = mrr.GetValueOrDefault(key);
            var status = m > 0 ? "active" : trialingSet.Contains(c.Id) ? "trialing" : everPaidSet.Contains(key) ? "churned" : "lead";
            return new CustomerRow(c.Id, c.Source, c.ExternalId, c.Email, c.Name, c.AppUserId, c.FirstSeen, m,
                paid.GetValueOrDefault(c.Id), status);
        }).ToList();
    }

    [HttpGet("{id:long}")]
    public async Task<ActionResult<CustomerDetail>> Get(long id, CancellationToken ct)
    {
        var customer = await db.Customers.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);
        if (customer == null)
        {
            return NotFound();
        }

        var rows = await Rows(ct, id, customer.AppUserId);
        var row = rows.Single(r => r.Id == id);
        var linked = rows.Where(r => r.Id != id).ToList();
        var ids = rows.Select(r => r.Id).ToList();

        var subs = await db.Subscriptions.AsNoTracking().Where(s => ids.Contains(s.CustomerId))
            .OrderByDescending(s => s.Started)
            .Select(s => (object)new
            {
                s.Id, s.CustomerId, s.Source, s.ExternalId, s.Product, s.Plan, s.Interval, s.IntervalCount, s.Status, s.Started,
                s.TrialStart, s.TrialEnd, s.CancelRequested, s.Ended
            }).ToListAsync(ct);
        var txs = await db.Transactions.AsNoTracking().Where(t => ids.Contains(t.CustomerId))
            .OrderByDescending(t => t.Occurred)
            .Select(t => (object)new
            {
                t.Id, t.Source, t.ExternalId, t.Type, t.Occurred, t.PeriodStart, t.PeriodEnd, t.Currency, t.Gross, t.Tax, t.Net,
                t.NetCurrency, t.GrossReporting, t.NetReporting, t.Verified, t.NetEstimated, t.Provenance, t.SubscriptionId
            }).ToListAsync(ct);

        var keys = rows.Select(r => MetricsRebuilder.CustomerKey(MetricsMode.ChartMogul, r.Source, r.Id, null)).ToList();
        if (!string.IsNullOrEmpty(customer.AppUserId))
        {
            keys.Add(MetricsRebuilder.CustomerKey(MetricsMode.Linked, customer.Source, customer.Id, customer.AppUserId));
        }
        else
        {
            keys.Add(MetricsRebuilder.CustomerKey(MetricsMode.Linked, customer.Source, customer.Id, null));
        }

        var moves = await db.MrrMovements.AsNoTracking().Where(m => keys.Contains(m.CustomerKey))
            .OrderByDescending(m => m.Date)
            .Select(m => (object)new { m.Mode, m.Date, m.Type, m.DeltaGross, m.DeltaNet, m.Source, m.CustomerKey })
            .ToListAsync(ct);

        return new CustomerDetail(row, linked, subs, txs, moves);
    }
}
