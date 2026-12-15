using System.Text.Json;
using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Services.Connectors.Apple;
using Microsoft.EntityFrameworkCore;

namespace AppCharts.Services.Connectors.Backend;

/// <summary>What the store connections read from the app backend: its store notifications and its subscription ids export</summary>
public class BackendFeed(AppDbContext db)
{
    /// <summary>
    /// How long a payment The app backend reported counts as pending without the store's data confirming it. Apple's and
    /// Google's data lags a day or two; after this the notification is assumed wrong (or the store's data incomplete).
    /// </summary>
    public static readonly TimeSpan PendingWindow = TimeSpan.FromDays(7);

    public Task<List<StoreEvent>> SinceAsync(Provider store, DateTime since, CancellationToken ct) =>
        db.StoreEvents.AsNoTracking()
            .Where(e => e.Store == store && e.Received >= since)
            .OrderBy(e => e.Received).ThenBy(e => e.Id)
            .ToListAsync(ct);

    /// <summary>
    /// The subscriptions set not to renew, by the subscription's external id (Apple: the original transaction id;
    /// Google: the base order id), with when renewal was turned off
    /// </summary>
    public async Task<Dictionary<string, DateTime>> RenewalOffAsync(Provider store, CancellationToken ct)
    {
        var query = db.StoreEvents.AsNoTracking().Where(e => e.Store == store && e.Token != null);
        query = store == Provider.Google
            ? query.Where(e => RenewalSettings.GoogleTypes.Contains(e.Type))
            : query.Where(e => e.Type != null && (e.Type.StartsWith("DID_CHANGE_RENEWAL_STATUS") || e.Type.StartsWith("SUBSCRIBED") ||
                                                  e.Type.StartsWith("DID_RENEW")));
        var changes = (await query.Select(e => new { e.Token, e.Type, e.Received, e.Id }).ToListAsync(ct))
            .Select(e => new RenewalSettings.Change(e.Token!, e.Type, e.Received, e.Id));
        if (store != Provider.Google)
        {
            return RenewalSettings.Off(store, changes);
        }

        // Google subscriptions are keyed by their base order id, which the token's orders give
        var orders = await GoogleOrdersAsync(ct);
        var replaced = orders.Where(o => o.Linked != null).Select(o => o.Linked!).ToHashSet();
        var baseByToken = orders.GroupBy(o => o.Token).ToDictionary(g => g.Key, g => Google.GoogleNormalizer.BaseOrder(g.First().Order));
        return RenewalSettings.Off(store, changes, replaced)
            .Where(o => baseByToken.ContainsKey(o.Key))
            .GroupBy(o => baseByToken[o.Key])
            .ToDictionary(g => g.Key, g => g.Max(o => o.Value));
    }

    /// <summary>
    /// Subscriptions whose renewal failed and the store is still retrying, by the subscription's external id (Apple: the
    /// original transaction id; Google: the base order id), with when it first failed
    /// </summary>
    public async Task<Dictionary<string, DateTime>> PaymentRetriesAsync(Provider store, DateTime now, CancellationToken ct)
    {
        // A failure, and anything that settled it, falls inside the window
        var changes = await RetryChangesAsync(store, now - PaymentRetries.Window, ct);
        if (store != Provider.Google)
        {
            return PaymentRetries.Retrying(store, changes, now);
        }

        var orders = await GoogleOrdersAsync(ct);
        var replaced = orders.Where(o => o.Linked != null).Select(o => o.Linked!).ToHashSet();
        var baseByToken = orders.GroupBy(o => o.Token).ToDictionary(g => g.Key, g => Google.GoogleNormalizer.BaseOrder(g.First().Order));
        return PaymentRetries.Retrying(store, changes, now, replaced)
            .Where(o => baseByToken.ContainsKey(o.Key))
            .GroupBy(o => baseByToken[o.Key])
            .ToDictionary(g => g.Key, g => g.Min(o => o.Value));
    }

    /// <summary>The notifications that start or settle a payment retry, since a time</summary>
    private async Task<List<RenewalSettings.Change>> RetryChangesAsync(Provider store, DateTime? since, CancellationToken ct)
    {
        var query = db.StoreEvents.AsNoTracking().Where(e => e.Store == store && e.Token != null);
        if (since != null)
        {
            query = query.Where(e => e.Received >= since);
        }

        query = store == Provider.Google
            ? query.Where(e => PaymentRetries.GoogleTypes.Contains(e.Type))
            : query.Where(e => e.Type != null && (e.Type.StartsWith("DID_FAIL_TO_RENEW") || e.Type.StartsWith("DID_RENEW") ||
                                                  e.Type.StartsWith("SUBSCRIBED") || e.Type.StartsWith("EXPIRED") ||
                                                  e.Type.StartsWith("REFUND") || e.Type.StartsWith("REVOKE")));
        return (await query.Select(e => new { e.Token, e.Type, e.Received, e.Id }).ToListAsync(ct))
            .Select(e => new RenewalSettings.Change(e.Token!, e.Type, e.Received, e.Id)).ToList();
    }

