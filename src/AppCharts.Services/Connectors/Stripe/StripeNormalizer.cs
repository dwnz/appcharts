using System.Text.Json;
using AppCharts.Model;
using AppCharts.Services.Ledger;

namespace AppCharts.Services.Connectors.Stripe;

/// <summary>
/// Turns raw Stripe objects (as JSON) into customers, subscriptions and ledger transactions. Pure, so it's tested with
/// sample payloads. Reads both the current API shape (2025 "basil" and later: invoice.parent, line.parent,
/// line.pricing, pretax_credit_amounts, taxes, invoice payments) and the older one (invoice.subscription,
/// line.price, discount_amounts, tax_amounts, invoice.charge), so older raw versions still rebuild.
///
/// Money rules:
/// - Gross for a line = amount − discounts and credits − tax included in the amount. Tax is kept separately.
/// - Net = the charge's balance transaction, in the settlement currency: the line's share of the amount, minus its
///   share of the fee. Stripe charges one fee per charge, so it's split pro rata across the invoice's lines.
/// - Charges with no invoice (one-off Checkout payments, say) become one-off transactions: never MRR.
/// </summary>
public static class StripeNormalizer
{
    public const string Customer = "customer";
    public const string Subscription = "subscription";
    public const string Invoice = "invoice";
    public const string InvoicePayment = "invoice_payment";
    public const string Charge = "charge";
    public const string Refund = "refund";
    public const string Dispute = "dispute";
    public const string Price = "price";

    public static readonly string[] ObjectTypes = [Customer, Subscription, Invoice, InvoicePayment, Charge, Refund, Dispute, Price];

