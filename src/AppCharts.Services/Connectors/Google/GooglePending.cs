using System.Globalization;
using System.Text.Json;
using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Services.Connectors.Apple;
using AppCharts.Services.Ledger;

namespace AppCharts.Services.Connectors.Google;

/// <summary>
/// Adds what the app backend's Google notifications tell us to the ledger built from the reports:
/// <list type="bullet">
/// <item>A resubscribe or plan change (a new purchase token naming the one it replaced) joined to the earlier
/// subscription's customer, so it's a reactivation or a plan change rather than churn and new, as ChartMogul has it.</item>
/// <item>Each subscription's app user, from the purchase token your app holds (or the one it replaced), so
/// Linked mode joins Google subscribers to their other stores.</item>
/// <item>Free trials: when each started and ended, on the subscription the first payment then joins, or on a
/// subscription of its own for a trial that hasn't converted (yet).</item>
/// <item>A pending payment for each purchase or renewal in the last <see cref="Backend.BackendFeed.PendingWindow"/>
/// that isn't in a sales report yet, keyed by its order id so the report's row replaces it. Priced like the
/// subscription's last payment, or another on the same plan and currency, or else the plan's list price.</item>
/// </list>
/// </summary>
public static class GooglePending
{
    // Google's notificationType values that come with a charge
    private const string Recovered = "1", Renewed = "2", Purchased = "4";

    public static void Apply(NormalizedBatch batch, IReadOnlyList<StoreEvent> recent,
        IReadOnlyList<(string Token, string Order, string? Linked)> orders, IReadOnlyList<UserLink> userLinks,
        string? productsJson, DateTime asOf, IReadOnlyDictionary<string, string>? chartMogulLinks = null,
        IReadOnlyList<GoogleTrial>? trials = null)
    {
        Link(batch, orders, userLinks, chartMogulLinks, out var userByBase);
        var customerOf = Join(batch, orders);
        foreach (var (from, to) in ByUser(batch))
        {
            customerOf[from] = to;
        }

        // A base joined to another that then moved to its user goes there too
        foreach (var key in customerOf.Keys.ToList())
        {
            if (customerOf.TryGetValue(customerOf[key], out var further))
            {
                customerOf[key] = further;
            }
        }
        AddTrials(batch, trials ?? [], userByBase, customerOf, productsJson, asOf);
        AddPending(batch, recent, userByBase, customerOf, productsJson, asOf);
    }

    private static void Link(NormalizedBatch batch, IReadOnlyList<(string Token, string Order, string? Linked)> orders,
        IReadOnlyList<UserLink> userLinks, IReadOnlyDictionary<string, string>? chartMogulLinks,
        out Dictionary<string, string> userByBase)
    {
        var userByToken = AppleHistoryNormalizer.UserByToken(userLinks.Where(i => i.Store == "google"));
        var linkedByToken = new Dictionary<string, string>();
        foreach (var o in orders.Where(o => o.Linked != null))
        {
            linkedByToken[o.Token] = o.Linked!;
        }

        string? UserOf(string token)
        {
            // A resubscribe or plan change gets a new token that names the one it replaced
            for (var hops = 0; hops < 20 && token != null; hops++)
            {
                if (userByToken.TryGetValue(token, out var user))
                {
                    return user;
                }

                token = linkedByToken.GetValueOrDefault(token)!;
            }

            return null;
        }

        userByBase = new Dictionary<string, string>();
        foreach (var o in orders)
        {
            if (UserOf(o.Token) is { } user)
            {
                userByBase[GoogleNormalizer.BaseOrder(o.Order)] = user;
            }
        }

        var linked = 0;
        for (var i = 0; i < batch.Customers.Count; i++)
        {
            var c = batch.Customers[i];
            if (c.AppUserId == null && userByBase.TryGetValue(c.ExternalId, out var user))
            {
                batch.Customers[i] = c with { AppUserId = user };
                linked++;
            }
        }

        if (linked > 0)
        {
            batch.Warnings.Add($"Google: {linked} subscriptions linked to their app user through the app backend's notifications");
        }

        // ChartMogul has every order your app ever sent it, with its user: it fills in what the notifications can't
        if (chartMogulLinks is { Count: > 0 })
        {
            var fromChartMogul = new Dictionary<string, string>();
            foreach (var (order, user) in chartMogulLinks)
            {
                fromChartMogul.TryAdd(GoogleNormalizer.BaseOrder(order), user);
            }

            var viaChartMogul = 0;
            var differ = 0;
            for (var i = 0; i < batch.Customers.Count; i++)
            {
                var c = batch.Customers[i];
                if (!fromChartMogul.TryGetValue(c.ExternalId, out var user))
                {
                    continue;
                }

                if (c.AppUserId == null)
                {
                    batch.Customers[i] = c with { AppUserId = user };
                    userByBase[c.ExternalId] = user;
                    viaChartMogul++;
                }
                else if (c.AppUserId != user)
                {
                    differ++; // the app backend's own record wins
                }
            }

            batch.Warnings.Add($"Google: {viaChartMogul} more subscriptions linked to their app user through ChartMogul" +
                               (differ > 0 ? $"; {differ} where ChartMogul names a different user than the app backend (the app backend's kept)" : ""));
        }
    }