    /// <summary>
    /// Every payment retry run the feed has seen for a store, keyed by the ledger subscription's external id: Apple's
    /// original transaction id (a resubscribe split off under a reused id is <c>{id}:{first transaction}</c>, so match
    /// on the prefix too), Google's base order id.
    /// </summary>
    public async Task<Dictionary<string, List<PaymentRetries.Run>>> PaymentRetryRunsAsync(Provider store, DateTime now, CancellationToken ct)
    {
        var changes = await RetryChangesAsync(store, null, ct);
        if (store != Provider.Google)
        {
            return PaymentRetries.Runs(store, changes, now);
        }

        // A Google subscription keeps its base order across renewals and upgrades, each with its own purchase token
        var orders = await GoogleOrdersAsync(ct);
        var replaced = orders.Where(o => o.Linked != null).Select(o => o.Linked!).ToHashSet();
        var runs = PaymentRetries.Runs(store, changes, now, replaced);
        var baseByToken = orders.GroupBy(o => o.Token).ToDictionary(g => g.Key, g => Google.GoogleNormalizer.BaseOrder(g.First().Order));
        return runs.Where(r => baseByToken.ContainsKey(r.Key))
            .GroupBy(r => baseByToken[r.Key])
            .ToDictionary(g => g.Key, g => g.SelectMany(r => r.Value).OrderBy(r => r.Failed).ToList());
    }

    /// <summary>Every token (Apple original transaction id, Google purchase token) the app backend has had a notification for</summary>
    public async Task<List<string>> TokensAsync(Provider store, CancellationToken ct) =>
        await db.StoreEvents.AsNoTracking()
            .Where(e => e.Store == store && e.Token != null)
            .Select(e => e.Token!).Distinct().ToListAsync(ct);

    /// <summary>Google: every purchase token's latest order id and the token it replaced, from the notifications</summary>
    public async Task<List<(string Token, string Order, string? Linked)>> GoogleOrdersAsync(CancellationToken ct)
    {
        var rows = await db.StoreEvents.AsNoTracking()
            .Where(e => e.Store == Provider.Google && e.Token != null && e.TransactionId != null)
            .Select(e => new { e.Token, e.TransactionId, e.Detail })
            .ToListAsync(ct);
        return rows.Select(r =>
        {
            string? linked = null;
            using (var doc = JsonDocument.Parse(r.Detail))
            {
                if (doc.RootElement.TryGetProperty("purchase", out var p) && p.ValueKind == JsonValueKind.Object &&
                    p.TryGetProperty("linkedPurchaseToken", out var l) && l.ValueKind == JsonValueKind.String)
                {
                    linked = l.GetString();
                }
            }

            return (r.Token!, r.TransactionId!, linked);
        }).ToList();
    }

    /// <summary>Google: every notification for a purchase in a free trial</summary>
    public async Task<List<Google.GoogleTrial>> GoogleTrialsAsync(CancellationToken ct)
    {
        var rows = await db.StoreEvents.AsNoTracking()
            .Where(e => e.Store == Provider.Google && e.Token != null && e.TransactionId != null)
            .Select(e => new { e.Token, e.TransactionId, e.Received, e.Detail })
            .ToListAsync(ct);
        return rows.Select(r => Google.GooglePending.TrialOf(r.Token!, r.TransactionId!, r.Received, r.Detail))
            .Where(t => t != null).Select(t => t!).ToList();
    }

    /// <summary>Google order id → app user, from a ChartMogul connection (empty without one)</summary>
    public async Task<Dictionary<string, string>> ChartMogulGoogleLinksAsync(CancellationToken ct)
    {
        var payload = await db.RawImports.AsNoTracking()
            .Where(r => r.ObjectType == ChartMogul.ChartMogulConnector.GoogleLinks)
            .OrderByDescending(r => r.Fetched).ThenByDescending(r => r.Id)
            .Select(r => r.Payload).FirstOrDefaultAsync(ct);
        return payload == null ? [] : JsonSerializer.Deserialize<Dictionary<string, string>>(payload) ?? [];
    }

    /// <summary>
    /// Which of your users each purchase belongs to: the latest user links CSV uploaded to any connection (it's kept on
    /// the Apple one), then the user ids the feed sent with its events, for tokens the CSV doesn't have
    /// </summary>
    public async Task<List<UserLink>> UserLinksAsync(CancellationToken ct)
    {
        var payload = await db.RawImports.AsNoTracking()
            .Where(r => r.ObjectType == AppleHistoryNormalizer.UserLinks)
            .OrderByDescending(r => r.Fetched).ThenByDescending(r => r.Id)
            .Select(r => r.Payload).FirstOrDefaultAsync(ct);
        var links = payload == null ? [] : AppleHistoryNormalizer.ParseUserLinks(JsonSerializer.Deserialize<string>(payload) ?? "");
        return WithEventUsers(links, await EventUserLinksAsync(ct));
    }

    /// <summary>The user ids the feed sent: each store and token's latest</summary>
    public async Task<List<UserLink>> EventUserLinksAsync(CancellationToken ct)
    {
        var rows = await db.StoreEvents.AsNoTracking()
            .Where(e => e.Token != null && e.UserId != null)
            .OrderBy(e => e.Received).ThenBy(e => e.Id)
            .Select(e => new { e.Store, e.Token, e.UserId })
            .ToListAsync(ct);
        return rows.GroupBy(r => (r.Store, r.Token))
            .Select(g => new UserLink(g.Key.Store == Provider.Apple ? "apple" : "google", g.Key.Token!, g.Last().UserId!))
            .ToList();
    }

    /// <summary>The CSV's links, plus the feed's for tokens the CSV doesn't have</summary>
    public static List<UserLink> WithEventUsers(List<UserLink> csv, IEnumerable<UserLink> fromEvents)
    {
        var known = csv.Select(l => (l.Store, l.Token)).ToHashSet();
        return [.. csv, .. fromEvents.Where(l => !known.Contains((l.Store, l.Token)))];
    }
}