    public static NormalizedBatch Normalize(IEnumerable<(string ObjectType, string Json)> raw)
    {
        var batch = new NormalizedBatch();
        var objects = raw.Select(r => (r.ObjectType, Doc: JsonDocument.Parse(r.Json).RootElement)).ToList();
        IEnumerable<JsonElement> Of(string type) => objects.Where(o => o.ObjectType == type).Select(o => o.Doc);

        // Plan length per price, so each payment is normalised by the plan it was charged on (plans change)
        var priceMonths = new Dictionary<string, decimal>();
        void AddPrice(JsonElement price)
        {
            var id = Str(price, "id");
            var (pi, pc) = Interval(price);
            if (id != null && (price.TryGetProperty("recurring", out var r) && r.ValueKind == JsonValueKind.Object ||
                               price.TryGetProperty("interval", out _)))
            {
                priceMonths[id] = Metrics.MetricsEngine.Months(pi, pc);
            }
        }

        foreach (var p in Of(Price))
        {
            AddPrice(p);
        }

        var customerIds = new HashSet<string>();
        foreach (var c in Of(Customer))
        {
            var id = Str(c, "id")!;
            if (Bool(c, "deleted"))
            {
                continue;
            }

            customerIds.Add(id);
            string? appUserId = null;
            if (c.TryGetProperty("metadata", out var md) && md.ValueKind == JsonValueKind.Object)
            {
                // Your app's user id, if it sets one in the customer's metadata when it creates the customer
                appUserId = Str(md, "UserId") ?? Str(md, "userId") ?? Str(md, "user_id");
            }

            batch.Customers.Add(new NCustomer(id, Str(c, "email"), Str(c, "name"), appUserId, Time(c, "created") ?? DateTime.UtcNow));
        }

        void EnsureCustomer(string id, DateTime seen)
        {
            if (customerIds.Add(id))
            {
                batch.Customers.Add(new NCustomer(id, null, null, null, seen));
                batch.Warnings.Add($"Customer {id} wasn't in the customer list (deleted?): added without details");
            }
        }

        foreach (var s in Of(Subscription))
        {
            var id = Str(s, "id")!;
            var customer = Id(s, "customer");
            if (customer == null)
            {
                batch.Warnings.Add($"Subscription {id} has no customer: skipped");
                continue;
            }

            var created = Time(s, "start_date") ?? Time(s, "created") ?? DateTime.UtcNow;
            EnsureCustomer(customer, created);

            JsonElement? price = null;
            if (s.TryGetProperty("items", out var items) && items.TryGetProperty("data", out var itemData) &&
                itemData.GetArrayLength() > 0)
            {
                foreach (var it in itemData.EnumerateArray())
                {
                    if (it.TryGetProperty("price", out var ip) && ip.ValueKind == JsonValueKind.Object)
                    {
                        AddPrice(ip);
                    }
                }

                var item = itemData[0];
                if (item.TryGetProperty("price", out var p) && p.ValueKind == JsonValueKind.Object)
                {
                    price = p;
                }
                else if (item.TryGetProperty("plan", out var plan) && plan.ValueKind == JsonValueKind.Object)
                {
                    price = plan;
                }
            }

            var (interval, count) = Interval(price);
            var status = Str(s, "status") switch
            {
                "trialing" => SubscriptionStatus.Trialing,
                "active" => SubscriptionStatus.Active,
                "past_due" or "unpaid" => SubscriptionStatus.PastDue,
                "canceled" or "incomplete_expired" => SubscriptionStatus.Ended,
                "incomplete" => SubscriptionStatus.Incomplete,
                "paused" => SubscriptionStatus.Paused,
                _ => SubscriptionStatus.Active
            };

            var ended = Time(s, "ended_at");
            if (status == SubscriptionStatus.Ended && ended == null)
            {
                ended = Time(s, "canceled_at");
            }

            var cancelRequested = Time(s, "canceled_at") ?? Time(s, "cancel_at");
            if (status != SubscriptionStatus.Ended && cancelRequested != null)
            {
                status = SubscriptionStatus.Cancelled;
            }

            batch.Subscriptions.Add(new NSubscription(id, customer,
                price == null ? null : Id(price.Value, "product"),
                price == null ? null : Str(price.Value, "id"),
                interval, count, status, created, Time(s, "trial_start"), Time(s, "trial_end"), cancelRequested, ended));
        }

        // Payment plumbing: invoice -> payment intent / charge -> balance transaction
        var charges = Of(Charge).ToDictionary(c => Str(c, "id")!);
        var chargeByIntent = new Dictionary<string, JsonElement>();
        foreach (var c in charges.Values)
        {
            var pi = Id(c, "payment_intent");
            if (pi != null && Bool(c, "paid") && Str(c, "status") == "succeeded")
            {
                chargeByIntent[pi] = c;
            }
        }

        var chargeByInvoice = new Dictionary<string, JsonElement>();
        foreach (var ip in Of(InvoicePayment))
        {
            if (Str(ip, "status") != "paid")
            {
                continue;
            }

            var invoiceId = Id(ip, "invoice");
            if (invoiceId == null || !ip.TryGetProperty("payment", out var payment))
            {
                continue;
            }

            var chargeId = Id(payment, "charge");
            var pi = Id(payment, "payment_intent");
            if (chargeId != null && charges.TryGetValue(chargeId, out var ch))
            {
                chargeByInvoice[invoiceId] = ch;
            }
            else if (pi != null && chargeByIntent.TryGetValue(pi, out var ch2))
            {
                chargeByInvoice[invoiceId] = ch2;
            }
        }

        var invoiceByCharge = new Dictionary<string, string>();
        var invoiceGross = new Dictionary<string, (long Gross, long Total, string? Subscription, string Customer)>();

        foreach (var inv in Of(Invoice))
        {
            var invoiceId = Str(inv, "id")!;
            if (Str(inv, "status") != "paid")
            {
                continue;
            }

            var customer = Id(inv, "customer");
            if (customer == null)
            {
                continue;
            }

            var paidAt = inv.TryGetProperty("status_transitions", out var st) ? Time(st, "paid_at") : null;
            var occurred = paidAt ?? Time(inv, "created")!.Value;
            EnsureCustomer(customer, occurred);
            var currency = Str(inv, "currency")!.ToUpperInvariant();

            // Older API versions link the charge on the invoice itself
            if (!chargeByInvoice.ContainsKey(invoiceId))
            {
                var legacyCharge = Id(inv, "charge");
                var legacyPi = Id(inv, "payment_intent");
                if (legacyCharge != null && charges.TryGetValue(legacyCharge, out var lc))
                {
                    chargeByInvoice[invoiceId] = lc;
                }
                else if (legacyPi != null && chargeByIntent.TryGetValue(legacyPi, out var lp))
                {
                    chargeByInvoice[invoiceId] = lp;
                }
            }

            chargeByInvoice.TryGetValue(invoiceId, out var charge);
            var hasCharge = charge.ValueKind == JsonValueKind.Object;
            if (hasCharge)
            {
                invoiceByCharge[Str(charge, "id")!] = invoiceId;
            }

            var invoiceSub = InvoiceSubscription(inv);
            var total = Long(inv, "amount_paid") ?? Long(inv, "total") ?? 0;

            var lines = new List<(string Id, long Gross, long Tax, string? Sub, DateTime? Start, DateTime? End, decimal? Months, bool Proration)>();
            if (inv.TryGetProperty("lines", out var linesObj) && linesObj.TryGetProperty("data", out var lineData))
            {
                if (Bool(linesObj, "has_more"))
                {
                    batch.Warnings.Add($"Invoice {invoiceId} has more lines than were fetched");
                }

                foreach (var line in lineData.EnumerateArray())
                {
                    var amount = Long(line, "amount") ?? 0;
                    var credits = SumAmounts(line, "pretax_credit_amounts");
                    if (!line.TryGetProperty("pretax_credit_amounts", out _))
                    {
                        credits = SumAmounts(line, "discount_amounts");
                    }

                    var (inclusiveTax, exclusiveTax) = Taxes(line);
                    var gross = amount - credits - inclusiveTax;
                    DateTime? start = null, end = null;
                    if (line.TryGetProperty("period", out var period))
                    {
                        start = Time(period, "start");
                        end = Time(period, "end");
                    }

                    lines.Add((Str(line, "id")!, gross, inclusiveTax + exclusiveTax, LineSubscription(line) ?? invoiceSub, start, end,
                        LinePlanMonths(line, priceMonths), LineIsProration(line)));
                }
            }

            var invoiceTotalGross = lines.Sum(l => l.Gross);
            var invoiceTotalWithTax = lines.Sum(l => l.Gross + l.Tax);
            invoiceGross[invoiceId] = (invoiceTotalGross, Math.Max(invoiceTotalWithTax, total), invoiceSub ?? lines.FirstOrDefault(l => l.Sub != null).Sub, customer);

            // Net from the charge's balance transaction
            long? btAmount = null, btFee = null;
            string? btCurrency = null;
            DateTime? availableOn = null;
            if (hasCharge && charge.TryGetProperty("balance_transaction", out var bt) && bt.ValueKind == JsonValueKind.Object)
            {
                btAmount = Long(bt, "amount");
                btFee = Long(bt, "fee");
                btCurrency = Str(bt, "currency")?.ToUpperInvariant();
                availableOn = Time(bt, "available_on");
            }

            foreach (var line in lines)
            {
                var isSubscription = line.Sub != null && line.Start != null && line.End != null && line.End > line.Start;
                long? net = null;
                if (btAmount != null && invoiceTotalWithTax > 0)
                {
                    var share = (decimal)line.Gross / invoiceTotalWithTax;
                    var feeShare = (decimal)(line.Gross + line.Tax) / invoiceTotalWithTax;
                    net = (long)Math.Round(btAmount.Value * share - btFee!.Value * feeShare, MidpointRounding.AwayFromZero);
                }
                else if (line.Gross == 0)
                {
                    net = 0;
                }

                batch.Transactions.Add(new NTransaction(
                    line.Id, customer, isSubscription ? line.Sub : null, invoiceId,
                    isSubscription ? Model.TransactionType.Payment : Model.TransactionType.OneOff,
                    occurred, line.Start, line.End, currency, line.Gross, line.Tax,
                    net, net == null ? null : btCurrency ?? currency, false, null, false, Provenance.Api, true,
                    line.Months, line.Proration, AvailableOn: availableOn));
            }
        }

        // Charges with no invoice: one-off payments
        foreach (var c in charges.Values)
        {
            var id = Str(c, "id")!;
            if (invoiceByCharge.ContainsKey(id) || !Bool(c, "paid") || Str(c, "status") != "succeeded")
            {
                continue;
            }

            var customer = Id(c, "customer");
            if (customer == null)
            {
                // Guest checkouts have no customer: keep the money visible under a per-charge customer
                customer = "guest:" + id;
            }

            var occurred = Time(c, "created")!.Value;
            EnsureCustomer(customer, occurred);
            var amount = Long(c, "amount") ?? 0;
            long? net = null;
            string? netCurrency = null;
            DateTime? availableOn = null;
            if (c.TryGetProperty("balance_transaction", out var bt) && bt.ValueKind == JsonValueKind.Object)
            {
                net = Long(bt, "net");
                netCurrency = Str(bt, "currency")?.ToUpperInvariant();
                availableOn = Time(bt, "available_on");
            }

            batch.Transactions.Add(new NTransaction(id, customer, null, id, Model.TransactionType.OneOff, occurred, null, null,
                Str(c, "currency")!.ToUpperInvariant(), amount, 0, net, netCurrency, false, null, false, Provenance.Api, true,
                AvailableOn: availableOn));
        }

        // A refund is full when, with the earlier refunds of the same charge, it covers the whole charge. This is
        // worked out from the refunds themselves: the stored charge can be older than its later refunds.
        var refundedBefore = new Dictionary<string, long>();
        foreach (var r in Of(Refund).Where(r => Str(r, "status") == "succeeded").OrderBy(r => Time(r, "created")).ThenBy(r => Str(r, "id")))
        {

            var id = Str(r, "id")!;
            var chargeId = Id(r, "charge");
            if (chargeId == null || !charges.TryGetValue(chargeId, out var charge))
            {
                batch.Warnings.Add($"Refund {id}: its charge wasn't fetched, skipped");
                continue;
            }

            var amount = Long(r, "amount") ?? 0;
            var chargeAmount = Long(charge, "amount") ?? 0;
            var before = refundedBefore.GetValueOrDefault(chargeId);
            refundedBefore[chargeId] = before + amount;
            var isFull = chargeAmount > 0 && before < chargeAmount && before + amount >= chargeAmount;
            var occurred = Time(r, "created")!.Value;
            long? net = null;
            string? netCurrency = null;
            DateTime? availableOn = null;
            if (r.TryGetProperty("balance_transaction", out var bt) && bt.ValueKind == JsonValueKind.Object)
            {
                net = Long(bt, "net");
                netCurrency = Str(bt, "currency")?.ToUpperInvariant();
                availableOn = Time(bt, "available_on");
            }

            if (invoiceByCharge.TryGetValue(chargeId, out var invoiceId) && invoiceGross.TryGetValue(invoiceId, out var ig))
            {
                // Refund the ex-tax share
                var gross = ig.Total > 0 ? (long)Math.Round((decimal)amount * ig.Gross / ig.Total, MidpointRounding.AwayFromZero) : amount;
                batch.Transactions.Add(new NTransaction(id, ig.Customer, ig.Subscription, invoiceId, Model.TransactionType.Refund,
                    occurred, null, null, Str(r, "currency")!.ToUpperInvariant(), -gross, -(amount - gross), net, netCurrency,
                    false, invoiceId, isFull, Provenance.Api, true));
            }
            else
            {
                var customer = Id(charge, "customer") ?? "guest:" + chargeId;
                EnsureCustomer(customer, occurred);
                batch.Transactions.Add(new NTransaction(id, customer, null, chargeId, Model.TransactionType.Refund, occurred,
                    null, null, Str(r, "currency")!.ToUpperInvariant(), -amount, 0, net, netCurrency, false, chargeId,
                    isFull, Provenance.Api, true, AvailableOn: availableOn));
            }
        }

        foreach (var d in Of(Dispute))
        {
            if (Str(d, "status") != "lost")
            {
                continue;
            }

            var id = Str(d, "id")!;
            var chargeId = Id(d, "charge");
            if (chargeId == null || !charges.TryGetValue(chargeId, out var charge))
            {
                batch.Warnings.Add($"Dispute {id}: its charge wasn't fetched, skipped");
                continue;
            }

            var amount = Long(d, "amount") ?? 0;
            DateTime? disputeAvailable = null;
            long? net = null;
            string? netCurrency = null;
            if (d.TryGetProperty("balance_transactions", out var bts) && bts.ValueKind == JsonValueKind.Array && bts.GetArrayLength() > 0)
            {
                net = bts.EnumerateArray().Sum(b => Long(b, "net") ?? 0);
                netCurrency = Str(bts[0], "currency")?.ToUpperInvariant();
                disputeAvailable = Time(bts[0], "available_on");
            }

            var occurred = Time(d, "created")!.Value;
            invoiceByCharge.TryGetValue(chargeId, out var invoiceId);
            var ig = invoiceId != null && invoiceGross.TryGetValue(invoiceId, out var found) ? found : default;
            var customer = ig.Customer ?? Id(charge, "customer") ?? "guest:" + chargeId;
            EnsureCustomer(customer, occurred);
            batch.Transactions.Add(new NTransaction(id, customer, ig.Subscription, invoiceId ?? chargeId,
                Model.TransactionType.Chargeback, occurred, null, null, Str(d, "currency")!.ToUpperInvariant(), -amount, 0,
                net, netCurrency, false, invoiceId ?? chargeId, true, Provenance.Api, true, AvailableOn: disputeAvailable));
        }

        // Transactions for subscriptions we never saw (deleted from Stripe) still need a subscription row
        var knownSubs = batch.Subscriptions.Select(s => s.ExternalId).ToHashSet();
        foreach (var orphan in batch.Transactions.Where(t => t.SubscriptionExternalId != null && !knownSubs.Contains(t.SubscriptionExternalId))
                     .GroupBy(t => t.SubscriptionExternalId!).ToList())
        {
            var first = orphan.Where(t => t.PeriodStart != null).OrderBy(t => t.PeriodStart).FirstOrDefault() ?? orphan.First();
            var last = orphan.Where(t => t.PeriodEnd != null).OrderByDescending(t => t.PeriodEnd).FirstOrDefault();
            var months = last?.PeriodEnd != null && first.PeriodStart != null
                ? (last.PeriodEnd.Value - last.PeriodStart!.Value).TotalDays
                : 30;
            batch.Subscriptions.Add(new NSubscription(orphan.Key, first.CustomerExternalId, null, null,
                months > 200 ? BillingInterval.Year : BillingInterval.Month, 1, SubscriptionStatus.Ended,
                first.PeriodStart ?? first.Occurred, null, null, null, last?.PeriodEnd));
            knownSubs.Add(orphan.Key);
            batch.Warnings.Add($"Subscription {orphan.Key} wasn't in the subscription list: inferred from its invoices");
        }

        return batch;
    }

