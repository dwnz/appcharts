using System.Text.Json;
using AppCharts.Model;
using AppCharts.Services.Connectors.Apple;
using AppCharts.Services.Metrics;
using AppCharts.Services.Reconcile;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AppCharts.Web.Controllers;

/// <param name="Uploaded">When the user links CSV was uploaded; null when there isn't one</param>
/// <param name="UploadConnectionId">The Apple connection that takes the upload, if there is one</param>
/// <param name="HasStatus">The export has your app's status column (the plain id export doesn't)</param>
public record ReconcileDto(DateTime? Uploaded, long? UploadConnectionId, bool HasStatus, List<ReconSummary> Summary,
    List<ReconDifference> Differences);

/// <summary>Your app's subscriptions table compared with the store data. See <see cref="BackendReconciler"/>.</summary>
[ApiController]
[Route("api/reconcile")]
[Authorize]
public class ReconcileController(AppDbContext db, ITenantContext tenant, TimeProvider clock) : ControllerBase
{
    [HttpGet]
    public async Task<ReconcileDto> Get(CancellationToken ct)
    {
        var uploadConnectionId = await db.Connections.AsNoTracking()
            .Where(c => c.Provider == Provider.Apple)
            .OrderBy(c => c.Id)
            .Select(c => (long?)c.Id)
            .FirstOrDefaultAsync(ct);
        var export = await db.RawImports.AsNoTracking()
            .Where(r => r.ObjectType == AppleHistoryNormalizer.UserLinks)
            .OrderByDescending(r => r.Fetched).ThenByDescending(r => r.Id)
            .Select(r => new { r.Fetched, r.Payload })
            .FirstOrDefaultAsync(ct);
        if (export == null)
        {
            return new ReconcileDto(null, uploadConnectionId, false, [], []);
        }

        var links = AppleHistoryNormalizer.ParseUserLinks(JsonSerializer.Deserialize<string>(export.Payload) ?? "");

        var org = await db.Organizations.AsNoTracking().SingleAsync(o => o.Id == tenant.OrgId, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var today = MetricsEngine.LocalDate(now, TimeZoneInfo.FindSystemTimeZoneById(org.TimeZone));

        var paying = (await db.MrrSegments.AsNoTracking()
                .Where(x => x.Mode == MetricsMode.Linked && x.Start <= today && x.End > today)
                .Select(x => x.SubscriptionId)
                .ToListAsync(ct))
            .ToHashSet();
        var transactions = (await db.Transactions.AsNoTracking()
                .Where(t => t.SubscriptionId != null && t.Type != TransactionType.OneOff)
                .Select(t => new { SubscriptionId = t.SubscriptionId!.Value, t.Type, t.Occurred, t.PeriodEnd, t.Gross })
                .ToListAsync(ct))
            .ToLookup(t => t.SubscriptionId);
        var subscriptions = (await db.Subscriptions.AsNoTracking()
                .Where(s => s.Source == Provider.Apple || s.Source == Provider.Stripe || s.Source == Provider.Google)
                .Select(s => new { s.Id, s.CustomerId, s.Source, s.ExternalId, s.Status, s.TrialEnd, s.Ended, s.Customer.AppUserId })
                .ToListAsync(ct))
            .Select(s =>
            {
                var t = transactions[s.Id].ToList();
                // A $0 invoice (Stripe's trial) isn't a payment
                var payments = t.Where(x => x.Type == TransactionType.Payment && x.Gross > 0).ToList();
                var latest = t.Where(x => x.Gross != 0).MaxBy(x => x.Occurred);
                return new ReconSubscription(s.Id, s.CustomerId, s.Source, s.ExternalId, s.Status, s.AppUserId, paying.Contains(s.Id),
                    payments.Count == 0 ? null : payments.Max(x => x.Occurred),
                    payments.Max(x => x.PeriodEnd), s.TrialEnd, s.Ended,
                    latest != null && latest.Type is TransactionType.Refund or TransactionType.Chargeback);
            })
            .ToList();

        var result = BackendReconciler.Reconcile(links, subscriptions, now);
        return new ReconcileDto(export.Fetched, uploadConnectionId, links.Any(n => n.Status != null), result.Summary,
            result.Differences);
    }
}
