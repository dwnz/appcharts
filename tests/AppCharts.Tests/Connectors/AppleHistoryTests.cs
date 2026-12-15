using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AppCharts.Model;
using AppCharts.Services.Connectors.Apple;
using AppCharts.Services.Security;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AppCharts.Tests.Connectors;

[TestFixture]
public class AppleHistoryNormalizerTests
{
    private static readonly DateTime Now = new(2026, 6, 30, 0, 0, 0, DateTimeKind.Utc);

    private static long Ms(string date) => new DateTimeOffset(DateTime.Parse(date + "T00:00:00Z").ToUniversalTime()).ToUnixTimeMilliseconds();

    private static Dictionary<string, object?> Tx(string id, string original, string from, string to, long? price = 99990,
        string currency = "NZD", string product = "pro.year", string? offer = null, string? revoked = null,
        string ownership = "PURCHASED", string environment = "Production", string? reason = null) => new()
    {
        ["transactionReason"] = reason,
        ["transactionId"] = id, ["originalTransactionId"] = original, ["productId"] = product,
        ["type"] = "Auto-Renewable Subscription", ["environment"] = environment, ["inAppOwnershipType"] = ownership,
        ["purchaseDate"] = Ms(from), ["originalPurchaseDate"] = Ms(from), ["expiresDate"] = Ms(to),
        ["price"] = price, ["currency"] = currency, ["offerDiscountType"] = offer,
        ["revocationDate"] = revoked == null ? null : Ms(revoked)
    };

    private static string History(params Dictionary<string, object?>[] txs) =>
        JsonSerializer.Serialize(txs.Select(t => t.Where(kv => kv.Value != null).ToDictionary()));

    private static readonly Dictionary<(string, string), NetRatio> Ratios = new()
    {
        [("2025-07", "NZD")] = new NetRatio(0.75m, "NZD"),
        [("2026-01", "NZD")] = new NetRatio(0.70m, "NZD")
    };

    [Test]
    public void Annual_renewals_go_back_to_the_first_purchase_and_link_to_app_users()
    {
        var history = History(
            Tx("1", "1", "2023-07-01", "2024-07-01"),
            Tx("2", "1", "2024-07-01", "2025-07-01"),
            Tx("3", "1", "2025-07-01", "2026-07-01"));

        var batch = AppleHistoryNormalizer.Normalize([history], new Dictionary<string, string> { ["1"] = "42" }, Ratios, Now);

        Assert.That(batch.Customers.Single().ExternalId, Is.EqualTo("user:42"));
        Assert.That(batch.Customers.Single().AppUserId, Is.EqualTo("42"));
        Assert.That(batch.Customers.Single().FirstSeen, Is.EqualTo(new DateTime(2023, 7, 1)));
        var sub = batch.Subscriptions.Single();
        Assert.That(sub.ExternalId, Is.EqualTo("1"));
        Assert.That(sub.Status, Is.EqualTo(SubscriptionStatus.Active));
        Assert.That(sub.Interval, Is.EqualTo(BillingInterval.Year));
        Assert.That(batch.Transactions, Has.Count.EqualTo(3));
        var last = batch.Transactions[2];
        Assert.That(last.Gross, Is.EqualTo(9999));
        Assert.That(last.Net, Is.EqualTo(7499)); // the July 2025 ratio
        Assert.That(last.NetEstimated, Is.True);
        Assert.That(last.PlanMonths, Is.EqualTo(12m));
        Assert.That(batch.Warnings, Has.Some.Contains("nearest month"));
    }