    /// <summary>The plan length of the price a line charged, from the line itself or the price list</summary>
    private static decimal? LinePlanMonths(JsonElement line, Dictionary<string, decimal> priceMonths)
    {
        // Older API versions embed the price on the line
        if (line.TryGetProperty("price", out var price) && price.ValueKind == JsonValueKind.Object &&
            price.TryGetProperty("recurring", out var rec) && rec.ValueKind == JsonValueKind.Object)
        {
            var (i, c) = Interval(price);
            return Metrics.MetricsEngine.Months(i, c);
        }

        string? priceId = null;
        if (line.TryGetProperty("pricing", out var pricing) && pricing.ValueKind == JsonValueKind.Object &&
            pricing.TryGetProperty("price_details", out var details) && details.ValueKind == JsonValueKind.Object)
        {
            priceId = Id(details, "price");
        }

        priceId ??= Id(line, "price");
        return priceId != null && priceMonths.TryGetValue(priceId, out var months) ? months : null;
    }

    private static bool LineIsProration(JsonElement line)
    {
        if (line.TryGetProperty("parent", out var parent) && parent.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "subscription_item_details", "invoice_item_details" })
            {
                if (parent.TryGetProperty(key, out var d) && d.ValueKind == JsonValueKind.Object && Bool(d, "proration"))
                {
                    return true;
                }
            }
        }

        return Bool(line, "proration");
    }

    private static string? InvoiceSubscription(JsonElement inv)
    {
        if (inv.TryGetProperty("parent", out var parent) && parent.ValueKind == JsonValueKind.Object &&
            parent.TryGetProperty("subscription_details", out var sd) && sd.ValueKind == JsonValueKind.Object)
        {
            return Id(sd, "subscription");
        }

        return Id(inv, "subscription");
    }

    private static string? LineSubscription(JsonElement line)
    {
        if (line.TryGetProperty("parent", out var parent) && parent.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "subscription_item_details", "invoice_item_details" })
            {
                if (parent.TryGetProperty(key, out var details) && details.ValueKind == JsonValueKind.Object)
                {
                    var sub = Id(details, "subscription");
                    if (sub != null)
                    {
                        return sub;
                    }
                }
            }
        }

        return Id(line, "subscription");
    }

    private static (BillingInterval, int) Interval(JsonElement? price)
    {
        if (price == null)
        {
            return (BillingInterval.Month, 1);
        }

        var p = price.Value;
        string? interval;
        int count;
        if (p.TryGetProperty("recurring", out var rec) && rec.ValueKind == JsonValueKind.Object)
        {
            interval = Str(rec, "interval");
            count = (int)(Long(rec, "interval_count") ?? 1);
        }
        else
        {
            interval = Str(p, "interval");
            count = (int)(Long(p, "interval_count") ?? 1);
        }

        return (interval switch
        {
            "day" => BillingInterval.Day,
            "week" => BillingInterval.Week,
            "year" => BillingInterval.Year,
            _ => BillingInterval.Month
        }, Math.Max(count, 1));
    }

    private static (long Inclusive, long Exclusive) Taxes(JsonElement line)
    {
        long inclusive = 0, exclusive = 0;
        if (line.TryGetProperty("taxes", out var taxes) && taxes.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in taxes.EnumerateArray())
            {
                var amount = Long(t, "amount") ?? 0;
                if (Str(t, "tax_behavior") == "inclusive")
                {
                    inclusive += amount;
                }
                else
                {
                    exclusive += amount;
                }
            }
        }
        else if (line.TryGetProperty("tax_amounts", out var old) && old.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in old.EnumerateArray())
            {
                var amount = Long(t, "amount") ?? 0;
                if (t.TryGetProperty("inclusive", out var inc) && inc.ValueKind == JsonValueKind.True)
                {
                    inclusive += amount;
                }
                else
                {
                    exclusive += amount;
                }
            }
        }

        return (inclusive, exclusive);
    }

    private static long SumAmounts(JsonElement e, string property) =>
        e.TryGetProperty(property, out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Sum(x => Long(x, "amount") ?? 0)
            : 0;

    private static string? Str(JsonElement e, string property) =>
        e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>An expandable field: either an id string or an object with an id</summary>
    private static string? Id(JsonElement e, string property)
    {
        if (!e.TryGetProperty(property, out var v))
        {
            return null;
        }

        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Object => Str(v, "id"),
            _ => null
        };
    }

    private static long? Long(JsonElement e, string property) =>
        e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;

    private static bool Bool(JsonElement e, string property) =>
        e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.True;

    private static DateTime? Time(JsonElement e, string property) =>
        e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.Number
            ? DateTimeOffset.FromUnixTimeSeconds(v.GetInt64()).UtcDateTime
            : null;
}
