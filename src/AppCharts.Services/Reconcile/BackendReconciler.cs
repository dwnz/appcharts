using AppCharts.Model;
using AppCharts.Services.Connectors.Apple;

namespace AppCharts.Services.Reconcile;

/// <summary>A store subscription as appcharts has it, with the facts that explain why it is or isn't paying</summary>
/// <param name="Paying">Has live MRR today (Linked mode)</param>
/// <param name="PaidThrough">The end of the latest paid period</param>
/// <param name="Refunded">The latest money movement was a refund or chargeback</param>
public record ReconSubscription(long Id, long CustomerId, Provider Source, string ExternalId, SubscriptionStatus Status, string? AppUserId,
    bool Paying, DateTime? LastPayment, DateTime? PaidThrough, DateTime? TrialEnd, DateTime? Ended, bool Refunded);

public enum ReconSide
{
    /// <summary>Your app gives the person access, appcharts doesn't count them as paying</summary>
    BackendOnly = 1,

    /// <summary>appcharts counts them as paying, your app doesn't give them access</summary>
    AppChartsOnly = 2
}

public enum ReconReason
{
    OnTrial = 1,
    InBillingRetry = 2,
    Refunded = 3,
    StoreEnded = 4,
    NotInStoreData = 5,
    NotCountedAsPaying = 6,

    /// <summary>The store says it ended and the app backend's own expiry has passed, but the app still says Active</summary>
    BackendMissedExpiry = 7,

    /// <summary>An Apple sandbox or TestFlight purchase (ids start 2000000), which production never has</summary>
    Sandbox = 8,
    BackendNotCurrent = 10,
    BackendOnlyRetired = 11,
    NoBackendRow = 12
}

public record ReconDifference(Provider Source, ReconSide Side, ReconReason Reason, string Token, string? AppUserId,
    string? BackendStatus, DateTime? BackendExpires, long? SubscriptionId, long? CustomerId, SubscriptionStatus? StoreStatus, DateTime? LastPayment,
    DateTime? PaidThrough, DateTime? TrialEnd);

/// <param name="Matched">Null where tokens can't be matched (Google: the app has purchase tokens, the reports have order ids)</param>
public record ReconSummary(string Store, int BackendCurrent, int BackendUsers, int AppChartsPaying, int? Matched,
    int? BackendOnly, int? AppChartsOnly);

public record ReconResult(List<ReconSummary> Summary, List<ReconDifference> Differences);

/// <summary>
/// Lines your app's subscriptions table up with the store data, subscription by subscription. Apple tokens are original
/// transaction ids and Stripe tokens are subscription ids, so both match appcharts' subscription ids exactly. Google
/// tokens are purchase tokens, which the reports don't have, so Google is compared by count only.
/// </summary>
public static class BackendReconciler
{
    /// <summary>The stores AppCharts has data for. Any other store name in the user links is counted on your app's side only.</summary>
    public static readonly string[] Stores = ["apple", "stripe", "google"];

    public static ReconResult Reconcile(IReadOnlyList<UserLink> links, IReadOnlyList<ReconSubscription> subscriptions,
        DateTime now)
    {
        var summary = new List<ReconSummary>();
        var differences = new List<ReconDifference>();

        foreach (var store in Stores.Concat(links.Select(n => n.Store).Distinct().Except(Stores).Order(StringComparer.Ordinal)))
        {
            var rows = links.Where(n => n.Store == store).ToList();
            var current = rows.Where(n => n.Current).GroupBy(n => n.Token).Select(g => g.Last()).ToList();
            var users = current.Select(n => n.UserId).Distinct().Count();
            var source = Source(store);
            var paying = source == null ? [] : subscriptions.Where(s => s.Source == source && s.Paying).ToList();

            if (source is not (Provider.Apple or Provider.Stripe))
            {
                if (current.Count > 0 || paying.Count > 0)
                {
                    summary.Add(new ReconSummary(store, current.Count, users, paying.Count, null, null, null));
                }

                continue;
            }

            var byToken = subscriptions.Where(s => s.Source == source)
                .GroupBy(s => s.ExternalId)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.Paying).ThenByDescending(s => s.PaidThrough).First());
            var currentTokens = current.Select(n => n.Token).ToHashSet();
            var rowsByToken = rows.GroupBy(n => n.Token).ToDictionary(g => g.Key, g => g.ToList());
            var matched = 0;

            foreach (var n in current)
            {
                byToken.TryGetValue(n.Token, out var s);
                if (s is { Paying: true })
                {
                    matched++;
                    continue;
                }

                differences.Add(new ReconDifference(source.Value, ReconSide.BackendOnly, WhyNotPaying(s, n, now), n.Token, n.UserId,
                    n.Status, n.Expires, s?.Id, s?.CustomerId, s?.Status, s?.LastPayment, s?.PaidThrough, s?.TrialEnd ?? n.TrialEnds));
            }

            foreach (var s in paying.Where(s => !currentTokens.Contains(s.ExternalId)))
            {
                rowsByToken.TryGetValue(s.ExternalId, out var tokenRows);
                var live = tokenRows?.LastOrDefault(r => !r.Retired);
                var row = live ?? tokenRows?.LastOrDefault();
                var reason = live != null ? ReconReason.BackendNotCurrent
                    : tokenRows != null ? ReconReason.BackendOnlyRetired
                    : ReconReason.NoBackendRow;
                differences.Add(new ReconDifference(source.Value, ReconSide.AppChartsOnly, reason, s.ExternalId,
                    row?.UserId ?? s.AppUserId, row?.Status, row?.Expires, s.Id, s.CustomerId, s.Status, s.LastPayment, s.PaidThrough,
                    s.TrialEnd));
            }

            summary.Add(new ReconSummary(store, current.Count, users, paying.Count, matched, current.Count - matched,
                paying.Count(s => !currentTokens.Contains(s.ExternalId))));
        }

        return new ReconResult(summary,
            differences.OrderBy(d => d.Source).ThenBy(d => d.Side).ThenBy(d => d.Reason).ThenBy(d => d.Token, StringComparer.Ordinal)
                .ToList());
    }

    private static ReconReason WhyNotPaying(ReconSubscription? s, UserLink n, DateTime now)
    {
        if (s == null)
        {
            return n.TrialEnds > now ? ReconReason.OnTrial
                : n.Store == "apple" && n.Token.StartsWith("2000000", StringComparison.Ordinal) ? ReconReason.Sandbox
                : ReconReason.NotInStoreData;
        }

        if (s.Status == SubscriptionStatus.Trialing || s.TrialEnd > now)
        {
            return ReconReason.OnTrial;
        }

        if (s.Refunded)
        {
            return ReconReason.Refunded;
        }

        if (s.Status == SubscriptionStatus.PastDue)
        {
            return ReconReason.InBillingRetry;
        }

        if (s.PaidThrough < now || s.Status is SubscriptionStatus.Ended or SubscriptionStatus.Cancelled)
        {
            return n.Expires < now ? ReconReason.BackendMissedExpiry : ReconReason.StoreEnded;
        }

        return ReconReason.NotCountedAsPaying;
    }

    public static Provider? Source(string store) => store switch
    {
        "apple" => Provider.Apple,
        "stripe" => Provider.Stripe,
        "google" => Provider.Google,
        _ => null
    };
}
