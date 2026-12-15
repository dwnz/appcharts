using AppCharts.Model;

namespace AppCharts.Services.Connectors.Backend;

/// <summary>
/// Renewals that failed while the store keeps trying to charge them, from the store notifications in the app backend's
/// feed: Apple's billing retry (with or without a grace period) and Google's grace period and account hold. appcharts
/// counts the subscription as churned once its paid period ends (if the store collects, the history is rewritten so it
/// never churned), unless the app is set to keep them until the store gives up, as ChartMogul does.
/// </summary>
public static class PaymentRetries
{
    /// <summary>Apple retries for up to 60 days; Google's grace period and account hold together are no longer</summary>
    public static readonly TimeSpan Window = TimeSpan.FromDays(60);

    // Google's notificationType numbers
    private static readonly string[] GoogleFailed = ["5", "6"]; // on hold, in grace period
    private static readonly string[] GoogleSettled = ["1", "2", "3", "4", "7", "10", "12", "13"]; // recovered, renewed, cancelled, purchased, restarted, paused, revoked, expired

    public static readonly string[] GoogleTypes = [.. GoogleFailed, .. GoogleSettled];
    public static readonly string[] ApplePrefixes = ["DID_FAIL_TO_RENEW", "DID_RENEW", "SUBSCRIBED", "EXPIRED", "REFUND", "REVOKE"];

    /// <summary>true: a renewal failed and the store is retrying; false: it renewed, or ended; null: says nothing</summary>
    public static bool? Fails(Provider store, string? type) => store switch
    {
        Provider.Apple when type == null => null,
        Provider.Apple when type.StartsWith("DID_FAIL_TO_RENEW", StringComparison.Ordinal) => true,
        Provider.Apple when ApplePrefixes.Any(p => type.StartsWith(p, StringComparison.Ordinal)) => false,
        Provider.Google when GoogleFailed.Contains(type) => true,
        Provider.Google when GoogleSettled.Contains(type) => false,
        _ => null
    };

    /// <summary>
    /// The purchases whose payment is being retried now, with when the first failure of this run was received. A
    /// failure older than <see cref="Window"/> means the store has given up, even if no notice said so.
    /// <paramref name="replaced"/> are Google purchase tokens replaced by another.
    /// </summary>
    public static Dictionary<string, DateTime> Retrying(Provider store, IEnumerable<RenewalSettings.Change> changes, DateTime now,
        IReadOnlySet<string>? replaced = null)
    {
        var result = new Dictionary<string, DateTime>();
        foreach (var token in changes.Where(c => Fails(store, c.Type) != null).GroupBy(c => c.Token))
        {
            if (replaced?.Contains(token.Key) == true)
            {
                continue;
            }

            var ordered = token.OrderBy(c => c.Received).ThenBy(c => c.Id).ToList();
            if (Fails(store, ordered[^1].Type) != true)
            {
                continue;
            }

            // The first failure since the last time it renewed or ended
            var since = ordered[^1].Received;
            for (var i = ordered.Count - 1; i >= 0 && Fails(store, ordered[i].Type) == true; i--)
            {
                since = ordered[i].Received;
            }

            if (since > now - Window)
            {
                result[token.Key] = since;
            }
        }

        return result;
    }

    /// <summary>One stretch of retrying: from the first failed renewal until the store collected or gave up (null: still retrying)</summary>
    public record Run(DateTime Failed, DateTime? Settled);

    /// <summary>
    /// Every retry run for each purchase, oldest first. A run still open after <see cref="Window"/> ended then: the
    /// store has given up, even if no notice said so. A run left open on a Google purchase token that was <paramref name="replaced"/>
    /// by another is dropped: the new token carries on.
    /// </summary>
    public static Dictionary<string, List<Run>> Runs(Provider store, IEnumerable<RenewalSettings.Change> changes, DateTime now,
        IReadOnlySet<string>? replaced = null)
    {
        var result = new Dictionary<string, List<Run>>();
        foreach (var token in changes.Where(c => Fails(store, c.Type) != null).GroupBy(c => c.Token))
        {
            var runs = new List<Run>();
            DateTime? open = null;
            foreach (var c in token.OrderBy(c => c.Received).ThenBy(c => c.Id))
            {
                var fails = Fails(store, c.Type) == true;
                if (open != null && c.Received >= open.Value + Window)
                {
                    // The store gave up on that run long before this notice
                    runs.Add(new Run(open.Value, open.Value + Window));
                    open = null;
                }

                if (fails && open == null)
                {
                    open = c.Received;
                }
                else if (!fails && open != null)
                {
                    runs.Add(new Run(open.Value, c.Received));
                    open = null;
                }
            }

            if (open != null && replaced?.Contains(token.Key) != true)
            {
                runs.Add(new Run(open.Value, open.Value + Window <= now ? open.Value + Window : null));
            }

            if (runs.Count > 0)
            {
                result[token.Key] = runs;
            }
        }

        return result;
    }
}
