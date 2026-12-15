using System.Globalization;
using System.Text;
using AppCharts.Model;
using AppCharts.Services.Metrics;
using AppCharts.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AppCharts.Web.Controllers;

/// <param name="Next">Pass as <c>cursor</c> for the next page; null on the last page</param>
public record AgentPage<T>(List<T> Rows, string? Next);

public record AgentTotals(Provider? Source, long MrrGross, long MrrNet, int Subscriptions, int Customers, int Trialing);

public record AgentSummary(string App, string Currency, string TimeZone, DateOnly AsOf, DateOnly? FirstDay, DateTime SessionExpires,
    List<Provider> Sources, int Customers, int Subscriptions, int Transactions, List<AgentTotals> Today);

public record AgentDay(DateOnly Date, Provider? Source, long MrrGross, long MrrNet, int Subscriptions, int Customers, int Trialing);

/// <param name="Customer">The customer the movement is for. In linked mode, a person on several stores is one customer: the lowest of their customer ids</param>
public record AgentMovement(DateOnly Date, MovementType Type, long Customer, Provider Source, long DeltaGross, long DeltaNet);

public record AgentSubscription(long Id, long CustomerId, Provider Source, string? Product, string? Plan, BillingInterval Interval,
    int IntervalCount, SubscriptionStatus Status, DateTime Started, DateTime? TrialStart, DateTime? TrialEnd, DateTime? CancelRequested,
    DateTime? Ended);

public record AgentTransaction(long Id, long CustomerId, long? SubscriptionId, Provider Source, TransactionType Type, DateTime Occurred,
    DateTime? PeriodStart, DateTime? PeriodEnd, decimal? PlanMonths, string Currency, long Gross, long Tax, long? Net, string? NetCurrency,
    long? GrossReporting, long? NetReporting, bool IsFullRefund, bool IsProration, Provenance Provenance);

/// <param name="Person">The customer id that stands for this person across stores (linked mode): the lowest id among customers with the same app user</param>
public record AgentCustomer(long Id, Provider Source, DateTime FirstSeen, long Person);

public record AgentRetrying(long SubscriptionId, long CustomerId, Provider Source, string? Plan, DateTime? FailedSince, DateOnly? PaidThrough,
    long Mrr, bool InChurn);

public record AgentCancellation(long SubscriptionId, long CustomerId, Provider Source, string? Plan, bool Trial, DateTime? CancelRequested,
    DateOnly Ends, long Mrr);

/// <summary>
/// Read-only data for an AI agent, with an agent token from an AI session (see <see cref="AgentTokens"/>). Nothing
/// here can change anything, and nothing identifies a person: no emails, names, store ids or app user ids.
/// </summary>
[ApiController]
[Route("api/agent")]
[Authorize]
public class AgentController(AppDbContext db, ITenantContext tenant, TimeProvider clock) : ControllerBase
{
    private const int DefaultLimit = 1000;
    private const int MaxLimit = 5000;

    private MetricsController Metrics => new(db, tenant, clock);

    private async Task<(Model.Entities.Organization Org, DateOnly Today)> OrgAsync(CancellationToken ct)
    {
        var org = await db.Organizations.AsNoTracking().SingleAsync(o => o.Id == tenant.OrgId, ct);
        var today = MetricsEngine.LocalDate(clock.GetUtcNow().UtcDateTime, TimeZoneInfo.FindSystemTimeZoneById(org.TimeZone));
        return (org, today);
    }

