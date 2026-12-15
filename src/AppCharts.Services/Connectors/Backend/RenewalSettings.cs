using AppCharts.Model;
using AppCharts.Services.Ledger;

namespace AppCharts.Services.Connectors.Backend;

/// <summary>
/// Whether each Apple or Google subscription will renew, from the store notifications in the app backend's feed. The
/// stores' own reports don't say, so without this only Stripe subscriptions show as set to cancel.
/// </summary>
public static class RenewalSettings
{
    /// <summary>A notification that sets whether a purchase renews</summary>
    public record Change(string Token, string? Type, DateTime Received, long Id);

    // Google's notificationType numbers
    private const string GoogleRecovered = "1", GoogleRenewed = "2", GoogleCanceled = "3", GooglePurchased = "4", GoogleRestarted = "7";

    public static readonly string[] GoogleTypes = [GoogleRecovered, GoogleRenewed, GoogleCanceled, GooglePurchased, GoogleRestarted];
    public static readonly string[] ApplePrefixes = ["DID_CHANGE_RENEWAL_STATUS", "SUBSCRIBED", "DID_RENEW"];

    /// <summary>true: set not to renew; false: renewing (turned back on, renewed or bought again); null: says nothing</summary>
    public static bool? TurnsOff(Provider store, string? type) => store switch
    {
        Provider.Apple when type == "DID_CHANGE_RENEWAL_STATUS/AUTO_RENEW_DISABLED" => true,
        Provider.Apple when type == "DID_CHANGE_RENEWAL_STATUS/AUTO_RENEW_ENABLED" => false,
        Provider.Apple when type != null && (type.StartsWith("SUBSCRIBED") || type.StartsWith("DID_RENEW")) => false,
        Provider.Google when type == GoogleCanceled => true,
        Provider.Google when type is GoogleRecovered or GoogleRenewed or GooglePurchased or GoogleRestarted => false,
        _ => null
    };

    /// <summary>
    /// The purchases whose latest renewal notification turned renewal off, with when it did. <paramref name="replaced"/>
    /// are Google purchase tokens replaced by another (a plan change): the newer purchase carries on, so the old one's
    /// cancellation doesn't count.
    /// </summary>
    public static Dictionary<string, DateTime> Off(Provider store, IEnumerable<Change> changes, IReadOnlySet<string>? replaced = null)
    {
        var off = new Dictionary<string, DateTime>();
        foreach (var token in changes.Where(c => TurnsOff(store, c.Type) != null).GroupBy(c => c.Token))
        {
            var latest = token.OrderBy(c => c.Received).ThenBy(c => c.Id).Last();
            if (TurnsOff(store, latest.Type) == true && replaced?.Contains(token.Key) != true)
            {
                off[token.Key] = latest.Received;
            }
        }

        return off;
    }

    /// <summary>
    /// Marks each subscription set not to renew (keyed by the subscription's external id): a paying one becomes
    /// Cancelled, as Stripe's do, and keeps its MRR until its period ends; a trial stays a trial. Both get the date it
    /// was turned off. Returns how many were marked.
    /// A payment after the notice means renewal was turned back on, or the subscription bought again (Apple keeps
    /// the same original transaction id when someone resubscribes), even if no notice said so: the notice no longer counts.
    /// </summary>
    public static int Apply(NormalizedBatch batch, IReadOnlyDictionary<string, DateTime> offBySubscription)
    {
        var lastPaid = batch.Transactions
            .Where(t => t.Type == TransactionType.Payment && t.SubscriptionExternalId != null)
            .GroupBy(t => t.SubscriptionExternalId!)
            .ToDictionary(g => g.Key, g => g.Max(t => t.Occurred));
        var marked = 0;
        for (var i = 0; i < batch.Subscriptions.Count; i++)
        {
            var s = batch.Subscriptions[i];
            // A notice from before this subscription started is about an earlier purchase
            if (!offBySubscription.TryGetValue(s.ExternalId, out var when) || when < s.Started.AddDays(-1) || s.Ended != null ||
                (lastPaid.TryGetValue(s.ExternalId, out var paid) && paid > when))
            {
                continue;
            }

            if (s.Status == SubscriptionStatus.Active)
            {
                batch.Subscriptions[i] = s with { Status = SubscriptionStatus.Cancelled, CancelRequested = when };
                marked++;
            }
            else if (s.Status == SubscriptionStatus.Trialing)
            {
                batch.Subscriptions[i] = s with { CancelRequested = when };
                marked++;
            }
        }

        return marked;
    }
}