    /// <summary>
    /// Gives each subscription that replaced another (by its purchase token's linkedPurchaseToken) the customer of the
    /// earliest one in the chain the reports have. Returns base order → customer for each base that moved or could.
    /// </summary>
    private static Dictionary<string, string> Join(NormalizedBatch batch, IReadOnlyList<(string Token, string Order, string? Linked)> orders)
    {
        var baseByToken = new Dictionary<string, string>();
        foreach (var o in orders)
        {
            baseByToken[o.Token] = GoogleNormalizer.BaseOrder(o.Order);
        }

        var parent = new Dictionary<string, string>();
        foreach (var o in orders.Where(o => o.Linked != null))
        {
            if (baseByToken.TryGetValue(o.Linked!, out var earlier) && baseByToken[o.Token] is var later && later != earlier)
            {
                parent[later] = earlier;
            }
        }

        var customers = batch.Customers.ToDictionary(c => c.ExternalId);
        string Root(string b)
        {
            var root = b;
            var seen = new HashSet<string> { b };
            for (var at = b; parent.TryGetValue(at, out var up) && seen.Add(up);)
            {
                at = up;
                if (customers.ContainsKey(up))
                {
                    root = up;
                }
            }

            return root;
        }

        var customerOf = new Dictionary<string, string>();
        foreach (var b in parent.Keys)
        {
            if (Root(b) is var root && root != b && customers.ContainsKey(root))
            {
                customerOf[b] = root;
            }
        }

        var moved = Move(batch, customerOf.Where(kv => customers.ContainsKey(kv.Key)).ToDictionary());
        if (moved > 0)
        {
            batch.Warnings.Add($"Google: {moved} resubscribes or plan changes joined to the customer of the subscription they replaced");
        }

        return customerOf;
    }

    /// <summary>
    /// One customer per app user, as ChartMogul has it when your app sends each Google purchase to ChartMogul with
    /// the user's id as the customer, so a user who resubscribes is the same customer there. Keyed <c>user:{id}</c>,
    /// as Apple's are. Returns base order → customer for the ones that moved.
    /// </summary>
    private static Dictionary<string, string> ByUser(NormalizedBatch batch)
    {
        var map = batch.Customers.Where(c => c.AppUserId != null && !c.ExternalId.StartsWith("user:", StringComparison.Ordinal))
            .ToDictionary(c => c.ExternalId, c => "user:" + c.AppUserId);
        var moved = Move(batch, map);
        var people = map.Values.Distinct().Count();
        if (moved > people)
        {
            batch.Warnings.Add($"Google: {moved} subscriptions are {people} app users: each user is one customer, as in ChartMogul");
        }

        return map;
    }

    /// <summary>Moves customers (and their subscriptions and transactions) to another customer id, merging them</summary>
    private static int Move(NormalizedBatch batch, Dictionary<string, string> map)
    {
        if (map.Count == 0)
        {
            return 0;
        }

        for (var i = 0; i < batch.Subscriptions.Count; i++)
        {
            if (map.TryGetValue(batch.Subscriptions[i].CustomerExternalId, out var to))
            {
                batch.Subscriptions[i] = batch.Subscriptions[i] with { CustomerExternalId = to };
            }
        }

        for (var i = 0; i < batch.Transactions.Count; i++)
        {
            if (map.TryGetValue(batch.Transactions[i].CustomerExternalId, out var to))
            {
                batch.Transactions[i] = batch.Transactions[i] with { CustomerExternalId = to };
            }
        }

        var customers = new Dictionary<string, NCustomer>();
        foreach (var c in batch.Customers)
        {
            var id = map.GetValueOrDefault(c.ExternalId) ?? c.ExternalId;
            var moved = c with { ExternalId = id };
            customers[id] = customers.TryGetValue(id, out var existing)
                ? existing with
                {
                    FirstSeen = moved.FirstSeen < existing.FirstSeen ? moved.FirstSeen : existing.FirstSeen,
                    AppUserId = existing.AppUserId ?? moved.AppUserId
                }
                : moved;
        }

        batch.Customers.Clear();
        batch.Customers.AddRange(customers.Values);
        return map.Count;
    }