    private static int Limit(int? limit) => Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);

    private static long After(string? cursor) => long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0;

    [HttpGet("guide")]
    [Produces("text/markdown")]
    public async Task<ContentResult> Guide(CancellationToken ct)
    {
        var (org, today) = await OrgAsync(ct);
        var sessionId = User.AiSessionId();
        var expires = await db.AiSessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => s.Expires).SingleAsync(ct);
        var baseUrl = $"{Request.Scheme}://{Request.Host}{Request.PathBase}{AgentTokens.PathPrefix}";
        return Content(AgentGuide.Markdown(org.Name, org.ReportingCurrency, org.TimeZone, today, expires, baseUrl,
            AgentGuide.Counting(org)), "text/markdown; charset=utf-8");
    }

    [HttpGet("summary")]
    public async Task<AgentSummary> Summary([FromQuery] MetricsMode mode = MetricsMode.Linked, CancellationToken ct = default)
    {
        var (org, today) = await OrgAsync(ct);
        var latest = await db.DailyMetrics.AsNoTracking().Where(d => d.Mode == mode && d.Source == null).MaxAsync(d => (DateOnly?)d.Date, ct);
        var asOf = latest != null && latest < today ? latest.Value : today;
        var first = await db.DailyMetrics.AsNoTracking().Where(d => d.Mode == mode && d.Source == null && d.Subscriptions + d.Trialing > 0)
            .MinAsync(d => (DateOnly?)d.Date, ct);
        var totals = await db.DailyMetrics.AsNoTracking().Where(d => d.Mode == mode && d.Date == asOf)
            .OrderBy(d => d.Source)
            .Select(d => new AgentTotals(d.Source, d.MrrGross, d.MrrNet, d.Subscriptions, d.Customers, d.Trialing))
            .ToListAsync(ct);
        var sessionId = User.AiSessionId();
        var expires = await db.AiSessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => s.Expires).SingleAsync(ct);
        var sources = await db.Subscriptions.AsNoTracking().Select(s => s.Source).Distinct().OrderBy(s => s).ToListAsync(ct);
        return new AgentSummary(org.Name, org.ReportingCurrency, org.TimeZone, asOf, first, expires, sources,
            await db.Customers.CountAsync(ct), await db.Subscriptions.CountAsync(ct), await db.Transactions.CountAsync(ct), totals);
    }

    [HttpGet("plans")]
    public Task<PlansDto> Plans([FromQuery] MetricsMode mode = MetricsMode.Linked, [FromQuery] Basis basis = Basis.Gross,
        CancellationToken ct = default) => Metrics.Plans(mode, basis, ct);

    [HttpGet("monthly")]
    public async Task<List<MonthlyRow>> Monthly([FromQuery] DateOnly? from = null, [FromQuery] DateOnly? to = null,
        [FromQuery] MetricsMode mode = MetricsMode.Linked, [FromQuery] Basis basis = Basis.Gross,
        [FromQuery(Name = "source")] Provider[]? sources = null, CancellationToken ct = default)
    {
        var rows = await Metrics.Monthly(from ?? new DateOnly(2000, 1, 1), to, mode, basis, sources, ct);
        // Months before there was anything to count are left out
        return rows.SkipWhile(r => r.Mrr == 0 && r.Subscriptions == 0 && r.New == 0 && r.Churn == 0 && r.Reactivation == 0).ToList();
    }

    [HttpGet("churn")]
    public Task<List<ChurnBucket>> Churn([FromQuery] DateOnly? from = null, [FromQuery] DateOnly? to = null,
        [FromQuery] MetricsMode mode = MetricsMode.Linked, [FromQuery] Basis basis = Basis.Gross, CancellationToken ct = default) =>
        Metrics.Churn(from, to, mode, basis, ct);

    [HttpGet("platforms")]
    public Task<PlatformsDto> Platforms([FromQuery] MetricsMode mode = MetricsMode.Linked, [FromQuery] Basis basis = Basis.Gross,
        CancellationToken ct = default) => Metrics.Platforms(mode, basis, ct);

    [HttpGet("cancellations")]
    public async Task<List<AgentCancellation>> Cancellations([FromQuery] MetricsMode mode = MetricsMode.Linked,
        [FromQuery] Basis basis = Basis.Gross, CancellationToken ct = default)
    {
        var result = await Metrics.Cancellations(mode, basis, ct);
        return result.Rows.Select(r => new AgentCancellation(r.SubscriptionId, r.CustomerId, r.Source, r.Plan, r.Trial, r.CancelRequested,
            r.Ends, r.Mrr)).ToList();
    }

    [HttpGet("retrying")]
    public async Task<List<AgentRetrying>> Retrying([FromQuery] MetricsMode mode = MetricsMode.Linked, [FromQuery] Basis basis = Basis.Gross,
        CancellationToken ct = default)
    {
        var result = await Metrics.Retrying(mode, basis, ct);
        return result.Rows.Select(r => new AgentRetrying(r.SubscriptionId, r.CustomerId, r.Source, r.Plan, r.FailedSince, r.PaidThrough,
            r.Mrr, r.InChurn)).ToList();
    }

    [HttpGet("daily")]
    public async Task<AgentPage<AgentDay>> Daily([FromQuery] DateOnly? from = null, [FromQuery] DateOnly? to = null,
        [FromQuery] MetricsMode mode = MetricsMode.Linked, [FromQuery] bool bySource = false, [FromQuery] int? limit = null,
        [FromQuery] string? cursor = null, CancellationToken ct = default)
    {
        // Rebuilt after every sync, so pages are by position, in date order
        var take = Limit(limit);
        var skip = (int)Math.Min(After(cursor), int.MaxValue);
        var rows = await db.DailyMetrics.AsNoTracking()
            .Where(d => d.Mode == mode && (from == null || d.Date >= from) && (to == null || d.Date <= to) &&
                        (bySource ? d.Source != null : d.Source == null))
            .OrderBy(d => d.Date).ThenBy(d => d.Source)
            .Skip(skip).Take(take + 1)
            .Select(d => new AgentDay(d.Date, d.Source, d.MrrGross, d.MrrNet, d.Subscriptions, d.Customers, d.Trialing))
            .ToListAsync(ct);
        return Page(rows, take, (skip + take).ToString(CultureInfo.InvariantCulture));
    }

    [HttpGet("movements")]
    public async Task<AgentPage<AgentMovement>> Movements([FromQuery] DateOnly? from = null, [FromQuery] DateOnly? to = null,
        [FromQuery] MetricsMode mode = MetricsMode.Linked, [FromQuery] MovementType? type = null, [FromQuery] Provider? source = null,
        [FromQuery] int? limit = null, [FromQuery] string? cursor = null, CancellationToken ct = default)
    {
        var take = Limit(limit);
        var skip = (int)Math.Min(After(cursor), int.MaxValue);
        var rows = await db.MrrMovements.AsNoTracking()
            .Where(m => m.Mode == mode && (from == null || m.Date >= from) && (to == null || m.Date <= to) &&
                        (type == null || m.Type == type) && (source == null || m.Source == source))
            .OrderBy(m => m.Date).ThenBy(m => m.CustomerKey).ThenBy(m => m.Type)
            .Skip(skip).Take(take + 1)
            .Select(m => new { m.Date, m.Type, m.CustomerKey, m.Source, m.DeltaGross, m.DeltaNet })
            .ToListAsync(ct);
        var people = await PeopleAsync(ct);
        var mapped = rows.Select(m => new AgentMovement(m.Date, m.Type, Customer(m.CustomerKey, people), m.Source, m.DeltaGross, m.DeltaNet))
            .ToList();
        return Page(mapped, take, (skip + take).ToString(CultureInfo.InvariantCulture));
    }

    [HttpGet("subscriptions")]
    public async Task<AgentPage<AgentSubscription>> Subscriptions([FromQuery] SubscriptionStatus? status = null,
        [FromQuery] Provider? source = null, [FromQuery] int? limit = null, [FromQuery] string? cursor = null, CancellationToken ct = default)
    {
        var take = Limit(limit);
        var after = After(cursor);
        var rows = await db.Subscriptions.AsNoTracking()
            .Where(s => s.Id > after && (status == null || s.Status == status) && (source == null || s.Source == source))
            .OrderBy(s => s.Id).Take(take + 1)
            .Select(s => new AgentSubscription(s.Id, s.CustomerId, s.Source, s.Product, s.Plan, s.Interval, s.IntervalCount, s.Status,
                s.Started, s.TrialStart, s.TrialEnd, s.CancelRequested, s.Ended))
            .ToListAsync(ct);
        return Page(rows, take, rows.Count > take ? rows[take - 1].Id.ToString(CultureInfo.InvariantCulture) : null);
    }

    [HttpGet("transactions")]
    public async Task<AgentPage<AgentTransaction>> Transactions([FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null,
        [FromQuery] Provider? source = null, [FromQuery] TransactionType? type = null, [FromQuery] long? subscriptionId = null,
        [FromQuery] int? limit = null, [FromQuery] string? cursor = null, CancellationToken ct = default)
    {
        var take = Limit(limit);
        var after = After(cursor);
        var fromUtc = Utc(from);
        var toUtc = Utc(to);
        var rows = await db.Transactions.AsNoTracking()
            .Where(t => t.Id > after && (fromUtc == null || t.Occurred >= fromUtc) && (toUtc == null || t.Occurred < toUtc) &&
                        (source == null || t.Source == source) && (type == null || t.Type == type) &&
                        (subscriptionId == null || t.SubscriptionId == subscriptionId))
            .OrderBy(t => t.Id).Take(take + 1)
            .Select(t => new AgentTransaction(t.Id, t.CustomerId, t.SubscriptionId, t.Source, t.Type, t.Occurred, t.PeriodStart, t.PeriodEnd,
                t.PlanMonths, t.Currency, t.Gross, t.Tax, t.Net, t.NetCurrency, t.GrossReporting, t.NetReporting, t.IsFullRefund,
                t.IsProration, t.Provenance))
            .ToListAsync(ct);
        return Page(rows, take, rows.Count > take ? rows[take - 1].Id.ToString(CultureInfo.InvariantCulture) : null);
    }

    [HttpGet("customers")]
    public async Task<AgentPage<AgentCustomer>> Customers([FromQuery] Provider? source = null, [FromQuery] int? limit = null,
        [FromQuery] string? cursor = null, CancellationToken ct = default)
    {
        var take = Limit(limit);
        var after = After(cursor);
        var rows = await db.Customers.AsNoTracking()
            .Where(c => c.Id > after && (source == null || c.Source == source))
            .OrderBy(c => c.Id).Take(take + 1)
            .Select(c => new { c.Id, c.Source, c.FirstSeen, c.AppUserId })
            .ToListAsync(ct);
        var people = await PeopleAsync(ct);
        var mapped = rows.Select(c => new AgentCustomer(c.Id, c.Source, c.FirstSeen,
            !string.IsNullOrEmpty(c.AppUserId) && people.TryGetValue(c.AppUserId, out var p) ? p : c.Id)).ToList();
        return Page(mapped, take, rows.Count > take ? rows[take - 1].Id.ToString(CultureInfo.InvariantCulture) : null);
    }

    /// <summary>A time with no zone is UTC</summary>
    private static DateTime? Utc(DateTime? t) => t == null ? null
        : t.Value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(t.Value, DateTimeKind.Utc) : t.Value.ToUniversalTime();

    private static AgentPage<T> Page<T>(List<T> rows, int take, string? next) =>
        rows.Count > take ? new AgentPage<T>(rows.Take(take).ToList(), next) : new AgentPage<T>(rows, null);

    /// <summary>App user id to the lowest customer id with it, so a person reads as one customer without their app user id</summary>
    private async Task<Dictionary<string, long>> PeopleAsync(CancellationToken ct) =>
        await db.Customers.AsNoTracking().Where(c => c.AppUserId != null && c.AppUserId != "")
            .GroupBy(c => c.AppUserId!)
            .Select(g => new { g.Key, Id = g.Min(c => c.Id) })
            .ToDictionaryAsync(x => x.Key, x => x.Id, ct);

    /// <summary>The customer id for a metrics customer key: <c>user:{appUserId}</c> in linked mode, else <c>{source}:{customerId}</c></summary>
    public static long Customer(string key, IReadOnlyDictionary<string, long> people)
    {
        var colon = key.IndexOf(':');
        var rest = colon < 0 ? key : key[(colon + 1)..];
        if (key.StartsWith("user:", StringComparison.Ordinal))
        {
            return people.TryGetValue(rest, out var id) ? id : 0;
        }

        return long.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out var customerId) ? customerId : 0;
    }
}
