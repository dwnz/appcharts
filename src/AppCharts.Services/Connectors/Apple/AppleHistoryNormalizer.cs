using System.Globalization;
using System.Text.Json;
using AppCharts.Model;
using AppCharts.Services.Ledger;
using AppCharts.Services.Metrics;
using CsvHelper;
using CsvHelper.Configuration;

namespace AppCharts.Services.Connectors.Apple;

/// <summary>
/// A row of your app's subscriptions (the user links CSV): which store, its token (Apple: original transaction id), and
/// the user. Retired: the row was ended when the purchase was recorded again (usually on another account) or by a
/// clean-up, which marked its token (text added around the id, such as "-DELETED-…" or "-OLD"); Token is the purchase id
/// without the marker.
/// </summary>
/// <param name="Status">Your app's status for it, when the CSV has it: a word such as <c>active</c>, <c>grace_period</c>,
/// <c>canceled</c> or <c>expired</c></param>
public record UserLink(string Store, string Token, string UserId, bool Retired = false, string? Status = null,
    DateTime? Expires = null, DateTime? TrialEnds = null)
{
    private static readonly HashSet<string> CurrentStatuses =
        new(["active", "trialing", "trial", "grace", "grace_period", "in_grace_period"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The app gives access: active, on trial or in a grace period</summary>
    public bool Current => !Retired && Status != null && CurrentStatuses.Contains(Status);
}

/// <summary>Apple's share paid out (proceeds ÷ customer price) per month and customer currency, from Subscriber reports</summary>
public record NetRatio(decimal Ratio, string ProceedsCurrency);

/// <summary>
/// Builds Apple's ledger from App Store Server API transaction histories, fetched for each original transaction id
/// your app holds. Unlike the Subscriber reports, these go back to each subscriber's first purchase and carry the
/// original transaction id, so each subscription is linked to its app user.
///
/// A subscription is an original transaction id (it stays the same across renewals and upgrades within the group). Apple
/// keeps it for a resubscribe too, but a purchase after the subscription lapsed starts a new subscription (see Runs). Each paid transaction covers purchaseDate to expiresDate. A revoked transaction is a full refund on
/// its revocation date. Family Sharing transactions and free trials carry no money. A renewal Apple charged on a retry
/// after a failed payment continues the subscription from where the last period ended.
///
/// Transactions don't include proceeds, so net is gross × the month's payout ratio from the Subscriber reports (the
/// nearest month's for older ones), marked estimated.
/// </summary>
public static partial class AppleHistoryNormalizer
{
    [System.Text.RegularExpressions.GeneratedRegex(@"\d{10,}")]
    private static partial System.Text.RegularExpressions.Regex RetiredAppleId();

    [System.Text.RegularExpressions.GeneratedRegex(@"sub_[A-Za-z0-9]+")]
    private static partial System.Text.RegularExpressions.Regex StripeSubscriptionId();

    /// <summary>An optional column: null when the export doesn't have it</summary>
    private static string? Field(CsvReader parser, string name) =>
        parser.HeaderRecord!.Contains(name) ? parser.GetField(name)?.Trim() : null;

    private static DateTime? Date(string? s) =>
        DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d)
            ? d
            : null;

    public const string TransactionHistory = "transaction_history";
    public const string UserLinks = "user_links";

    /// <summary>Apple's share under the Small Business Program (15% commission), for a currency no report has</summary>
    public const decimal DefaultNetRatio = 0.85m;

    /// <summary>How long Apple keeps retrying a failed renewal</summary>
    public static readonly TimeSpan BillingRetryWindow = TimeSpan.FromDays(60);

    public static List<UserLink> ParseUserLinks(string csv)
    {
        using var reader = new StringReader(csv);
        using var parser = new CsvReader(reader, new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            BadDataFound = null, MissingFieldFound = null, TrimOptions = TrimOptions.Trim,
            PrepareHeaderForMatch = a => a.Header.Trim().ToLowerInvariant()
        });
        var result = new List<UserLink>();
        if (!parser.Read() || !parser.ReadHeader())
        {
            return result;
        }

        while (parser.Read())
        {
            var store = parser.GetField("store")?.Trim().ToLowerInvariant();
            var token = parser.GetField("token")?.Trim();
            var user = parser.GetField("user_id")?.Trim();
            if (string.IsNullOrEmpty(store) || string.IsNullOrEmpty(token) || string.IsNullOrEmpty(user))
            {
                continue;
            }

            var status = Field(parser, "status") is { Length: > 0 } st ? st : null;
            var expires = Date(Field(parser, "expires"));
            var trialEnds = Date(Field(parser, "trialends"));
            if (store == "apple" && !token.All(char.IsAsciiDigit))
            {
                // A marked row: text added before or after the id, such as "-DELETED-2024-3-1", "-OLD" or a date.
                // The purchase id is the run of 10+ digits (a date's parts are at most 4).
                if (RetiredAppleId().Match(token) is { Success: true } id)
                {
                    result.Add(new UserLink(store, id.Value, user, true, status, expires, trialEnds));
                }
            }
            else if (store == "stripe" && StripeSubscriptionId().Match(token) is { Success: true } sub && sub.Value != token)
            {
                result.Add(new UserLink(store, sub.Value, user, true, status, expires, trialEnds));
            }
            else
            {
                result.Add(new UserLink(store, token, user, false, status, expires, trialEnds));
            }
        }

        return result;
    }

    /// <summary>
    /// The app user for each token. Where a purchase has several rows (it moved between accounts), the current
    /// row's user; if every row is retired, the latest one's (the export is in row order).
    /// </summary>
    public static Dictionary<string, string> UserByToken(IEnumerable<UserLink> ids) =>
        ids.Select((id, order) => (id, order))
            .GroupBy(x => x.id.Token)
            .ToDictionary(g => g.Key, g => g.OrderBy(x => x.id.Retired ? 0 : 1).ThenBy(x => x.order).Last().id.UserId);

    /// <summary>The latest expiry in a stored history, or null for an empty one</summary>
    public static DateTime? LatestExpiry(string history)
    {
        using var doc = JsonDocument.Parse(history);
        return doc.RootElement.ValueKind != JsonValueKind.Array
            ? null
            : doc.RootElement.EnumerateArray().Select(t => Ms(t, "expiresDate")).Max();
    }

    /// <summary>
    /// The app user of each original transaction id, from histories stored by the app token they were fetched
    /// for. A history is the whole Apple account's, so it can hold other subscriptions: the token's own subscription
    /// (the one whose original id, or one of whose transaction ids, is the token) goes to the token's user first; the
    /// account's other subscriptions go to them too unless another token claims them.
    /// </summary>
    public static Dictionary<string, string> LinkUsers(IEnumerable<(string Token, string History)> histories,
        IReadOnlyDictionary<string, string> userByToken)
    {
        var direct = new Dictionary<string, string>();
        var account = new Dictionary<string, string>();
        foreach (var (token, history) in histories)
        {
            if (!userByToken.TryGetValue(token, out var user))
            {
                continue;
            }

            using var doc = JsonDocument.Parse(history);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var t in doc.RootElement.EnumerateArray())
            {
                var original = Str(t, "originalTransactionId") ?? Str(t, "transactionId");
                if (original == null)
                {
                    continue;
                }

                if (original == token || Str(t, "transactionId") == token)
                {
                    direct[original] = user;
                }
                else
                {
                    account.TryAdd(original, user);
                }
            }
        }

        foreach (var (original, user) in account)
        {
            direct.TryAdd(original, user);
        }

        return direct;
    }

    /// <summary>The token the pending transactions are given in place of a history's</summary>
    public const string PendingToken = "backend-pending";

    /// <summary>
    /// The transactions in the app backend's notifications (each the notification's decoded transaction, the same shape as
    /// a history's) that no stored history has yet, as one extra history, and their ids. Null when there are none.
    /// </summary>
    public static (string? History, HashSet<string> Ids) PendingHistory(IEnumerable<string> histories, IEnumerable<string> notifications)
    {
        var known = new HashSet<string>();
        foreach (var history in histories)
        {
            using var doc = JsonDocument.Parse(history);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var t in doc.RootElement.EnumerateArray())
            {
                if (Str(t, "transactionId") is { } id)
                {
                    known.Add(id);
                }
            }
        }

        var pending = new List<JsonElement>();
        var ids = new HashSet<string>();
        foreach (var json in notifications)
        {
            using var doc = JsonDocument.Parse(json);
            var t = doc.RootElement;
            if (t.ValueKind == JsonValueKind.Object && Str(t, "transactionId") is { } id && !known.Contains(id) && ids.Add(id))
            {
                pending.Add(t.Clone());
            }
        }

        return pending.Count == 0 ? (null, ids) : (JsonSerializer.Serialize(pending), ids);
    }

    /// <summary>Marks the payments (and refunds of them) that came only from the app backend's notifications as pending</summary>
    public static void MarkPending(NormalizedBatch batch, IReadOnlySet<string> pendingIds)
    {
        if (pendingIds.Count == 0)
        {
            return;
        }

        var count = 0;
        for (var i = 0; i < batch.Transactions.Count; i++)
        {
            var t = batch.Transactions[i];
            if (pendingIds.Contains(t.ExternalId) || (t.RefundOf != null && pendingIds.Contains(t.RefundOf)))
            {
                batch.Transactions[i] = t with { Provenance = Provenance.BackendHint, Verified = false };
                count += t.Type == TransactionType.Payment ? 1 : 0;
            }
        }

        if (count > 0)
        {
            batch.Warnings.Add($"Apple: {count} payments from the app backend's notifications aren't in Apple's data yet and count as pending");
        }
    }

    /// <summary>
    /// Splits one original transaction id's transactions where the customer let it lapse and later bought it again:
    /// Apple keeps the same original transaction id when someone resubscribes, but it's a new subscription. A renewal
    /// that went through on a retry after a failed payment isn't a lapse, and nor is a change of plan.
    /// </summary>
    public static List<List<JsonElement>> Runs(List<JsonElement> ordered)
    {
        var runs = new List<List<JsonElement>>();
        DateTime? lastEnd = null;
        foreach (var t in ordered)
        {
            var start = Ms(t, "purchaseDate");
            var retry = Str(t, "transactionReason") == "RENEWAL" && lastEnd != null && start - lastEnd <= BillingRetryWindow;
            if (runs.Count == 0 || (start != null && lastEnd != null && start > lastEnd.Value.Add(LapseTolerance) && !retry))
            {
                runs.Add([]);
            }

            runs[^1].Add(t);
            if (Ms(t, "expiresDate") is { } end && end > (start ?? end) && (lastEnd == null || end > lastEnd))
            {
                lastEnd = end;
            }
        }

        return runs;
    }

    /// <summary>A purchase this soon after the last period ended still continues it</summary>
    private static readonly TimeSpan LapseTolerance = TimeSpan.FromDays(1);

    public static NormalizedBatch Normalize(IEnumerable<string> histories, IReadOnlyDictionary<string, string> userByOriginalId,
        IReadOnlyDictionary<(string Month, string Currency), NetRatio> ratios, DateTime now)
    {
        var batch = new NormalizedBatch();
        var txs = new Dictionary<string, JsonElement>();
        foreach (var history in histories)
        {
            using var doc = JsonDocument.Parse(history);
            foreach (var t in doc.RootElement.EnumerateArray())
            {
                if (Str(t, "transactionId") is { } id)
                {
                    txs[id] = t.Clone();
                }
            }
        }

        var subs = txs.Values
            .Where(t => Str(t, "type") == "Auto-Renewable Subscription")
            .Where(t => Str(t, "environment") is null or "Production")
            .Where(t => Str(t, "inAppOwnershipType") != "FAMILY_SHARED")
            .GroupBy(t => Str(t, "originalTransactionId") ?? Str(t, "transactionId")!)
            .ToList();

        // Where a transaction has no price (older ones may not), use the usual price of the product in that currency
        var usualPrice = txs.Values.Where(t => Long(t, "price") > 0)
            .GroupBy(t => (Str(t, "productId"), Str(t, "currency")))
            .ToDictionary(g => g.Key, g => g.GroupBy(t => Long(t, "price")).OrderByDescending(p => p.Count()).First().Key);

        // A subscription that never paid (a trial that didn't convert) has no paid period to take its interval from: use the
        // usual interval of paid periods of the same product, so an annual trial isn't counted as a monthly one. Only the
        // subscriptions counted below (no sandbox or Family Sharing), and only standard periods: an offer (pay up front for
        // several months, say) can run longer or shorter than the plan renews
        var usualInterval = subs.SelectMany(s => s)
            .Where(t => Long(t, "price") > 0 && Str(t, "productId") != null && Ms(t, "expiresDate") > Ms(t, "purchaseDate"))
            .Where(t => Long(t, "offerType") == null && Str(t, "offerDiscountType") == null)
            .GroupBy(t => Str(t, "productId")!)
            .ToDictionary(g => g.Key, g => g.GroupBy(t => IntervalOf(Ms(t, "expiresDate")!.Value - Ms(t, "purchaseDate")!.Value))
                .OrderByDescending(p => p.Count()).First().Key);

        int noPrice = 0, unlinked = 0, estimatedFallback = 0, retried = 0;
        var customers = new Dictionary<string, (DateTime First, string? UserId)>();
        foreach (var sub in subs)
        {
            var originalId = sub.Key;
            var appUserId = userByOriginalId.GetValueOrDefault(originalId);
            if (appUserId == null)
            {
                unlinked++;
            }

            var customerId = appUserId != null ? $"user:{appUserId}" : $"apple:{originalId}";
            var runs = Runs(sub.OrderBy(t => Long(t, "purchaseDate")).ToList());
            for (var r = 0; r < runs.Count; r++)
            {
                var ordered = runs[r];
                // The latest keeps the original transaction id, which renewal notices and your app's backend use
                var subscriptionId = r == runs.Count - 1 ? originalId : $"{originalId}:{Str(ordered[0], "transactionId")}";
                DateTime? trialStart = null, trialEnd = null, lastEnd = null;
                string? product = null;
                var interval = (BillingInterval.Month, 1);
                var paid = false;

                foreach (var t in ordered)
                {
                    var id = Str(t, "transactionId")!;
                    var start = Ms(t, "purchaseDate")!.Value;
                    var end = Ms(t, "expiresDate");
                    product = Str(t, "productId");
                    var isTrial = Str(t, "offerDiscountType") == "FREE_TRIAL" || (Long(t, "offerType") == 1 && Long(t, "price") == 0);
                    if (isTrial)
                    {
                        trialStart ??= start;
                        trialEnd = end;
                        continue;
                    }

                    if (end == null || end <= start)
                    {
                        continue;
                    }

                    var currency = Str(t, "currency")?.ToUpperInvariant();
                    var price = Long(t, "price");
                    if ((price == null || currency == null) && usualPrice.TryGetValue((product, Str(t, "currency")), out var usual))
                    {
                        price = usual;
                    }

                    if (price is null or <= 0 || currency == null)
                    {
                        noPrice++;
                        continue;
                    }

                    var major = price.Value / 1000m;
                    var gross = Money.ToMinor(major, currency);
                    var (ratio, netCurrency, fallback) = Ratio(ratios, start, currency);
                    if (fallback)
                    {
                        estimatedFallback++;
                    }

                    var net = Money.ToMinor(major * ratio, netCurrency);
                    interval = IntervalOf(end.Value - start);

                    // Apple retries a failed renewal for up to 60 days; when it succeeds, the new period starts that day.
                    // The customer never cancelled, so the period is counted from the end of the last one: no churn and
                    // reactivation for the gap. (A customer who comes back themselves is a PURCHASE, not a RENEWAL.)
                    var periodStart = start;
                    if (Str(t, "transactionReason") == "RENEWAL" && lastEnd != null && start > lastEnd &&
                        start - lastEnd.Value <= BillingRetryWindow)
                    {
                        periodStart = lastEnd.Value;
                        retried++;
                    }

                    batch.Transactions.Add(new NTransaction(id, customerId, subscriptionId, id, TransactionType.Payment, start, periodStart,
                        end, currency, gross, 0, net, netCurrency, true, null, false, Provenance.Api, true,
                        MetricsEngine.Months(interval.Item1, interval.Item2)));
                    paid = true;
                    if (lastEnd == null || end > lastEnd)
                    {
                        lastEnd = end;
                    }

                    if (Ms(t, "revocationDate") is { } revoked)
                    {
                        batch.Transactions.Add(new NTransaction(id + ":revoked", customerId, subscriptionId, id, TransactionType.Refund,
                            revoked, null, null, currency, -gross, 0, -net, netCurrency, true, id, true, Provenance.Api, true));
                    }
                }

                var first = (r == 0 ? Ms(ordered[0], "originalPurchaseDate") : null) ?? Ms(ordered[0], "purchaseDate")!.Value;
                if (!customers.TryGetValue(customerId, out var c) || first < c.First)
                {
                    customers[customerId] = (first, appUserId);
                }

                SubscriptionStatus status;
                DateTime? ended = null;
                if (paid)
                {
                    status = lastEnd >= now.AddDays(-1) ? SubscriptionStatus.Active : SubscriptionStatus.Ended;
                    ended = status == SubscriptionStatus.Ended ? lastEnd : null;
                }
                else
                {
                    if (product != null && usualInterval.TryGetValue(product, out var usualPeriod))
                    {
                        interval = usualPeriod;
                    }

                    status = trialEnd >= now ? SubscriptionStatus.Trialing : SubscriptionStatus.Ended;
                    ended = status == SubscriptionStatus.Ended ? trialEnd ?? first : null;
                }

                batch.Subscriptions.Add(new NSubscription(subscriptionId, customerId, product, product, interval.Item1, interval.Item2, status,
                    first, trialStart, trialEnd, null, ended));
            }
        }

        foreach (var (id, (first, appUserId)) in customers)
        {
            batch.Customers.Add(new NCustomer(id, null, null, appUserId, first));
        }

        if (retried > 0)
        {
            batch.Warnings.Add($"Apple: {retried} renewals went through on a retry after a failed payment; each counts as continuous from the period before");
        }

        if (noPrice > 0)
        {
            batch.Warnings.Add($"Apple: {noPrice} transactions have no price and were left out");
        }

        if (unlinked > 0)
        {
            batch.Warnings.Add($"Apple: {unlinked} subscriptions aren't in the user links, so they aren't linked to a app user");
        }

        if (estimatedFallback > 0)
        {
            batch.Warnings.Add($"Apple: net for {estimatedFallback} transactions uses the nearest month's payout ratio (no Subscriber report that month)");
        }

        return batch;
    }

    private static (BillingInterval, int) IntervalOf(TimeSpan period) => period.TotalDays switch
    {
        < 10 => (BillingInterval.Week, 1),
        < 45 => (BillingInterval.Month, 1),
        < 75 => (BillingInterval.Month, 2),
        < 120 => (BillingInterval.Month, 3),
        < 250 => (BillingInterval.Month, 6),
        _ => (BillingInterval.Year, 1)
    };

    private static (decimal Ratio, string Currency, bool Fallback) Ratio(
        IReadOnlyDictionary<(string Month, string Currency), NetRatio> ratios, DateTime when, string currency)
    {
        var month = when.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        if (ratios.TryGetValue((month, currency), out var r))
        {
            return (r.Ratio, r.ProceedsCurrency, false);
        }

        var nearest = ratios.Where(x => x.Key.Currency == currency)
            .OrderBy(x => Math.Abs((DateTime.ParseExact(x.Key.Month, "yyyy-MM", CultureInfo.InvariantCulture) - when).TotalDays))
            .Select(x => x.Value).FirstOrDefault();
        // Only when the reports never saw the currency: Apple's Small Business Program commission, with no tax
        return nearest != null ? (nearest.Ratio, nearest.ProceedsCurrency, true) : (DefaultNetRatio, currency, true);
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? Long(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) ? l : null;

    private static DateTime? Ms(JsonElement e, string name) =>
        Long(e, name) is { } ms ? DateTime.UnixEpoch.AddMilliseconds(ms) : null;
}
