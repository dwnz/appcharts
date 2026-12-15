using System.Globalization;
using System.Text.Json;
using AppCharts.Model;
using AppCharts.Services.Ledger;
using CsvHelper;
using CsvHelper.Configuration;

namespace AppCharts.Services.Connectors.Google;

/// <summary>
/// Builds the ledger from Google Play's monthly financial reports in the Play reports bucket.
///
/// The estimated sales report has a row per order (and per refund), with the item price, tax and currency of sale.
/// Google gives no customer id, so a subscription, and its customer, is a <b>base order id</b>: renewal orders are
/// <c>GPA.1234-5678-9012-34567..0</c>, <c>..1</c> and so on, sharing the order id of the first purchase. A resubscribe or
/// a plan change starts a new base order, so it shows as churn and new until user links link them.
///
/// Net comes from the earnings report (Google's fee and any tax, in the payout currency), which Google publishes a few
/// days after each month ends. Until then it's estimated as gross less Google's 15% subscription fee, marked estimated.
///
/// The billing period comes from the product's base plan (Play Developer API) when available, otherwise from the gaps
/// between renewals, otherwise from words like "annual" in the product id.
/// </summary>
public static class GoogleNormalizer
{
    public const string SalesReport = "sales_report";
    public const string EarningsReport = "earnings_report";
    public const string Products = "products";
    public const decimal EstimatedFee = 0.15m;

    private static readonly string[] OrderCols = ["Order Number"];
    private static readonly string[] TimestampCols = ["Order Charged Timestamp"];
    private static readonly string[] DateCols = ["Order Charged Date"];
    private static readonly string[] StatusCols = ["Financial Status"];
    private static readonly string[] ProductTypeCols = ["Product Type"];
    private static readonly string[] PackageCols = ["Product ID", "Product id"];
    private static readonly string[] SkuCols = ["SKU ID", "Sku Id", "SKU Id"];
    private static readonly string[] TitleCols = ["Product Title"];
    private static readonly string[] CurrencyCols = ["Currency of Sale"];
    private static readonly string[] PriceCols = ["Item Price"];
    private static readonly string[] TaxCols = ["Taxes Collected"];
    private static readonly string[] ChargedCols = ["Charged Amount"];
    private static readonly string[] BasePlanCols = ["Base Plan ID", "Base Plan or Purchase Option ID", "Purchase Option ID"];

    private static readonly string[] EarnOrderCols = ["Description"];
    private static readonly string[] EarnDateCols = ["Transaction Date"];
    private static readonly string[] EarnTypeCols = ["Transaction Type"];
    private static readonly string[] EarnCurrencyCols = ["Merchant Currency"];
    private static readonly string[] EarnAmountCols = ["Amount (Merchant Currency)"];

    private record Sale(string Order, string Base, DateTime Charged, bool Refund, string? Sku, string? BasePlan,
        string? Title, string? Package, string Currency, decimal Price, decimal Tax);

    private record Earning(string Order, DateTime Date, bool Refund, string Currency, decimal Amount);

    /// <summary>The package name (Product ID) seen in sales reports, for looking up its subscription products</summary>
    public static string? PackageName(IEnumerable<string> salesCsvs)
    {
        var warnings = new List<string>();
        return salesCsvs.SelectMany(c => ParseSales(c, warnings)).Select(s => s.Package).FirstOrDefault(p => !string.IsNullOrEmpty(p));
    }