    /// <summary>The movements the metrics engine makes from a history, in NZD (every amount converts 1:1)</summary>
    private static List<MovementType> Movements(string history, DateOnly today)
    {
        var batch = AppleHistoryNormalizer.Normalize([history], new Dictionary<string, string> { ["1"] = "42" }, Ratios,
            today.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        // A lapse and a purchase again is a second subscription: number them, and give each its transactions
        var ids = batch.Subscriptions.Select((x, i) => (x.ExternalId, Id: i + 1L)).ToDictionary(x => x.ExternalId, x => x.Id);
        var txs = batch.Transactions.Select(t => new AppCharts.Services.Metrics.EngineTransaction(ids[t.SubscriptionExternalId!], t.Type, t.Occurred, t.PeriodStart,
            t.PeriodEnd, t.Currency, t.Gross, t.Gross, t.Net, t.ExternalId, t.GroupId, t.RefundOf, t.IsFullRefund, true, t.PlanMonths)).ToList();
        var result = AppCharts.Services.Metrics.MetricsEngine.Run(
            batch.Subscriptions.Select(sub => new AppCharts.Services.Metrics.EngineSubscription(ids[sub.ExternalId], 1, sub.CustomerExternalId,
                Provider.Apple, sub.Interval, sub.IntervalCount, sub.Status, sub.Started, sub.TrialStart, sub.TrialEnd, sub.Ended)).ToList(), txs,
            new AppCharts.Services.Metrics.EngineOptions(MetricsMode.Linked, today, TimeZoneInfo.FindSystemTimeZoneById("Pacific/Auckland")));
        return result.Movements.Select(m => m.Type).ToList();
    }

    [Test]
    public void Renewal_after_a_billing_retry_is_continuous()
    {
        // Renewal due 1 Nov failed; Apple's retry charged it on 20 Nov, starting a new month from then
        var history = History(
            Tx("1", "1", "2026-09-01", "2026-10-01", price: 7990, product: "pro.month", reason: "PURCHASE"),
            Tx("2", "1", "2026-10-01", "2026-11-01", price: 7990, product: "pro.month", reason: "RENEWAL"),
            Tx("3", "1", "2026-11-20", "2026-12-20", price: 7990, product: "pro.month", reason: "RENEWAL"));

        var batch = AppleHistoryNormalizer.Normalize([history], new Dictionary<string, string>(), Ratios, Now);
        var retried = batch.Transactions.Single(t => t.ExternalId == "3");
        Assert.That(retried.PeriodStart, Is.EqualTo(new DateTime(2026, 11, 1)));
        Assert.That(retried.Occurred, Is.EqualTo(new DateTime(2026, 11, 20)));
        Assert.That(retried.PlanMonths, Is.EqualTo(1m));
        Assert.That(batch.Warnings, Has.Some.Contains("retry"));

        Assert.That(Movements(history, new DateOnly(2026, 12, 10)), Is.EqualTo(new[] { MovementType.New }));
    }

    [Test]
    public void Customer_coming_back_or_a_long_gap_is_churn_and_reactivation()
    {
        var resubscribed = History(
            Tx("1", "1", "2026-09-01", "2026-10-01", price: 7990, product: "pro.month", reason: "PURCHASE"),
            Tx("2", "1", "2026-10-20", "2026-11-20", price: 7990, product: "pro.month", reason: "PURCHASE"));
        Assert.That(Movements(resubscribed, new DateOnly(2026, 11, 10)),
            Is.EqualTo(new[] { MovementType.New, MovementType.Churn, MovementType.Reactivation }));

        var beyondRetries = History(
            Tx("1", "1", "2026-01-01", "2026-02-01", price: 7990, product: "pro.month", reason: "PURCHASE"),
            Tx("2", "1", "2026-04-15", "2026-05-15", price: 7990, product: "pro.month", reason: "RENEWAL"));
        Assert.That(Movements(beyondRetries, new DateOnly(2026, 5, 10)),
            Is.EqualTo(new[] { MovementType.New, MovementType.Churn, MovementType.Reactivation }));
    }

    [Test]
    public void Buying_again_after_a_lapse_is_a_new_subscription_under_the_same_original_id()
    {
        // Apple reuses the original transaction id: a yearly plan from 2024 that ran out in 2025, bought again in 2026
        var history = History(
            Tx("1", "1", "2024-06-03", "2025-06-10", product: "pro.year", reason: "PURCHASE"),
            Tx("2", "1", "2026-04-16", "2027-04-16", product: "pro.year", reason: "PURCHASE"));
        var batch = AppleHistoryNormalizer.Normalize([history], new Dictionary<string, string> { ["1"] = "26846" }, Ratios, Now);

        var subs = batch.Subscriptions.OrderBy(s => s.Started).ToList();
        Assert.That(subs.Select(s => s.ExternalId), Is.EqualTo(new[] { "1:1", "1" }), "the current one keeps the original id");
        Assert.That((subs[0].Status, subs[0].Ended), Is.EqualTo((SubscriptionStatus.Ended, (DateTime?)new DateTime(2025, 6, 10))));
        Assert.That((subs[1].Status, subs[1].Started), Is.EqualTo((SubscriptionStatus.Active, new DateTime(2026, 4, 16))));
        Assert.That(batch.Transactions.Single(t => t.ExternalId == "2").SubscriptionExternalId, Is.EqualTo("1"));
        Assert.That(batch.Customers.Single().ExternalId, Is.EqualTo("user:26846"), "still one customer");

        // Renewing on time, or on a retry, stays one subscription
        var renewing = AppleHistoryNormalizer.Normalize([History(
            Tx("1", "1", "2025-01-01", "2026-01-01", reason: "PURCHASE"),
            Tx("2", "1", "2026-01-01", "2027-01-01", reason: "RENEWAL"))], new Dictionary<string, string>(), Ratios, Now);
        Assert.That(renewing.Subscriptions.Single().ExternalId, Is.EqualTo("1"));
    }

    [Test]
    public void Lapsed_subscription_ends_at_its_last_expiry()
    {
        var batch = AppleHistoryNormalizer.Normalize([History(Tx("1", "1", "2024-01-01", "2025-01-01"))],
            new Dictionary<string, string>(), Ratios, Now);

        var sub = batch.Subscriptions.Single();
        Assert.That(sub.Status, Is.EqualTo(SubscriptionStatus.Ended));
        Assert.That(sub.Ended, Is.EqualTo(new DateTime(2025, 1, 1)));
        Assert.That(batch.Customers.Single().ExternalId, Is.EqualTo("apple:1"));
        Assert.That(batch.Warnings, Has.Some.Contains("aren't in the user links"));
    }

    [Test]
    public void Trials_family_sharing_and_sandbox_carry_no_money()
    {
        var batch = AppleHistoryNormalizer.Normalize([
            History(
                Tx("1", "1", "2026-06-25", "2026-07-02", price: 0, offer: "FREE_TRIAL"),
                Tx("9", "9", "2026-01-01", "2027-01-01", ownership: "FAMILY_SHARED"),
                Tx("8", "8", "2026-01-01", "2027-01-01", environment: "Sandbox"))
        ], new Dictionary<string, string> { ["1"] = "42" }, Ratios, Now);

        Assert.That(batch.Transactions, Is.Empty);
        var sub = batch.Subscriptions.Single();
        Assert.That(sub.Status, Is.EqualTo(SubscriptionStatus.Trialing));
        Assert.That(sub.TrialEnd, Is.EqualTo(new DateTime(2026, 7, 2)));
    }

    [Test]
    public void Unpaid_trial_takes_its_interval_from_paid_periods_of_the_same_product()
    {
        var batch = AppleHistoryNormalizer.Normalize([
            History(
                // Trials that never paid: one annual, one monthly, one on a product nobody has paid for
                Tx("1", "1", "2026-05-01", "2026-05-08", price: 0, offer: "FREE_TRIAL", product: "pro.year"),
                Tx("2", "2", "2026-05-01", "2026-05-08", price: 0, offer: "FREE_TRIAL", product: "pro.month"),
                Tx("3", "3", "2026-05-01", "2026-05-08", price: 0, offer: "FREE_TRIAL", product: "pro.new"),
                // Others who paid
                Tx("4", "4", "2026-01-01", "2027-01-01", product: "pro.year"),
                Tx("5", "5", "2026-06-01", "2026-07-01", price: 7990, product: "pro.month"),
                // These don't decide the interval: sandbox purchases, and offers paid up front for several months
                Tx("6", "6", "2026-01-01", "2027-01-01", product: "pro.month", environment: "Sandbox"),
                Tx("7", "7", "2026-01-01", "2027-01-01", product: "pro.month", environment: "Sandbox"),
                Tx("8", "8", "2026-01-01", "2026-07-01", price: 29990, product: "pro.month", offer: "PAY_UP_FRONT"),
                Tx("9", "9", "2026-01-01", "2026-07-01", price: 29990, product: "pro.month", offer: "PAY_UP_FRONT"))
        ], new Dictionary<string, string>(), Ratios, Now);

        var byId = batch.Subscriptions.ToDictionary(s => s.ExternalId);
        Assert.That(byId["1"].Status, Is.EqualTo(SubscriptionStatus.Ended));
        Assert.That(byId["1"].Interval, Is.EqualTo(BillingInterval.Year));
        Assert.That((byId["2"].Interval, byId["2"].IntervalCount), Is.EqualTo((BillingInterval.Month, 1)));
        Assert.That(byId["3"].Interval, Is.EqualTo(BillingInterval.Month));
        Assert.That(byId["4"].Interval, Is.EqualTo(BillingInterval.Year));
    }

    [Test]
    public void Revoked_transaction_is_a_full_refund()
    {
        var batch = AppleHistoryNormalizer.Normalize([History(Tx("1", "1", "2026-01-10", "2027-01-10", revoked: "2026-01-20"))],
            new Dictionary<string, string>(), Ratios, Now);

        var refund = batch.Transactions.Single(t => t.Type == TransactionType.Refund);
        Assert.That(refund.Gross, Is.EqualTo(-9999));
        Assert.That(refund.Net, Is.EqualTo(-6999));
        Assert.That(refund.RefundOf, Is.EqualTo("1"));
        Assert.That(refund.IsFullRefund, Is.True);
    }

    [Test]
    public void Missing_price_uses_the_usual_price_and_duplicates_count_once()
    {
        var first = History(Tx("1", "1", "2025-01-01", "2026-01-01"), Tx("2", "1", "2026-01-01", "2027-01-01", price: null));
        var batch = AppleHistoryNormalizer.Normalize([first, first], new Dictionary<string, string>(), Ratios, Now);

        Assert.That(batch.Transactions, Has.Count.EqualTo(2));
        Assert.That(batch.Transactions.All(t => t.Gross == 9999), Is.True);
    }

    [Test]
    public void Unknown_currency_falls_back_to_the_small_business_program_share()
    {
        var batch = AppleHistoryNormalizer.Normalize([History(Tx("1", "1", "2026-03-01", "2026-04-01", price: 4990, currency: "AUD",
            product: "pro.month"))], new Dictionary<string, string>(), Ratios, Now);

        var tx = batch.Transactions.Single();
        Assert.That(tx.Net, Is.EqualTo(424)); // 85%: the Small Business Program rate
        Assert.That(tx.NetCurrency, Is.EqualTo("AUD"));
        Assert.That(batch.Subscriptions.Single().Interval, Is.EqualTo(BillingInterval.Month));
    }

    [Test]
    public void Links_the_tokens_own_subscription_before_the_accounts_others()
    {
        // Two app users share an Apple account: each token's own subscription goes to its own user
        var shared = History(Tx("1", "1", "2025-01-01", "2026-01-01"), Tx("5", "5", "2025-02-01", "2026-02-01"),
            Tx("7", "7", "2025-03-01", "2026-03-01"));
        var linked = AppleHistoryNormalizer.LinkUsers([("1", shared), ("6", shared)],
            new Dictionary<string, string> { ["1"] = "42", ["6"] = "43" });

        Assert.That(linked["1"], Is.EqualTo("42"));
        Assert.That(linked["7"], Is.EqualTo("42")); // claimed by no token: first account user
        Assert.That(linked.ContainsKey("5"), Is.True);

        // A token that is a later transaction id still finds its subscription
        var renewal = History(Tx("10", "10", "2025-01-01", "2026-01-01"), Tx("11", "10", "2026-01-01", "2027-01-01"));
        Assert.That(AppleHistoryNormalizer.LinkUsers([("11", renewal)], new Dictionary<string, string> { ["11"] = "50" })["10"],
            Is.EqualTo("50"));
    }

    [Test]
    public void Latest_expiry_of_a_history()
    {
        Assert.That(AppleHistoryNormalizer.LatestExpiry("[]"), Is.Null);
        Assert.That(AppleHistoryNormalizer.LatestExpiry(History(Tx("1", "1", "2025-01-01", "2026-01-01"), Tx("2", "1", "2026-01-01", "2027-01-01"))),
            Is.EqualTo(new DateTime(2027, 1, 1)));
    }

    [Test]
    public void Retired_rows_keep_their_purchase_and_the_current_row_owns_it()
    {
        // 3000000001 moved from user 10 to user 11; 550000000000555 has only retired rows, the later on user 21
        var ids = AppleHistoryNormalizer.ParseUserLinks(
            "store,token,user_id\n" +
            "apple,3000000001-DELETED-2024-3-1,10\n" +
            "apple,3000000001,11\n" +
            "apple,550000000000555-DELETED,20\n" +
            "apple,550000000000555-DELETED-2025-1-2,21\n" +
            "apple,-DELETED,22\n");

        Assert.That(ids.Select(i => (i.Token, i.Retired)), Is.EqualTo(new[]
        {
            ("3000000001", true), ("3000000001", false), ("550000000000555", true), ("550000000000555", true)
        }));
        Assert.That(ids.All(i => AppleConnector.IsTransactionId(i.Token)), Is.True);

        var users = AppleHistoryNormalizer.UserByToken(ids);
        Assert.That(users["3000000001"], Is.EqualTo("11"));
        Assert.That(users["550000000000555"], Is.EqualTo("21"));

        // Current row first in the export: it still wins
        var reversed = AppleHistoryNormalizer.ParseUserLinks("store,token,user_id\napple,9,11\napple,9-DELETED-2024-3-1,10\n");
        Assert.That(AppleHistoryNormalizer.UserByToken(reversed)["9"], Is.EqualTo("11"));
    }

    [TestCase("230000000000004-MOVED-2024-3-15", "230000000000004")]
    [TestCase("23000000000003-MOVED-2024-11-5", "23000000000003")]
    [TestCase("2300000000000045-MOVED-2025-10-21", "2300000000000045")]
    [TestCase("230000000000004-OLD", "230000000000004")]
    [TestCase("OLD-230000000000004", "230000000000004")]
    [TestCase("230000000000004_OLD", "230000000000004")]
    [TestCase("230000000000004-2024-03-15", "230000000000004")]
    [TestCase("230000000000004_2024-03-15", "230000000000004")]
    [TestCase("DELETED-230000000000004", "230000000000004")]
    [TestCase("230000000000004-DELTED", "230000000000004")]
    [TestCase("230000000000004-DELETED-2024-3-1", "230000000000004")]
    [TestCase("530000000000011-ARCHIVED", "530000000000011")]
    [TestCase("540000000000022_OLD-ARCHIVED", "540000000000022")]
    [TestCase("490000000000033-ARCHIVED", "490000000000033")]
    public void Marked_apple_tokens_are_retired_rows_of_their_purchase(string token, string id)
    {
        var parsed = AppleHistoryNormalizer.ParseUserLinks($"store,token,user_id\napple,{token},7\n").Single();
        Assert.That((parsed.Token, parsed.Retired), Is.EqualTo((id, true)));
    }

    [TestCase("PENDING")]
    [TestCase("ios")]
    [TestCase("-DELETED")]
    public void Apple_tokens_without_a_purchase_id_are_left_out(string token) =>
        Assert.That(AppleHistoryNormalizer.ParseUserLinks($"store,token,user_id\napple,{token},7\n"), Is.Empty);

    [Test]
    public void Parses_user_links()
    {
        var ids = AppleHistoryNormalizer.ParseUserLinks(
            "store,token,user_id,product,created\napple,2000001,42,pro,2024-01-01\nGoogle, abc.def ,43,,\nstripe,,44,,\n");

        Assert.That(ids, Is.EqualTo(new[] { new UserLink("apple", "2000001", "42"), new UserLink("google", "abc.def", "43") }));
    }
}

[TestFixture]
public class AppleNetRatioTests
{
    [Test]
    public void Ratio_is_proceeds_over_price_per_month_and_currency()
    {
        const string header =
            "Event Date\tApp Name\tApp Apple ID\tSubscription Name\tSubscription Apple ID\tSubscription Group ID\t" +
            "Standard Subscription Duration\tSubscription Offer Name\tPromotional Offer ID\tSubscription Offer Type\t" +
            "Subscription Offer Duration\tMarketing Opt-In Duration\tCustomer Price\tCustomer Currency\tDeveloper Proceeds\t" +
            "Proceeds Currency\tPreserved Pricing\tProceeds Reason\tClient\tDevice\tCountry\tSubscriber ID\t" +
            "Subscriber ID Reset\tRefund\tPurchase Date\tUnits";
        static string Row(string date, string subscriber) => string.Join('\t', date, "Example", "999", "Pro", "111", "2000",
            "1 Year", "", "", "", "", "", "100.00", "NZD", "73.91", "NZD", "", "", "", "iPhone", "NZ", subscriber, "", "", "", "1");
        var text = header + "\n" + Row("2026-05-03", "5") + "\n" + Row("2026-05-04", "6") + "\n";
        var ratios = AppleNormalizer.NetRatios([(new DateOnly(2026, 5, 3), text)]);

        Assert.That(ratios[("2026-05", "NZD")].Ratio, Is.EqualTo(0.7391m).Within(0.0001m));
        Assert.That(ratios[("2026-05", "NZD")].ProceedsCurrency, Is.EqualTo("NZD"));
    }
}

[TestFixture]
public class AppleServerClientTests
{
    private ECDsa Key = null!;

