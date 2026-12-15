using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AppCharts.Model;
using AppCharts.Services.Ledger;

namespace AppCharts.Services.Connectors.Apple;

/// <summary>
/// Builds the ledger from Apple's daily detailed Subscriber reports, the same source ChartMogul uses for the App Store.
///
/// Each row is a paid event (purchase, renewal, upgrade), a free trial start, or a refund, for one anonymous Subscriber
/// ID. A subscription is a Subscriber ID within one subscription group (a customer can only have one active
/// subscription per group, and upgrades and downgrades stay within it). A payment covers the standard duration from its
/// event date, or the offer duration for a pay-up-front offer.
///
/// Reports don't say when someone turns off auto-renew, so a subscription ends when its last paid period ends without a
/// renewal. Report dates are Pacific Time; each event is placed at the start of its Pacific day.
/// </summary>
public static class AppleNormalizer
{
    public const string SubscriberReport = "subscriber_report";
    public static readonly string[] ObjectTypes = [SubscriberReport];

    private static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    public static DateTime StartOfPacificDay(DateOnly day) =>
        TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), Pacific);

    public static DateOnly PacificToday(DateTime utcNow) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utcNow, Pacific));

    private record Row(
        DateOnly EventDate, string SubscriberId, string Group, string Plan, string? Product, string Duration,
        string? OfferType, string? OfferDuration, decimal Price, string Currency, decimal Proceeds,
        string ProceedsCurrency, bool Refund, DateOnly? PurchaseDate, decimal Units, string Hash);

    private class SubState
    {
        public required string Id;
        public required string Customer;
        public string? Product;
        public string? Plan;
        public BillingInterval Interval = BillingInterval.Month;
        public int IntervalCount = 1;
        public DateTime Started;
        public DateTime? TrialStart;
        public DateTime? TrialEnd;
        public DateTime? LastPaidEnd;
        public bool Paid;
    }

    /// <param name="reports">(report date, TSV text) for each day</param>
    /// <param name="latestReport">The newest day Apple has published a report for: subscriptions paid up to then are current</param>
    public static NormalizedBatch Normalize(IEnumerable<(DateOnly Day, string Text)> reports, DateOnly latestReport)
    {
        var batch = new NormalizedBatch();
        var rows = new List<Row>();
        var noSubscriber = 0;
        foreach (var (day, text) in reports.OrderBy(r => r.Day))
        {
            rows.AddRange(Parse(day, text, batch.Warnings, ref noSubscriber));
        }

        if (noSubscriber > 0)
        {
            batch.Warnings.Add($"{noSubscriber} Apple rows had no Subscriber ID (refunds after the ID was reset) and were skipped");
        }

        var customers = new Dictionary<string, DateTime>();
        var subs = new Dictionary<string, SubState>();
        // Payments per subscription and Pacific date, for linking refunds; and amounts refunded so far per payment
        var paymentsByDay = new Dictionary<(string Sub, DateOnly Day), List<NTransaction>>();
        var refunded = new Dictionary<string, long>();
        var seen = new Dictionary<string, int>();

        foreach (var row in rows.OrderBy(r => r.EventDate).ThenBy(r => r.Refund))
        {
            var start = StartOfPacificDay(row.EventDate);
            var subId = $"{row.SubscriberId}:{row.Group}";
            if (!customers.TryGetValue(row.SubscriberId, out var firstSeen) || start < firstSeen)
            {
                customers[row.SubscriberId] = start;
            }

            if (!subs.TryGetValue(subId, out var sub))
            {
                sub = new SubState { Id = subId, Customer = row.SubscriberId, Started = start };
                subs[subId] = sub;
            }

            // Identical rows on the same day (Units is aggregated, but just in case) stay distinct and stable
            var n = seen[row.Hash] = seen.GetValueOrDefault(row.Hash) + 1;
            var externalId = $"{row.EventDate:yyyyMMdd}-{row.Hash}" + (n > 1 ? $"-{n}" : "");

            if (row.Refund)
            {
                AddRefund(batch, row, sub, externalId, start, paymentsByDay, refunded);
                continue;
            }

            var isTrial = row.Price == 0 && string.Equals(row.OfferType, "Free Trial", StringComparison.OrdinalIgnoreCase);
            if (isTrial)
            {
                sub.TrialStart ??= start;
                var trialEnd = AddDuration(start, row.OfferDuration ?? "7 Days");
                if (sub.TrialEnd == null || trialEnd > sub.TrialEnd)
                {
                    sub.TrialEnd = trialEnd;
                }

                continue;
            }

            if (row.Price == 0)
            {
                // A free month from an offer code and the like: no money, not MRR
                continue;
            }

            var payUpFront = string.Equals(row.OfferType, "Pay Up Front", StringComparison.OrdinalIgnoreCase) && row.OfferDuration != null;
            var periodDuration = payUpFront ? row.OfferDuration! : row.Duration;
            var end = AddDuration(start, periodDuration);
            var units = Math.Max(1, Math.Abs(row.Units));
            var tx = new NTransaction(
                externalId, row.SubscriberId, subId, externalId, TransactionType.Payment, start, start, end,
                row.Currency, Money.ToMinor(row.Price * units, row.Currency), 0,
                Money.ToMinor(row.Proceeds * units, row.ProceedsCurrency), row.ProceedsCurrency, false,
                null, false, Provenance.Report, true, Months(periodDuration));
            batch.Transactions.Add(tx);
            paymentsByDay.TryAdd((subId, row.EventDate), []);
            paymentsByDay[(subId, row.EventDate)].Add(tx);

            sub.Paid = true;
            sub.Product = row.Product;
            sub.Plan = row.Plan;
            (sub.Interval, sub.IntervalCount) = Interval(row.Duration);
            if (sub.LastPaidEnd == null || end > sub.LastPaidEnd)
            {
                sub.LastPaidEnd = end;
            }
        }

        foreach (var (id, first) in customers)
        {
            batch.Customers.Add(new NCustomer(id, null, null, null, first));
        }

        // Paid up to the newest report, with a day's slack for the report landing the day after
        var current = StartOfPacificDay(latestReport.AddDays(1)).AddDays(-1);
        foreach (var s in subs.Values)
        {
            SubscriptionStatus status;
            DateTime? ended = null;
            if (s.Paid)
            {
                status = s.LastPaidEnd >= current ? SubscriptionStatus.Active : SubscriptionStatus.Ended;
                ended = status == SubscriptionStatus.Ended ? s.LastPaidEnd : null;
            }
            else
            {
                status = s.TrialEnd >= current ? SubscriptionStatus.Trialing : SubscriptionStatus.Ended;
                ended = status == SubscriptionStatus.Ended ? s.TrialEnd : null;
            }

            batch.Subscriptions.Add(new NSubscription(s.Id, s.Customer, s.Product, s.Plan, s.Interval, s.IntervalCount,
                status, s.Started, s.TrialStart, s.TrialEnd, null, ended));
        }

        return batch;
    }

    /// <summary>
    /// Proceeds ÷ customer price per (month, customer currency) over the reports' paid rows: what Apple paid out after
    /// commission and tax. Used to estimate net for transactions from the App Store Server API, which has no proceeds.
    /// </summary>
    public static Dictionary<(string Month, string Currency), NetRatio> NetRatios(IEnumerable<(DateOnly Day, string Text)> reports)
    {
        var warnings = new List<string>();
        var noSubscriber = 0;
        var rows = reports.SelectMany(r => Parse(r.Day, r.Text, warnings, ref noSubscriber).ToList())
            .Where(r => !r.Refund && r.Price > 0 && r.Proceeds > 0);
        return rows.GroupBy(r => (r.EventDate.ToString("yyyy-MM", CultureInfo.InvariantCulture), r.Currency))
            .ToDictionary(g => g.Key, g =>
            {
                var proceedsCurrency = g.GroupBy(r => r.ProceedsCurrency).OrderByDescending(x => x.Count()).First().Key;
                var same = g.Where(r => r.ProceedsCurrency == proceedsCurrency).ToList();
                var units = (Row r) => Math.Max(1, Math.Abs(r.Units));
                return new NetRatio(same.Sum(r => r.Proceeds * units(r)) / same.Sum(r => r.Price * units(r)), proceedsCurrency);
            });
    }

    private static void AddRefund(NormalizedBatch batch, Row row, SubState sub, string externalId, DateTime on,
        Dictionary<(string, DateOnly), List<NTransaction>> paymentsByDay, Dictionary<string, long> refunded)
    {
        // Negative price is a refund; a positive price on a refund row reverses an earlier refund
        var reversal = row.Price > 0;
        var amount = -Math.Abs(Money.ToMinor(row.Price * Math.Max(1, Math.Abs(row.Units)), row.Currency));
        var net = -Math.Abs(Money.ToMinor(row.Proceeds * Math.Max(1, Math.Abs(row.Units)), row.ProceedsCurrency));
        if (reversal)
        {
            amount = -amount;
            net = -net;
        }

        NTransaction? payment = null;
        if (row.PurchaseDate is { } purchased && paymentsByDay.TryGetValue((sub.Id, purchased), out var candidates))
        {
            payment = candidates.MaxBy(p => p.Gross);
        }

        if (payment == null)
        {
            batch.Warnings.Add($"Apple refund on {row.EventDate:yyyy-MM-dd} for a purchase on {row.PurchaseDate:yyyy-MM-dd} " +
                               "has no matching payment in the reports (bought before they start?)");
        }

        var full = false;
        if (payment != null)
        {
            var before = refunded.GetValueOrDefault(payment.ExternalId);
            var after = before - amount;
            refunded[payment.ExternalId] = after;
            full = !reversal && before < payment.Gross && after >= payment.Gross;
        }

        batch.Transactions.Add(new NTransaction(
            externalId, row.SubscriberId, sub.Id, payment?.GroupId, TransactionType.Refund, on, null, null,
            row.Currency, amount, 0, net, row.ProceedsCurrency, false, payment?.GroupId, full, Provenance.Report, true));
    }

    private static IEnumerable<Row> Parse(DateOnly day, string text, List<string> warnings, ref int noSubscriber)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            return [];
        }

        var header = lines[0].TrimEnd('\r').Split('\t');
        var col = header.Select((h, i) => (h.Trim(), i)).ToDictionary(x => x.Item1, x => x.i, StringComparer.OrdinalIgnoreCase);
        string[] required = ["Event Date", "Subscription Group ID", "Subscription Apple ID", "Standard Subscription Duration",
            "Customer Price", "Customer Currency", "Developer Proceeds", "Proceeds Currency", "Subscriber ID", "Units"];
        var missing = required.Where(r => !col.ContainsKey(r)).ToList();
        if (missing.Count > 0)
        {
            warnings.Add($"Apple report for {day:yyyy-MM-dd} is missing columns {string.Join(", ", missing)} and was skipped");
            return [];
        }

        var result = new List<Row>();
        foreach (var raw in lines.Skip(1))
        {
            var line = raw.TrimEnd('\r');
            var f = line.Split('\t');
            string? Get(string name) => col.TryGetValue(name, out var i) && i < f.Length && f[i].Trim().Length > 0 ? f[i].Trim() : null;

            var subscriber = Get("Subscriber ID");
            if (subscriber == null)
            {
                noSubscriber++;
                continue;
            }

            var eventDate = ParseDate(Get("Event Date")) ?? day;
            var currency = Get("Customer Currency")?.ToUpperInvariant() ?? "USD";
            result.Add(new Row(
                eventDate, subscriber, Get("Subscription Group ID") ?? "", Get("Subscription Apple ID") ?? "",
                Get("Subscription Name"), Get("Standard Subscription Duration") ?? "1 Month",
                Get("Subscription Offer Type"), Get("Subscription Offer Duration"),
                ParseDecimal(Get("Customer Price")), currency, ParseDecimal(Get("Developer Proceeds")),
                Get("Proceeds Currency")?.ToUpperInvariant() ?? currency,
                string.Equals(Get("Refund"), "Yes", StringComparison.OrdinalIgnoreCase),
                ParseDate(Get("Purchase Date")), ParseDecimal(Get("Units")),
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(line)))[..16].ToLowerInvariant()));
        }

        return result;
    }

    private static decimal ParseDecimal(string? s) =>
        decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : 0;

    private static DateOnly? ParseDate(string? s) =>
        s != null && (DateOnly.TryParseExact(s, ["yyyy-MM-dd", "MM/dd/yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            ? d
            : null;

    /// <summary>"7 Days", "2 Weeks", "1 Month", "3 Months", "1 Year"</summary>
    private static (int Count, string Unit) ParseDuration(string duration)
    {
        var parts = duration.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var count = parts.Length > 0 && int.TryParse(parts[0], out var c) ? c : 1;
        var unit = parts.Length > 1 ? parts[1].ToLowerInvariant().TrimEnd('s') : "month";
        return (count, unit);
    }

    public static DateTime AddDuration(DateTime start, string duration)
    {
        var (count, unit) = ParseDuration(duration);
        return unit switch
        {
            "day" => start.AddDays(count),
            "week" => start.AddDays(7 * count),
            "year" => start.AddYears(count),
            _ => start.AddMonths(count)
        };
    }

    public static decimal Months(string duration)
    {
        var (count, unit) = ParseDuration(duration);
        return unit switch
        {
            "day" when count % 7 == 0 => count / 7 * 12m / 52m,
            "day" => count * 12m / 365m,
            "week" => count * 12m / 52m,
            "year" => count * 12m,
            _ => count
        };
    }

    private static (BillingInterval, int) Interval(string duration)
    {
        var (count, unit) = ParseDuration(duration);
        return unit switch
        {
            "day" when count % 7 == 0 => (BillingInterval.Week, count / 7),
            "day" => (BillingInterval.Day, count),
            "week" => (BillingInterval.Week, count),
            "year" => (BillingInterval.Year, count),
            _ => (BillingInterval.Month, count)
        };
    }
}