    /// <param name="asOf">When the reports are current to: subscriptions paid up to then are active</param>
    public static NormalizedBatch Normalize(IEnumerable<string> salesCsvs, IEnumerable<string> earningsCsvs,
        string? productsJson, DateTime asOf)
    {
        var batch = new NormalizedBatch();
        var sales = salesCsvs.SelectMany(c => ParseSales(c, batch.Warnings)).ToList();
        var skippedEarnings = new Dictionary<string, int>();
        var earnings = earningsCsvs.SelectMany(c => ParseEarnings(c, batch.Warnings, skippedEarnings))
            .GroupBy(e => e.Order).ToDictionary(g => g.Key, g => g.ToList());
        var plans = ParseProducts(productsJson);

        // A month's file is replaced as it updates, and an order can appear in two months' files (charged, then
        // refunded): one row of each kind per order is enough
        var orders = sales.GroupBy(s => s.Order).Select(g => new
        {
            Order = g.Key,
            Charge = g.Where(s => !s.Refund).OrderBy(s => s.Charged).FirstOrDefault(),
            Refunds = g.Where(s => s.Refund).DistinctBy(s => (s.Price, s.Tax, s.Charged)).ToList(),
            Any = g.First()
        }).ToList();

        // Where a subscription hasn't renewed yet, its period is learned from others on the same base plan that have,
        // or failing that from others at the same price: an annual plan's single order isn't a month's MRR
        var observedBySub = orders.GroupBy(o => o.Any.Base).Select(g =>
        {
            var rows = g.Select(o => o.Charge ?? o.Any).OrderBy(r => r.Charged).ToList();
            return (Rows: rows, Period: ObservedPeriod(rows.Select(r => r.Charged).ToList()));
        }).Where(x => x.Period != null).ToList();
        var byPlan = Vote(observedBySub.SelectMany(x => x.Rows.Select(r => ((r.Sku, r.BasePlan), x.Period!))));
        var byPrice = Vote(observedBySub.SelectMany(x => x.Rows.Where(r => !r.Refund && r.Price != 0)
            .Select(r => ((r.Currency, Math.Abs(r.Price)), x.Period!))));
        var learnedPeriods = 0;
        var earliestSale = sales.Count > 0 ? sales.Min(r => r.Charged) : DateTime.MaxValue;
        var trialsBefore = 0;

        var guessedPeriods = 0;
        var lateRenewals = 0;
        var estimatedNet = 0;
        var estimatedByMonth = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var ordersByMonth = orders.GroupBy(o => (o.Charge ?? o.Any).Charged.ToString("yyyy-MM", CultureInfo.InvariantCulture))
            .ToDictionary(g => g.Key, g => g.Count());
        foreach (var sub in orders.GroupBy(o => o.Any.Base))
        {
            var list = sub.OrderBy(o => (o.Charge ?? o.Any).Charged).ToList();
            var times = list.Select(o => (o.Charge ?? o.Any).Charged).ToList();
            var observed = ObservedPeriod(times);
            DateTime? lastEnd = null;
            string? product = null, plan = null;
            var interval = (BillingInterval.Month, 1);

            for (var i = 0; i < list.Count; i++)
            {
                var o = list[i];
                var row = o.Charge ?? o.Any;
                var period = PlanPeriod(plans, row.Sku, row.BasePlan) ?? observed ?? NamePeriod(row.Sku, row.BasePlan);
                if (period == null && (byPlan.GetValueOrDefault((row.Sku, row.BasePlan)) ??
                                       byPrice.GetValueOrDefault((row.Currency, Math.Abs(row.Price)))) is { } learned)
                {
                    period = learned;
                    learnedPeriods++;
                }

                if (period == null)
                {
                    guessedPeriods++;
                    period = Period.Month;
                }

                // A renewal charged after the period before ended (a failed payment Google retried in the grace period
                // or account hold, or just charged hours late) continues that period rather than churning and
                // reactivating. Renewals share the first order's base id, so this is the same subscription.
                var start = row.Charged;
                if (lastEnd != null && start > lastEnd && start - lastEnd.Value <= RetryWindow)
                {
                    if (start - lastEnd.Value > TimeSpan.FromDays(1))
                    {
                        lateRenewals++;
                    }

                    start = lastEnd.Value;
                }

                var end = period.Add(row.Charged);
                // Gross is what the customer paid, tax included, as Apple's is (and ChartMogul's for both stores).
                // The tax is kept alongside; net is what Google pays out, so it's unaffected.
                var tax = Money.ToMinor(Math.Abs(row.Tax), row.Currency);
                var gross = Money.ToMinor(Math.Abs(row.Price), row.Currency) + tax;

                earnings.TryGetValue(o.Order, out var lines);
                var chargeLines = lines?.Where(l => !l.Refund).ToList() ?? [];
                long? net;
                string netCurrency;
                var netEstimated = chargeLines.Count == 0;
                if (netEstimated)
                {
                    estimatedNet++;
                    var month = row.Charged.ToString("yyyy-MM", CultureInfo.InvariantCulture);
                    estimatedByMonth[month] = estimatedByMonth.GetValueOrDefault(month) + 1;
                    net = Money.ToMinor(Math.Abs(row.Price) * (1 - EstimatedFee), row.Currency);
                    netCurrency = row.Currency;
                }
                else
                {
                    netCurrency = chargeLines[0].Currency;
                    net = Money.ToMinor(chargeLines.Where(l => l.Currency == netCurrency).Sum(l => l.Amount), netCurrency);
                }

                batch.Transactions.Add(new NTransaction(o.Order, sub.Key, sub.Key, o.Order, TransactionType.Payment, row.Charged,
                    start, end, row.Currency, gross, tax, net, netCurrency, netEstimated, null, false, Provenance.Report,
                    true, period.MonthsValue));

                // Refunds: dated by the earnings report when it has them, else by the sales report row
                var refundLines = lines?.Where(l => l.Refund).ToList() ?? [];
                if (o.Refunds.Count > 0 || refundLines.Count > 0)
                {
                    var refundedPrice = Math.Min(Math.Abs(row.Price),
                        o.Refunds.Count > 0 ? o.Refunds.Sum(r => Math.Abs(r.Price)) : Math.Abs(row.Price));
                    var refundTax = Math.Min(Math.Abs(row.Tax), o.Refunds.Sum(r => Math.Abs(r.Tax)));
                    var when = refundLines.Count > 0 ? refundLines.Min(l => l.Date) : o.Refunds.Select(r => r.Charged).DefaultIfEmpty(start).Max();
                    if (when < start)
                    {
                        when = start;
                    }

                    var refundNetCurrency = refundLines.Count > 0 ? refundLines[0].Currency : netCurrency;
                    long? refundNet = refundLines.Count > 0
                        ? Money.ToMinor(refundLines.Where(l => l.Currency == refundNetCurrency).Sum(l => l.Amount), refundNetCurrency)
                        : -Money.ToMinor(refundedPrice * (1 - EstimatedFee), row.Currency);
                    var refundGross = Money.ToMinor(refundedPrice, row.Currency) + Money.ToMinor(refundTax, row.Currency);
                    batch.Transactions.Add(new NTransaction(o.Order + ":refund", sub.Key, sub.Key, o.Order,
                        TransactionType.Refund, when, null, null, row.Currency, -refundGross,
                        -Money.ToMinor(refundTax, row.Currency), -Math.Abs(refundNet ?? 0), refundNetCurrency,
                        refundLines.Count == 0, o.Order, refundGross >= gross && gross > 0, Provenance.Report, true));
                }

                if (lastEnd == null || end > lastEnd)
                {
                    lastEnd = end;
                }

                product = row.Title ?? row.Sku;
                plan = row.BasePlan is { Length: > 0 } bp ? $"{row.Sku}:{bp}" : row.Sku;
                interval = period.Interval;
            }

            var first = times[0];
            batch.Customers.Add(new NCustomer(sub.Key, null, null, null, first));
            var active = lastEnd >= asOf.AddDays(-1);
            var trial = TrialBefore(sub.Key, list[0].Order, first, PlanPeriod(plans, (list[0].Charge ?? list[0].Any).Sku,
                (list[0].Charge ?? list[0].Any).BasePlan) ?? observed ?? Period.Month, earliestSale);
            if (trial != null)
            {
                trialsBefore++;
            }

            batch.Subscriptions.Add(new NSubscription(sub.Key, sub.Key, product, plan, interval.Item1, interval.Item2,
                active ? SubscriptionStatus.Active : SubscriptionStatus.Ended, first, trial?.Start, trial?.End, null,
                active ? null : lastEnd));
        }

        if (trialsBefore > 0)
        {
            batch.Warnings.Add($"Google: {trialsBefore} subscriptions began with a free trial (their first charge is the first renewal)");
        }

        if (learnedPeriods > 0)
        {
            batch.Warnings.Add($"Google: {learnedPeriods} orders took their billing period from other subscribers on the same base " +
                               "plan or price, as they haven't renewed yet");
        }

        if (guessedPeriods > 0)
        {
            batch.Warnings.Add($"Google: {guessedPeriods} orders have no known billing period and were counted as monthly. " +
                               "Allow the service account to view app information so base plans can be read.");
        }

        if (lateRenewals > 0)
        {
            batch.Warnings.Add($"Google: {lateRenewals} renewals were charged more than a day after the period before ended " +
                               "(a payment retried in the grace period or account hold); each counts as continuous");
        }

        if (estimatedNet > 0)
        {
            batch.Warnings.Add($"Google: {estimatedNet} orders have no earnings report yet; net is estimated at gross less {EstimatedFee * 100:0}%");
            var latestEarning = earnings.Values.SelectMany(l => l).Select(e => e.Date).DefaultIfEmpty().Max();
            batch.Warnings.Add($"Google: orders without earnings, by month charged (of all orders that month): " +
                               string.Join(", ", estimatedByMonth.Select(kv => $"{kv.Key} {kv.Value}/{ordersByMonth.GetValueOrDefault(kv.Key)}")) +
                               (latestEarning == default ? "" : $". Latest earnings row: {latestEarning:yyyy-MM-dd}; {earnings.Count} orders have earnings"));
        }

        if (skippedEarnings.Count > 0)
        {
            batch.Warnings.Add("Google: earnings rows skipped (not a GPA. subscription order), by product type and description: " +
                               string.Join(", ", skippedEarnings.OrderByDescending(kv => kv.Value).Take(10).Select(kv => $"{kv.Key} ×{kv.Value}")));
        }

        var orphans = earnings.Keys.Count(k => k.StartsWith("GPA.", StringComparison.Ordinal) && orders.All(o => o.Order != k));
        if (orphans > 0)
        {
            batch.Warnings.Add($"Google: {orphans} subscription orders in earnings reports aren't in any sales report");
        }

        return batch;
    }

