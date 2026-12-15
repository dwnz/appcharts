using AppCharts.Model;
using AppCharts.Services.Metrics;
using AppCharts.Services.Payouts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AppCharts.Web.Controllers;

public record PayoutDto(Provider Source, string Label, DateOnly PeriodStart, DateOnly PeriodEnd, DateOnly ExpectedDate, long Earned,
    long Expected, long Total, int Transactions, int ExpectedRenewals, PayoutStatus Status, bool NetEstimated);

public record PayoutsDto(DateOnly Today, string Currency, List<PayoutDto> Payouts, Dictionary<string, decimal> RenewalRates, int MissingFx);

/// <summary>Predicted store payouts, in the reporting currency (minor units). See <see cref="PayoutForecaster"/>.</summary>
[ApiController]
[Route("api/payouts")]
[Authorize]
public class PayoutsController(AppDbContext db, ITenantContext tenant, TimeProvider clock) : ControllerBase
{
    /// <param name="months">How many months of past payouts to include</param>
    [HttpGet]
    public async Task<PayoutsDto> Get([FromQuery] int months = 12, CancellationToken ct = default)
    {
        var org = await db.Organizations.AsNoTracking().SingleAsync(o => o.Id == tenant.OrgId, ct);
        var today = MetricsEngine.LocalDate(clock.GetUtcNow().UtcDateTime, TimeZoneInfo.FindSystemTimeZoneById(org.TimeZone));
        var showFrom = today.AddMonths(-Math.Clamp(months, 1, 36));
        var showTo = today.AddDays(70);

        // Older payments only matter as the last payment of a live annual subscription, or for the renewal rates
        var since = showFrom.AddMonths(-25).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var transactions = await db.Transactions.AsNoTracking()
            .Where(t => t.Verified && t.Occurred >= since)
            .Select(t => new PayoutTransaction(t.Source, t.SubscriptionId, t.Type, t.Occurred, t.PeriodStart, t.PeriodEnd, t.NetReporting,
                t.NetEstimated, t.AvailableOn))
            .ToListAsync(ct);
        var subscriptions = await db.Subscriptions.AsNoTracking()
            .Select(s => new PayoutSubscription(s.Id, s.Source, s.Status))
            .ToListAsync(ct);

        var f = PayoutForecaster.Forecast(transactions, subscriptions, today, showFrom, showTo);
        return new PayoutsDto(today, org.ReportingCurrency,
            f.Payouts.Select(p => new PayoutDto(p.Source, p.Label, p.PeriodStart, p.PeriodEnd, p.ExpectedDate, p.Earned, p.Expected,
                p.Total, p.Transactions, p.ExpectedRenewals, p.Status, p.NetEstimated)).ToList(),
            f.RenewalRates, f.MissingFx);
    }
}