    private static void AddPending(NormalizedBatch batch, IReadOnlyList<StoreEvent> recent, Dictionary<string, string> userByBase,
        Dictionary<string, string> customerOf, string? productsJson, DateTime asOf)
    {
        var plans = GoogleNormalizer.ParseProducts(productsJson);
        var confirmed = batch.Transactions.Select(t => t.ExternalId).ToHashSet();
        var subs = batch.Subscriptions.Select((s, i) => (s, i)).ToDictionary(x => x.s.ExternalId, x => x.i);
        int added = 0, unpriced = 0;
        foreach (var e in recent.OrderBy(e => e.Received))
        {
            if (e.Type is not (Recovered or Renewed or Purchased) || e.TransactionId is not { } order || confirmed.Contains(order))
            {
                continue;
            }

            using var doc = JsonDocument.Parse(e.Detail);
            if (!doc.RootElement.TryGetProperty("purchase", out var purchase) || purchase.ValueKind != JsonValueKind.Object ||
                !purchase.TryGetProperty("lineItems", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0)
            {
                continue;
            }

            var item = items[0];
            var expiry = Time(Str(item, "expiryTime"));
            if (expiry == null || expiry <= e.Received)
            {
                continue;
            }

            var sku = Str(item, "productId");
            var offer = item.TryGetProperty("offerDetails", out var od) && od.ValueKind == JsonValueKind.Object ? od : default;
            var basePlan = offer.ValueKind == JsonValueKind.Object ? Str(offer, "basePlanId") : null;
            var period = GoogleNormalizer.PlanPeriod(plans, sku, basePlan) ?? GoogleNormalizer.NamePeriod(sku, basePlan);
            if (InFreeTrial(purchase, e.Received))
            {
                continue;
            }

            var baseOrder = GoogleNormalizer.BaseOrder(order);
            var plan = basePlan is { Length: > 0 } ? $"{sku}:{basePlan}" : sku;
            var sub = subs.TryGetValue(baseOrder, out var si) ? batch.Subscriptions[si] : null;
            var subTxs = batch.Transactions.Where(t => t.SubscriptionExternalId == baseOrder && t.Type == TransactionType.Payment).ToList();
            var listPrice = ListPrice(item);

            // Priced like this subscription's last payment, or the latest on the same plan in the same currency
            var template = subTxs.Where(t => t.Verified && !t.IsProration).MaxBy(t => t.Occurred);
            if (template == null)
            {
                var samePlan = batch.Subscriptions.Where(s => s.Plan == plan).Select(s => s.ExternalId).ToHashSet();
                template = batch.Transactions
                    .Where(t => t.Verified && t.Type == TransactionType.Payment && !t.IsProration && t.Gross > 0 &&
                                t.SubscriptionExternalId != null && samePlan.Contains(t.SubscriptionExternalId) &&
                                (listPrice == null || t.Currency == listPrice.Value.Currency))
                    .MaxBy(t => t.Occurred);
            }

            string currency;
            long gross, tax;
            long? net;
            string? netCurrency;
            decimal? months = period?.MonthsValue;
            if (template != null)
            {
                (currency, gross, tax, net, netCurrency) = (template.Currency, template.Gross, template.Tax, template.Net, template.NetCurrency);
                months = template.PlanMonths ?? months;
            }
            else if (listPrice is { } lp && lp.Amount > 0)
            {
                // The list price includes any tax in tax-inclusive countries; net is a rough estimate until the report
                currency = lp.Currency;
                gross = Money.ToMinor(lp.Amount, currency);
                tax = 0;
                net = Money.ToMinor(lp.Amount * (1 - GoogleNormalizer.EstimatedFee), currency);
                netCurrency = currency;
            }
            else
            {
                unpriced++;
                continue;
            }

            // A renewal Google retried after a failed payment continues the period before
            var lastEnd = subTxs.Max(t => t.PeriodEnd);
            var start = lastEnd != null && e.Received > lastEnd && e.Received - lastEnd.Value <= GoogleNormalizer.RetryWindow
                ? lastEnd.Value
                : e.Received;
            var customer = sub?.CustomerExternalId ?? customerOf.GetValueOrDefault(baseOrder) ??
                (userByBase.TryGetValue(baseOrder, out var u) ? "user:" + u : baseOrder);
            batch.Transactions.Add(new NTransaction(order, customer, baseOrder, order, TransactionType.Payment, e.Received, start,
                expiry, currency, gross, tax, net, netCurrency, true, null, false, Provenance.BackendHint, false, months));
            confirmed.Add(order);
            added++;

            if (sub == null)
            {
                var interval = period?.Interval ?? (BillingInterval.Month, 1);
                if (batch.Customers.All(c => c.ExternalId != customer))
                {
                    batch.Customers.Add(new NCustomer(customer, null, null, userByBase.GetValueOrDefault(baseOrder), e.Received));
                }

                batch.Subscriptions.Add(new NSubscription(baseOrder, customer, sku, plan, interval.Item1, interval.Item2,
                    SubscriptionStatus.Active, e.Received, null, null, null, null));
                subs[baseOrder] = batch.Subscriptions.Count - 1;
            }
            else if (expiry >= asOf.AddDays(-1) && sub.Status != SubscriptionStatus.Active)
            {
                batch.Subscriptions[si] = sub with { Status = SubscriptionStatus.Active, Ended = null };
            }
        }

        if (added > 0)
        {
            batch.Warnings.Add($"Google: {added} payments from the app backend's notifications aren't in a sales report yet and count as pending");
        }

        if (unpriced > 0)
        {
            batch.Warnings.Add($"Google: {unpriced} payments in the app backend's notifications have no price to go on and aren't counted yet");
        }
    }

    /// <summary>The 7 day trial, with a day of slack for how Google rounds the first period </summary>
    private static readonly TimeSpan MaxTrialLength = TimeSpan.FromDays(8);

    /// <summary>
    /// Whether a purchase is in a free trial: Google's offer phase on each line item, where someone who switches plan
    /// part-way through a trial is in a proration period that started as a free trial. Where there's no offer phase
    /// (older purchases), a first period of about 8 days or less is a trial, which assumes paid plans are a month or more.
    /// </summary>
    public static bool InFreeTrial(JsonElement purchase, DateTime received)
    {
        if (!purchase.TryGetProperty("lineItems", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var phases = items.EnumerateArray()
            .Select(i => i.ValueKind == JsonValueKind.Object && i.TryGetProperty("offerPhase", out var p) && p.ValueKind == JsonValueKind.Object ? p : default)
            .Where(p => p.ValueKind == JsonValueKind.Object).ToList();
        if (phases.Count > 0)
        {
            return phases.Any(p => p.TryGetProperty("freeTrial", out _) ||
                                   (p.TryGetProperty("prorationPeriod", out var pr) && pr.ValueKind == JsonValueKind.Object &&
                                    Str(pr, "originalOfferPhaseType") == "FREE_TRIAL"));
        }

        var start = Time(Str(purchase, "startTime")) ?? received;
        var expiry = items.EnumerateArray().Select(i => Time(Str(i, "expiryTime"))).Max();
        return expiry != null && expiry.Value - start <= MaxTrialLength;
    }

    /// <summary>A app backend notification for a Google purchase in a free trial, or null</summary>
    public static GoogleTrial? TrialOf(string token, string order, DateTime received, string detail)
    {
        using var doc = JsonDocument.Parse(detail);
        if (!doc.RootElement.TryGetProperty("purchase", out var purchase) || purchase.ValueKind != JsonValueKind.Object ||
            !InFreeTrial(purchase, received) ||
            purchase.GetProperty("lineItems").EnumerateArray().Select(i => Time(Str(i, "expiryTime"))).Max() is not { } expiry)
        {
            return null;
        }

        var item = purchase.GetProperty("lineItems").EnumerateArray().FirstOrDefault();
        var offer = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("offerDetails", out var od) ? od : default;
        return new GoogleTrial(token, order, received, Time(Str(purchase, "startTime")), expiry,
            Str(item, "productId"), offer.ValueKind == JsonValueKind.Object ? Str(offer, "basePlanId") : null);
    }

    /// <summary>
    /// Puts each free trial the app backend was told about on its subscription (the base order the first payment renews from),
    /// or, for a trial with no payment, on a subscription of its own: trialing until it ends, then ended.
    /// </summary>
    private static void AddTrials(NormalizedBatch batch, IReadOnlyList<GoogleTrial> trials, Dictionary<string, string> userByBase,
        Dictionary<string, string> customerOf, string? productsJson, DateTime asOf)
    {
        if (trials.Count == 0)
        {
            return;
        }

        var plans = GoogleNormalizer.ParseProducts(productsJson);
        var subs = batch.Subscriptions.Select((s, i) => (s, i)).ToDictionary(x => x.s.ExternalId, x => x.i);
        // A base order with a charge of its own was paid for, not a trial (a paid purchase refunded within a week)
        var paidBases = batch.Transactions.Where(t => t.Type == TransactionType.Payment && t.Gross > 0 && t.ExternalId == t.SubscriptionExternalId)
            .Select(t => t.ExternalId).ToHashSet();
        int onPaid = 0, open = 0, lapsed = 0;
        foreach (var g in trials.GroupBy(t => GoogleNormalizer.BaseOrder(t.Order)))
        {
            var baseOrder = g.Key;
            if (paidBases.Contains(baseOrder))
            {
                continue;
            }

            var start = g.Min(t => t.Start ?? t.Received);
            // The latest notification has the trial's end as it stands (sooner if it was revoked)
            var end = g.MaxBy(t => t.Received)!.Expiry;
            if (end <= start)
            {
                continue;
            }

            if (subs.TryGetValue(baseOrder, out var si))
            {
                var sub = batch.Subscriptions[si];
                batch.Subscriptions[si] = sub with { TrialStart = start, TrialEnd = end };
                onPaid++;
                continue;
            }

            var latest = g.MaxBy(t => t.Received)!;
            var period = GoogleNormalizer.PlanPeriod(plans, latest.Sku, latest.BasePlan) ?? GoogleNormalizer.NamePeriod(latest.Sku, latest.BasePlan);
            var interval = period?.Interval ?? (BillingInterval.Month, 1);
            var user = userByBase.GetValueOrDefault(baseOrder);
            var customer = customerOf.GetValueOrDefault(baseOrder) ?? (user != null ? "user:" + user : baseOrder);
            if (batch.Customers.FindIndex(c => c.ExternalId == customer) is var ci and >= 0)
            {
                if (start < batch.Customers[ci].FirstSeen)
                {
                    batch.Customers[ci] = batch.Customers[ci] with { FirstSeen = start };
                }
            }
            else
            {
                batch.Customers.Add(new NCustomer(customer, null, null, user, start));
            }

            var trialing = end > asOf;
            var plan = latest.BasePlan is { Length: > 0 } bp ? $"{latest.Sku}:{bp}" : latest.Sku;
            batch.Subscriptions.Add(new NSubscription(baseOrder, customer, latest.Sku, plan, interval.Item1, interval.Item2,
                trialing ? SubscriptionStatus.Trialing : SubscriptionStatus.Ended, start, start, end, null, trialing ? null : end));
            subs[baseOrder] = batch.Subscriptions.Count - 1;
            if (trialing)
            {
                open++;
            }
            else
            {
                lapsed++;
            }
        }

        batch.Warnings.Add($"Google: free trials from the app backend's notifications: {onPaid} on subscriptions that went on to pay, " +
                           $"{open} still in their trial, {lapsed} that ended without a payment");
    }

    private static (string Currency, decimal Amount)? ListPrice(JsonElement item)
    {
        if (!item.TryGetProperty("autoRenewingPlan", out var plan) || plan.ValueKind != JsonValueKind.Object ||
            !plan.TryGetProperty("recurringPrice", out var price) || price.ValueKind != JsonValueKind.Object ||
            Str(price, "currencyCode") is not { } currency)
        {
            return null;
        }

        var units = decimal.TryParse(Str(price, "units") ?? "0", NumberStyles.Number, CultureInfo.InvariantCulture, out var u) ? u : 0;
        var nanos = decimal.TryParse(Str(price, "nanos") ?? "0", NumberStyles.Number, CultureInfo.InvariantCulture, out var n) ? n : 0;
        return (currency.ToUpperInvariant(), units + nanos / 1_000_000_000m);
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Number => v.GetRawText(),
                _ => null
            }
            : null;

    private static DateTime? Time(string? s) =>
        DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d)
            ? d
            : null;
}

/// <summary>A Google purchase in a free trial, from one of the app backend's notifications</summary>
public record GoogleTrial(string Token, string Order, DateTime Received, DateTime? Start, DateTime Expiry, string? Sku, string? BasePlan);