    private static List<Dictionary<string, string>> Rows(string csv, out string[] header)
    {
        using var reader = new StringReader(csv);
        using var parser = new CsvReader(reader, new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            BadDataFound = null,
            MissingFieldFound = null,
            TrimOptions = TrimOptions.Trim
        });
        var rows = new List<Dictionary<string, string>>();
        if (!parser.Read() || !parser.ReadHeader())
        {
            header = [];
            return rows;
        }

        header = parser.HeaderRecord ?? [];
        while (parser.Read())
        {
            var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < header.Length; i++)
            {
                row[header[i].Trim()] = parser.TryGetField<string>(i, out var v) ? v ?? "" : "";
            }

            rows.Add(row);
        }

        return rows;
    }

    private static string? Get(Dictionary<string, string> row, string[] names)
    {
        foreach (var name in names)
        {
            if (row.TryGetValue(name, out var v) && v.Length > 0)
            {
                return v;
            }
        }

        return null;
    }

    private static bool Has(string[] header, string[] names) =>
        names.Any(n => header.Any(h => string.Equals(h.Trim(), n, StringComparison.OrdinalIgnoreCase)));

    private static IEnumerable<Sale> ParseSales(string csv, List<string> warnings)
    {
        var rows = Rows(csv, out var header);
        var missing = new[] { ("Order Number", OrderCols), ("Order Charged Date", DateCols), ("Currency of Sale", CurrencyCols), ("Item Price", PriceCols) }
            .Where(c => !Has(header, c.Item2) && !(c.Item1 == "Order Charged Date" && Has(header, TimestampCols)))
            .Select(c => c.Item1).ToList();
        if (missing.Count > 0)
        {
            warnings.Add($"Google sales report is missing {string.Join(", ", missing)}; its columns are: {string.Join(" | ", header)}");
            yield break;
        }

        foreach (var row in rows)
        {
            var order = Get(row, OrderCols);
            if (order == null || !IsSubscription(row, order))
            {
                continue;
            }

            var status = Get(row, StatusCols) ?? "";
            var charged = Timestamp(Get(row, TimestampCols)) ?? ParseDate(Get(row, DateCols));
            if (charged == null)
            {
                continue;
            }

            var price = Decimal(Get(row, PriceCols));
            var tax = Decimal(Get(row, TaxCols));
            if (Get(row, PriceCols) == null && Get(row, ChargedCols) is { } total)
            {
                price = Decimal(total) - tax;
            }

            yield return new Sale(order, BaseOrder(order), charged.Value,
                status.Contains("refund", StringComparison.OrdinalIgnoreCase) || status.Contains("chargeback", StringComparison.OrdinalIgnoreCase),
                Get(row, SkuCols), Get(row, BasePlanCols), Get(row, TitleCols), Get(row, PackageCols),
                (Get(row, CurrencyCols) ?? "USD").ToUpperInvariant(), price, tax);
        }
    }

    private static IEnumerable<Earning> ParseEarnings(string csv, List<string> warnings, Dictionary<string, int>? skipped = null)
    {
        var rows = Rows(csv, out var header);
        if (!Has(header, EarnOrderCols) || !Has(header, EarnAmountCols) || !Has(header, EarnCurrencyCols))
        {
            warnings.Add($"Google earnings report is missing Description, Merchant Currency or Amount (Merchant Currency); its columns are: {string.Join(" | ", header)}");
            yield break;
        }

        foreach (var row in rows)
        {
            var order = Get(row, EarnOrderCols);
            if (order == null || !order.StartsWith("GPA.", StringComparison.Ordinal) || !IsSubscription(row, order))
            {
                if (skipped != null)
                {
                    // What it looks like, without the order itself: "subscription / GPA.…" or "(none) / Google Play…"
                    var shape = order == null ? "(no description)" : order.StartsWith("GPA.", StringComparison.Ordinal) ? "GPA.…" : order.Length > 25 ? order[..25] + "…" : order;
                    var key = $"{Get(row, ProductTypeCols) ?? "(no type)"} / {shape}";
                    skipped[key] = skipped.GetValueOrDefault(key) + 1;
                }

                continue;
            }

            var type = Get(row, EarnTypeCols) ?? "";
            yield return new Earning(order, ParseDate(Get(row, EarnDateCols)) ?? DateTime.MinValue,
                type.Contains("refund", StringComparison.OrdinalIgnoreCase) || type.Contains("chargeback", StringComparison.OrdinalIgnoreCase),
                (Get(row, EarnCurrencyCols) ?? "USD").ToUpperInvariant(), Decimal(Get(row, EarnAmountCols)));
        }
    }

    private static bool IsSubscription(Dictionary<string, string> row, string order)
    {
        // Older earnings reports give the product type as a number: 1 a subscription, 0 an in-app product
        var type = Get(row, ProductTypeCols)?.Trim();
        return type switch
        {
            null or "" => order.Contains("..", StringComparison.Ordinal),
            "1" => true,
            "0" => false,
            _ => type.Contains("subscription", StringComparison.OrdinalIgnoreCase) || type.Equals("subs", StringComparison.OrdinalIgnoreCase)
        };
    }

    /// <summary>Google's longest grace period plus account hold: a renewal later than this is a new subscription</summary>
    public static readonly TimeSpan RetryWindow = TimeSpan.FromDays(60);

    /// <summary>The usual free trial, for trials the reports show but whose start the app backend's notifications don't give</summary>
    public static readonly TimeSpan AssumedTrialLength = TimeSpan.FromDays(7);

    /// <summary>
    /// A subscription whose first charge is its first renewal (<c>GPA.x..0</c>) began with a free order: a free trial,
    /// ending at that charge. Only where the base order would have been in the reports had it been charged (a period
    /// before, after the earliest report), so a subscription older than the reports isn't taken for one.
    /// </summary>
    private static (DateTime Start, DateTime End)? TrialBefore(string baseOrder, string firstOrder, DateTime firstCharged,
        Period period, DateTime earliestSale)
    {
        if (firstOrder != baseOrder + "..0" || firstCharged - (period.Add(firstCharged) - firstCharged) < earliestSale)
        {
            return null;
        }

        return (firstCharged - AssumedTrialLength, firstCharged);
    }

    public static string BaseOrder(string order)
    {
        var i = order.IndexOf("..", StringComparison.Ordinal);
        return i < 0 ? order : order[..i];
    }

    private static decimal Decimal(string? s) =>
        decimal.TryParse(s?.Replace(",", ""), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : 0;

    private static DateTime? Timestamp(string? s) =>
        long.TryParse(s, out var t) && t > 0 ? DateTimeOffset.FromUnixTimeSeconds(t).UtcDateTime : null;

    private static readonly string[] DateFormats = ["yyyy-MM-dd", "MMM d, yyyy", "MMM dd, yyyy", "M/d/yyyy", "MM/dd/yyyy", "d MMM yyyy"];

    /// <summary>Report dates are UTC days</summary>
    private static DateTime? ParseDate(string? s) =>
        s != null && DateTime.TryParseExact(s.Trim(), DateFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d)
            ? DateTime.SpecifyKind(d, DateTimeKind.Utc)
            : null;

    public record Period(int Months, int Days)
    {
        public static readonly Period Month = new(1, 0);

        public DateTime Add(DateTime start) => start.AddMonths(Months).AddDays(Days);

        public decimal MonthsValue => Months + (Days % 7 == 0 ? Days / 7 * 12m / 52m : Days * 12m / 365m);

        public (BillingInterval, int) Interval => Months switch
        {
            0 when Days % 7 == 0 => (BillingInterval.Week, Days / 7),
            0 => (BillingInterval.Day, Days),
            _ when Months % 12 == 0 => (BillingInterval.Year, Months / 12),
            _ => (BillingInterval.Month, Months)
        };
    }

    /// <summary>ISO 8601 billing periods from base plans: P1W, P1M, P3M, P6M, P1Y</summary>
    public static Period? ParseIso(string? iso)
    {
        var m = System.Text.RegularExpressions.Regex.Match(iso ?? "", @"^P(?:(\d+)Y)?(?:(\d+)M)?(?:(\d+)W)?(?:(\d+)D)?$");
        if (!m.Success)
        {
            return null;
        }

        int N(int g) => m.Groups[g].Success ? int.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture) : 0;
        var months = N(1) * 12 + N(2);
        var days = N(3) * 7 + N(4);
        return months == 0 && days == 0 ? null : new Period(months, days);
    }

    /// <summary>(product id, base plan id) → billing period, from the Play Developer API's subscriptions list</summary>
    public static Dictionary<(string Sku, string? BasePlan), Period> ParseProducts(string? json)
    {
        var map = new Dictionary<(string, string?), Period>();
        if (string.IsNullOrEmpty(json))
        {
            return map;
        }

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("subscriptions", out var subs))
        {
            return map;
        }

        foreach (var sub in subs.EnumerateArray())
        {
            var sku = sub.TryGetProperty("productId", out var p) ? p.GetString() : null;
            if (sku == null || !sub.TryGetProperty("basePlans", out var basePlans))
            {
                continue;
            }

            var periods = new List<Period>();
            foreach (var bp in basePlans.EnumerateArray())
            {
                string? iso = null;
                foreach (var kind in new[] { "autoRenewingBasePlanType", "prepaidBasePlanType", "installmentsBasePlanType" })
                {
                    if (bp.TryGetProperty(kind, out var k) && k.TryGetProperty("billingPeriodDuration", out var d))
                    {
                        iso = d.GetString();
                    }
                }

                if (ParseIso(iso) is { } period)
                {
                    var id = bp.TryGetProperty("basePlanId", out var b) ? b.GetString() : null;
                    map[(sku, id)] = period;
                    periods.Add(period);
                }
            }

            // Legacy orders carry no base plan id: a product with one billing period answers for them
            if (periods.Distinct().Count() == 1)
            {
                map[(sku, null)] = periods[0];
            }
        }

        return map;
    }

    public static Period? PlanPeriod(Dictionary<(string, string?), Period> plans, string? sku, string? basePlan)
    {
        if (sku == null)
        {
            return null;
        }

        return plans.TryGetValue((sku, string.IsNullOrEmpty(basePlan) ? null : basePlan), out var p) ? p
            : plans.TryGetValue((sku, null), out var any) ? any : null;
    }

    /// <summary>The period most subscriptions with each key renewed on, where at least 3 did and 80% agree</summary>
    private static Dictionary<TKey, Period> Vote<TKey>(IEnumerable<(TKey Key, Period Period)> rows) where TKey : notnull =>
        rows.GroupBy(r => r.Key)
            .Select(g =>
            {
                var top = g.GroupBy(r => r.Period).OrderByDescending(p => p.Count()).First();
                return (g.Key, Top: top.Key, Agree: top.Count(), Total: g.Count());
            })
            .Where(x => x.Agree >= 3 && x.Agree >= x.Total * 0.8)
            .ToDictionary(x => x.Key, x => x.Top);

    /// <summary>The usual gap between renewals, where there are any</summary>
    private static Period? ObservedPeriod(List<DateTime> times)
    {
        var periods = times.Zip(times.Skip(1), (a, b) => (b - a).TotalDays).Select(days => days switch
        {
            >= 6 and <= 8 => new Period(0, 7),
            >= 27 and <= 32 => new Period(1, 0),
            >= 58 and <= 63 => new Period(2, 0),
            >= 88 and <= 93 => new Period(3, 0),
            >= 180 and <= 186 => new Period(6, 0),
            >= 360 and <= 370 => new Period(12, 0),
            _ => null
        }).Where(p => p != null).ToList();
        return periods.GroupBy(p => p).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
    }

    public static Period? NamePeriod(string? sku, string? basePlan)
    {
        var name = $"{sku} {basePlan}".ToLowerInvariant();
        if (name.Contains("annual") || name.Contains("year"))
        {
            return new Period(12, 0);
        }

        if (name.Contains("6month") || name.Contains("6-month") || name.Contains("half"))
        {
            return new Period(6, 0);
        }

        if (name.Contains("quarter") || name.Contains("3month") || name.Contains("3-month"))
        {
            return new Period(3, 0);
        }

        if (name.Contains("week"))
        {
            return new Period(0, 7);
        }

        return name.Contains("month") ? Period.Month : null;
    }
}