    [OneTimeSetUp]
    public void CreateKey() => Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    [OneTimeTearDown]
    public void DisposeKey() => Key.Dispose();

    private class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Urls.Add(request.RequestUri!.ToString());
            return Task.FromResult(respond(request));
        }
    }

    private AppleServerClient Client(FakeHandler handler) =>
        new(new HttpClient(handler), new AppleCredentials("issuer-1", "KEY123", "unused", "85912345", null, "IAP456",
            Key.ExportPkcs8PrivateKeyPem(), "com.example.app"), TimeProvider.System);

    private static string Jws(object payload) =>
        $"{Base64UrlEncoder.Encode("{\"alg\":\"ES256\"}")}.{Base64UrlEncoder.Encode(JsonSerializer.Serialize(payload))}.sig";

    private static HttpResponseMessage Json(object body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    [Test]
    public async Task Token_is_signed_with_the_in_app_key_and_names_the_bundle()
    {
        var token = Client(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))).Token();

        var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = "issuer-1",
            ValidAudience = "appstoreconnect-v1",
            IssuerSigningKey = new ECDsaSecurityKey(ECDsa.Create(Key.ExportParameters(false)))
        });
        Assert.That(result.IsValid, Is.True, result.Exception?.Message);
        var jwt = new JsonWebToken(token);
        Assert.That(jwt.Kid, Is.EqualTo("IAP456"));
        Assert.That(jwt.GetClaim("bid").Value, Is.EqualTo("com.example.app"));
    }

    [Test]
    public async Task Pages_through_the_history()
    {
        var handler = new FakeHandler(r => r.RequestUri!.Query.Contains("revision=r1")
            ? Json(new { signedTransactions = new[] { Jws(new { transactionId = "2" }) }, hasMore = false, revision = "r2" })
            : Json(new { signedTransactions = new[] { Jws(new { transactionId = "1" }) }, hasMore = true, revision = "r1" }));

        var (result, txs) = await Client(handler).HistoryAsync("1000", CancellationToken.None);

        Assert.That(result, Is.EqualTo(HistoryResult.Found));
        Assert.That(txs.Select(t => t.GetProperty("transactionId").GetString()), Is.EqualTo(new[] { "1", "2" }));
        Assert.That(handler.Urls[0], Does.StartWith("https://api.storekit.itunes.apple.com/inApps/v2/history/1000?sort=ASCENDING"));
    }

    [Test]
    public async Task Unknown_id_is_not_found()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)
            { Content = new StringContent("{\"errorCode\":4040010,\"errorMessage\":\"Transaction id not found.\"}") });

        var (result, txs) = await Client(handler).HistoryAsync("0", CancellationToken.None);

        Assert.That(result, Is.EqualTo(HistoryResult.NotFound));
        Assert.That(txs, Is.Empty);
    }

    [Test]
    public async Task Id_apple_rejects_is_invalid_not_an_error()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
            { Content = new StringContent("{\"errorCode\":4000006,\"errorMessage\":\"Invalid transaction id.\"}") });

        var (result, txs) = await Client(handler).HistoryAsync("123", CancellationToken.None);

        Assert.That(result, Is.EqualTo(HistoryResult.Invalid));
        Assert.That(txs, Is.Empty);
    }

    [TestCase("2000000123456789", true)]
    [TestCase("PENDING", false)]
    [TestCase("", false)]
    [TestCase("MIIT2gYJKoZIhvcNAQcCoIITyzCCE8cCAQExCzAJBgUrDgMCGgUAMIIDewYJKoZIhvcNAQcBoIIDbASCA2gxggNkMAoCAQgCAQEEAhYAMAoCARQCAQEEAgwAMAsCAQ", false)]
    public void Only_digit_tokens_are_transaction_ids(string token, bool expected) =>
        Assert.That(AppleConnector.IsTransactionId(token), Is.EqualTo(expected));

    [Test]
    public void Refused_key_throws()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("") });

        var e = Assert.ThrowsAsync<AppleApiException>(() => Client(handler).HistoryAsync("0", CancellationToken.None));
        Assert.That(e!.Status, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    private class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private async Task<string?> TestKey(HttpStatusCode status, string body)
    {
        var protector = new CredentialProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
        var connector = new AppleConnector(protector, null!, new Factory(new FakeHandler(_ =>
            new HttpResponseMessage(status) { Content = new StringContent(body) })), TimeProvider.System, null!);
        var encrypted = protector.Protect(new AppleCredentials("issuer-1", "KEY123", "unused", "1", null, "IAP456",
            Key.ExportPkcs8PrivateKeyPem(), "com.example.app"));
        return await connector.TestHistoryKeyAsync(encrypted, CancellationToken.None);
    }

    [Test]
    public async Task Key_check_passes_when_apple_only_objects_to_the_id()
    {
        Assert.That(await TestKey(HttpStatusCode.NotFound, "{\"errorCode\":4040010}"), Is.Null);
        Assert.That(await TestKey(HttpStatusCode.BadRequest, "{\"errorCode\":4000006,\"errorMessage\":\"Invalid transaction id.\"}"), Is.Null);
        Assert.That(await TestKey(HttpStatusCode.Unauthorized, ""), Does.Contain("refused the In-App Purchase key"));
    }
}
