using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Services.Connectors.Apple;
using AppCharts.Services.Connectors.ChartMogul;
using AppCharts.Services.Connectors.Google;
using AppCharts.Services.Connectors.Backend;
using AppCharts.Services.Ledger;

namespace AppCharts.Tests.Connectors;

[TestFixture]
public class BackendFeedTests
{
    private static readonly DateTime Now = new(2026, 6, 30, 0, 0, 0, DateTimeKind.Utc);

    private static string B64Url(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Jws(object payload) => $"{B64Url("{\"alg\":\"ES256\"}")}.{B64Url(JsonSerializer.Serialize(payload))}.sig";

    private static long Ms(string date) => new DateTimeOffset(DateTime.Parse(date + "T00:00:00Z").ToUniversalTime()).ToUnixTimeMilliseconds();

    private static Dictionary<string, object?> AppleTx(string id, string original, string from, string to, long price = 14990) => new()
    {
        ["transactionId"] = id, ["originalTransactionId"] = original, ["productId"] = "pro.month",
        ["type"] = "Auto-Renewable Subscription", ["environment"] = "Production", ["inAppOwnershipType"] = "PURCHASED",
        ["purchaseDate"] = Ms(from), ["originalPurchaseDate"] = Ms(from), ["expiresDate"] = Ms(to),
        ["price"] = price, ["currency"] = "NZD", ["transactionReason"] = "RENEWAL"
    };

    private static string AppleBody(string type, object tx) => JsonSerializer.Serialize(new
    {
        notificationType = type, notificationUUID = Guid.NewGuid(),
        data = new { bundleId = "com.example.app", environment = "Production", signedTransactionInfo = Jws(tx) }
    });

    private static string GoogleBody(int type, string token) =>
        JsonSerializer.Serialize(new { version = "1.0", packageName = "com.example.app", subscriptionNotification = new { notificationType = type, purchaseToken = token, subscriptionId = "pro" } });

    private static string Purchase(string order, string expiry, string? linked = null, string basePlan = "monthly",
        string? phase = "basePrice", string? price = null, string? start = null) =>
        new JsonObject
        {
            ["latestOrderId"] = order,
            ["startTime"] = start,
            ["linkedPurchaseToken"] = linked,
            ["lineItems"] = new JsonArray(new JsonObject
            {
                ["productId"] = "pro",
                ["expiryTime"] = expiry,
                ["offerDetails"] = new JsonObject { ["basePlanId"] = basePlan },
                ["offerPhase"] = phase == null ? null : new JsonObject { [phase] = new JsonObject() },
                ["autoRenewingPlan"] = price == null ? null : new JsonObject
                {
                    ["recurringPrice"] = new JsonObject { ["currencyCode"] = "NZD", ["units"] = price, ["nanos"] = 990000000 }
                }
            })
        }.ToJsonString();

    private static StoreEvent GoogleEvent(string id, int type, string token, string? purchase, DateTime received)
    {
        var page = BackendConnector.ParsePage(JsonSerializer.Serialize(new
        {
            events = new[] { new { id, store = "google", created = received.ToString("yyyy-MM-ddTHH:mm:ss"), body = GoogleBody(type, token), purchase } },
            hasMore = false
        }));
        return BackendConnector.Parse(page.Events[0])!;
    }

    [Test]
    public void A_page_of_apple_and_google_events_is_read()
    {
        var json = JsonSerializer.Serialize(new
        {
            events = new object[]
            {
                new { id = "aB3", store = "apple", created = "2026-06-29T10:00:00", body = AppleBody("DID_RENEW", AppleTx("9", "1", "2026-06-29", "2026-07-29")), purchase = (string?)null },
                new { id = "aB4", store = "google", created = "2026-06-29T11:00:00Z", body = GoogleBody(2, "tok-1"), purchase = (string?)Purchase("GPA.1..3", "2026-07-29T11:00:00Z") },
                new { id = "aB5", store = "apple", created = "2026-06-29T12:00:00", body = """{"notificationType":"TEST"}""", purchase = (string?)null }
            },
            hasMore = true
        });

        var page = BackendConnector.ParsePage(json);
        Assert.That(page.HasMore, Is.True);
        var events = page.Events.Select(BackendConnector.Parse).ToList();

        var apple = events[0]!;
        Assert.That((apple.Store, apple.Type, apple.Token, apple.TransactionId), Is.EqualTo((Provider.Apple, "DID_RENEW", "1", "9")));
        Assert.That(apple.Received, Is.EqualTo(new DateTime(2026, 6, 29, 10, 0, 0, DateTimeKind.Utc)), "no offset means UTC");
        Assert.That(JsonNode.Parse(apple.Detail)!["price"]!.GetValue<long>(), Is.EqualTo(14990), "the decoded transaction is kept");

        var google = events[1]!;
        Assert.That((google.Store, google.Type, google.Token, google.TransactionId), Is.EqualTo((Provider.Google, "2", "tok-1", "GPA.1..3")));
        Assert.That(events[2], Is.Null, "a test notification has no transaction");
    }

    [Test]
    public void The_feed_can_say_which_user_each_purchase_belongs_to()
    {
        var json = JsonSerializer.Serialize(new
        {
            events = new object[]
            {
                new { id = "1", store = "google", created = "2026-06-29T11:00:00Z", body = GoogleBody(2, "tok-1"), purchase = (object?)Purchase("GPA.1..3", "2026-07-29T11:00:00Z"), userId = (object?)"u-42" },
                new { id = "2", store = "google", created = "2026-06-29T12:00:00Z", body = GoogleBody(2, "tok-2"), purchase = (object?)Purchase("GPA.2..3", "2026-07-29T11:00:00Z"), userId = (object?)77 },
                new { id = "3", store = "google", created = "2026-06-29T13:00:00Z", body = GoogleBody(2, "tok-3"), purchase = (object?)Purchase("GPA.3..3", "2026-07-29T11:00:00Z"), userId = (object?)null }
            },
            hasMore = false
        });

        var events = BackendConnector.ParsePage(json).Events.Select(BackendConnector.Parse).ToList();

        Assert.That(events.Select(e => e!.UserId), Is.EqualTo(new[] { "u-42", "77", null }), "a string or a number; optional");
    }

    [Test]
    public void A_body_sent_as_an_object_is_read_like_a_string()
    {
        var json = JsonSerializer.Serialize(new
        {
            events = new[] { new { id = "1", store = "google", created = "2026-06-29T11:00:00Z", body = JsonNode.Parse(GoogleBody(2, "tok-1")), purchase = JsonNode.Parse(Purchase("GPA.1..3", "2026-07-29T11:00:00Z")) } },
            hasMore = false
        });

        var e = BackendConnector.Parse(BackendConnector.ParsePage(json).Events.Single())!;
        Assert.That((e.Token, e.TransactionId), Is.EqualTo(("tok-1", "GPA.1..3")));
    }

    [Test]
    public void The_user_links_csv_wins_over_the_feeds_user_ids()
    {
        var csv = new List<UserLink> { new("google", "tok-1", "from-csv") };
        var merged = BackendFeed.WithEventUsers(csv, [new UserLink("google", "tok-1", "from-feed"), new UserLink("google", "tok-2", "7")]);

        Assert.That(merged.Select(l => (l.Token, l.UserId)), Is.EqualTo(new[] { ("tok-1", "from-csv"), ("tok-2", "7") }));
    }

    [Test]
    public void A_google_order_id_is_read_from_the_line_item_when_the_purchase_has_no_latest_order_id()
    {
        var purchase = JsonNode.Parse(Purchase("GPA.3..1", "2026-07-29T11:00:00Z"))!.AsObject();
        purchase.Remove("latestOrderId");
        purchase["lineItems"]![0]!["latestSuccessfulOrderId"] = "GPA.3..1";
        var e = GoogleEvent("1", 2, "tok-3", purchase.ToJsonString(), Now);
        Assert.That(e.TransactionId, Is.EqualTo("GPA.3..1"));
    }

    [Test]
    public void Google_fields_sent_flat_are_read_as_a_purchase()
    {
        var page = BackendConnector.ParsePage(JsonSerializer.Serialize(new
        {
            events = new[]
            {
                new { id = "x", store = "google", created = "2026-06-29T11:00:00", body = GoogleBody(4, "tok-2"),
                    latestOrderId = "GPA.2", linkedPurchaseToken = "tok-1", productId = "pro", basePlanId = "annual", expiryTime = "2027-06-29T11:00:00Z" }
            }
        }));
        var e = BackendConnector.Parse(page.Events[0])!;
        Assert.That(e.TransactionId, Is.EqualTo("GPA.2"));
        var purchase = JsonNode.Parse(e.Detail)!["purchase"]!;
        Assert.That(purchase["linkedPurchaseToken"]!.GetValue<string>(), Is.EqualTo("tok-1"));
        Assert.That(purchase["lineItems"]![0]!["offerDetails"]!["basePlanId"]!.GetValue<string>(), Is.EqualTo("annual"));
    }

    [Test]
    public void An_apple_renewal_not_in_the_history_yet_counts_as_pending()
    {
        var history = JsonSerializer.Serialize(new[] { AppleTx("8", "1", "2026-05-29", "2026-06-29") });
        var renewal = JsonSerializer.Serialize(AppleTx("9", "1", "2026-06-29", "2026-07-29"));
        var known = JsonSerializer.Serialize(AppleTx("8", "1", "2026-05-29", "2026-06-29"));

        var (pending, ids) = AppleHistoryNormalizer.PendingHistory([history], [renewal, known, renewal]);
        Assert.That(ids, Is.EquivalentTo(new[] { "9" }));

        var batch = AppleHistoryNormalizer.Normalize([history, pending!], new Dictionary<string, string> { ["1"] = "42" },
            new Dictionary<(string, string), NetRatio>(), Now);
        AppleHistoryNormalizer.MarkPending(batch, ids);

        var confirmed = batch.Transactions.Single(t => t.ExternalId == "8");
        var renewed = batch.Transactions.Single(t => t.ExternalId == "9");
        Assert.That((confirmed.Verified, confirmed.Provenance), Is.EqualTo((true, Provenance.Api)));
        Assert.That((renewed.Verified, renewed.Provenance), Is.EqualTo((false, Provenance.BackendHint)));
        Assert.That(renewed.CustomerExternalId, Is.EqualTo("user:42"), "joins the same subscription and user");
        Assert.That(batch.Subscriptions.Single().Status, Is.EqualTo(SubscriptionStatus.Active));
    }

    private static NormalizedBatch GoogleBatch(params string[] rows)
    {
        const string header = "Order Number,Order Charged Date,Order Charged Timestamp,Financial Status,Device Model,Product Title,Product ID," +
                              "Product Type,SKU ID,Currency of Sale,Item Price,Taxes Collected,Charged Amount,City of Buyer,State of Buyer," +
                              "Postal Code of Buyer,Country of Buyer,Base Plan ID,Offer ID";
        return GoogleNormalizer.Normalize([header + "\n" + string.Join("\n", rows) + "\n"], [], null, Now);
    }

    private static string Sale(string order, DateTime charged, string price, string basePlan = "monthly") =>
        $"{order},{charged:yyyy-MM-dd},{new DateTimeOffset(charged).ToUnixTimeSeconds()},Charged,pixel,\"Example Pro\",com.example.app,subscription,pro,NZD,{price},1.95,0,,,,NZ,{basePlan},";

    [Test]
    public void A_google_renewal_not_in_a_report_yet_is_pending_at_the_last_price_and_linked_to_its_user()
    {
        var first = new DateTime(2026, 5, 28, 3, 0, 0, DateTimeKind.Utc);
        var batch = GoogleBatch(Sale("GPA.1", first, "13.04"));
        var renewedAt = new DateTime(2026, 6, 28, 3, 0, 0, DateTimeKind.Utc);
        var events = new[]
        {
            GoogleEvent("1", 4, "tok-old", Purchase("GPA.1", "2026-06-28T03:00:00Z"), first),
            GoogleEvent("2", 2, "tok-old", Purchase("GPA.1..0", "2026-07-28T03:00:00Z"), renewedAt)
        };
        var orders = events.Select(e => (e.Token!, e.TransactionId!, (string?)null)).ToList();

        GooglePending.Apply(batch, events, orders, [new UserLink("google", "tok-old", "42")], null, Now);

        Assert.That(batch.Transactions.Count(t => t.ExternalId == "GPA.1"), Is.EqualTo(1), "a reported order isn't added again");
        var pending = batch.Transactions.Single(t => t.ExternalId == "GPA.1..0");
        Assert.That((pending.Provenance, pending.Verified), Is.EqualTo((Provenance.BackendHint, false)));
        Assert.That((pending.Gross, pending.Tax), Is.EqualTo((1304 + 195, 195)), "priced like the last payment");
        Assert.That(pending.SubscriptionExternalId, Is.EqualTo("GPA.1"));
        Assert.That(pending.PeriodStart, Is.EqualTo(batch.Transactions.Single(t => t.ExternalId == "GPA.1").PeriodEnd), "continues the period before");
        Assert.That(pending.PeriodEnd, Is.EqualTo(new DateTime(2026, 7, 28, 3, 0, 0, DateTimeKind.Utc)));
        Assert.That(batch.Customers.Single().AppUserId, Is.EqualTo("42"));
    }

    [Test]
    public void A_new_google_purchase_uses_the_list_price_and_a_resubscribe_finds_its_user_through_the_old_token()
    {
        var batch = GoogleBatch();
        var at = new DateTime(2026, 6, 29, 3, 0, 0, DateTimeKind.Utc);
        var e = GoogleEvent("1", 4, "tok-new", Purchase("GPA.9", "2026-07-29T03:00:00Z", linked: "tok-old", price: "14"), at);

        GooglePending.Apply(batch, [e], [("tok-new", "GPA.9", "tok-old")], [new UserLink("google", "tok-old", "42")], null, Now);

        var t = batch.Transactions.Single();
        Assert.That((t.ExternalId, t.Gross, t.Currency, t.NetEstimated), Is.EqualTo(("GPA.9", 1499L, "NZD", true)));
        Assert.That(batch.Subscriptions.Single().Status, Is.EqualTo(SubscriptionStatus.Active));
        Assert.That(batch.Customers.Single().AppUserId, Is.EqualTo("42"));
    }

    [Test]
    public void A_google_free_trial_start_is_not_a_payment()
    {
        var batch = GoogleBatch();
        var at = new DateTime(2026, 6, 29, 3, 0, 0, DateTimeKind.Utc);
        var phase = GoogleEvent("1", 4, "t1", Purchase("GPA.7", "2026-07-06T03:00:00Z", phase: "freeTrial", price: "14"), at);
        var shortFirstPeriod = GoogleEvent("2", 4, "t2", Purchase("GPA.8", "2026-07-06T03:00:00Z", phase: null, price: "14"), at);

        GooglePending.Apply(batch, [phase, shortFirstPeriod], [], [], """
            {"subscriptions":[{"productId":"pro","basePlans":[{"basePlanId":"monthly","autoRenewingBasePlanType":{"billingPeriodDuration":"P1M"}}]}]}
            """, Now);

        Assert.That(batch.Transactions, Is.Empty);
    }

    private static List<GoogleTrial> Trials(params StoreEvent[] events) =>
        events.Select(e => GooglePending.TrialOf(e.Token!, e.TransactionId!, e.Received, e.Detail)).Where(t => t != null).Select(t => t!).ToList();

    private static List<(string, string, string?)> Orders(params StoreEvent[] events) =>
        events.Select(e => (e.Token!, e.TransactionId!, (string?)null)).ToList();

    [Test]
    public void A_google_trial_that_converted_is_on_the_subscription_its_first_payment_renews()
    {
        var trialStart = new DateTime(2026, 5, 1, 3, 0, 0, DateTimeKind.Utc);
        var trialEnd = trialStart.AddDays(7);
        var batch = GoogleBatch(Sale("GPA.0", trialStart.AddDays(-60), "13.04"), Sale("GPA.5..0", trialEnd, "13.04"));
        var started = GoogleEvent("1", 4, "tok-5", Purchase("GPA.5", "2026-05-08T03:00:00Z", phase: "freeTrial", start: "2026-05-01T03:00:00Z"), trialStart);
        var renewed = GoogleEvent("2", 2, "tok-5", Purchase("GPA.5..0", "2026-06-08T03:00:00Z"), trialEnd);

        GooglePending.Apply(batch, [], Orders(started, renewed), [new UserLink("google", "tok-5", "42")], null, Now, null,
            Trials(started, renewed));

        var sub = batch.Subscriptions.Single(s => s.ExternalId == "GPA.5");
        Assert.That((sub.TrialStart, sub.TrialEnd), Is.EqualTo(((DateTime?)trialStart, (DateTime?)trialEnd)));
        Assert.That(sub.CustomerExternalId, Is.EqualTo("user:42"));
        Assert.That(batch.Subscriptions, Has.Count.EqualTo(2), "no subscription of its own for the trial");
        Assert.That(batch.Warnings, Has.Some.Contains("1 on subscriptions that went on to pay"));
    }

    [Test]
    public void A_google_trial_without_a_payment_is_a_subscription_of_its_own_trialing_then_ended()
    {
        var batch = GoogleBatch();
        var open = GoogleEvent("1", 4, "tok-6", Purchase("GPA.6", "2026-07-04T03:00:00Z", phase: "freeTrial", start: "2026-06-27T03:00:00Z"),
            new DateTime(2026, 6, 27, 3, 0, 0, DateTimeKind.Utc));
        var lapsed = GoogleEvent("2", 4, "tok-7", Purchase("GPA.7", "2026-06-08T03:00:00Z", phase: "freeTrial", start: "2026-06-01T03:00:00Z"),
            new DateTime(2026, 6, 1, 3, 0, 0, DateTimeKind.Utc));
        // Revoked two days in: the latest notification has the trial's real end
        var revoked = GoogleEvent("3", 12, "tok-7", Purchase("GPA.7", "2026-06-03T03:00:00Z", phase: "freeTrial", start: "2026-06-01T03:00:00Z"),
            new DateTime(2026, 6, 3, 3, 0, 0, DateTimeKind.Utc));

        GooglePending.Apply(batch, [], Orders(open, lapsed, revoked), [new UserLink("google", "tok-6", "42")], null, Now, null,
            Trials(open, lapsed, revoked));

        var six = batch.Subscriptions.Single(s => s.ExternalId == "GPA.6");
        Assert.That((six.Status, six.CustomerExternalId, six.Ended), Is.EqualTo((SubscriptionStatus.Trialing, "user:42", (DateTime?)null)));
        Assert.That(six.TrialEnd, Is.EqualTo(new DateTime(2026, 7, 4, 3, 0, 0, DateTimeKind.Utc)));
        var seven = batch.Subscriptions.Single(s => s.ExternalId == "GPA.7");
        Assert.That((seven.Status, seven.CustomerExternalId), Is.EqualTo((SubscriptionStatus.Ended, "GPA.7")));
        Assert.That(seven.Ended, Is.EqualTo(new DateTime(2026, 6, 3, 3, 0, 0, DateTimeKind.Utc)));
        Assert.That(batch.Customers.Single(c => c.ExternalId == "user:42").AppUserId, Is.EqualTo("42"));
        Assert.That(batch.Transactions, Is.Empty);
    }

    [Test]
    public void A_google_trial_converting_now_is_pending_on_its_trial_subscription()
    {
        var batch = GoogleBatch();
        var trialStart = new DateTime(2026, 6, 22, 3, 0, 0, DateTimeKind.Utc);
        var started = GoogleEvent("1", 4, "tok-8", Purchase("GPA.8", "2026-06-29T03:00:00Z", phase: "freeTrial", start: "2026-06-22T03:00:00Z"), trialStart);
        var renewed = GoogleEvent("2", 2, "tok-8", Purchase("GPA.8..0", "2026-07-29T03:00:00Z", price: "14", start: "2026-06-22T03:00:00Z"),
            trialStart.AddDays(7));

        GooglePending.Apply(batch, [started, renewed], Orders(started, renewed), [], null, Now, null, Trials(started, renewed));

        var sub = batch.Subscriptions.Single();
        Assert.That((sub.ExternalId, sub.Status, sub.TrialEnd), Is.EqualTo(("GPA.8", SubscriptionStatus.Active, (DateTime?)trialStart.AddDays(7))));
        Assert.That(batch.Transactions.Single().ExternalId, Is.EqualTo("GPA.8..0"));
    }

    [Test]
    public void A_plan_switch_during_a_google_trial_is_still_a_trial()
    {
        var purchase = new JsonObject
        {
            ["latestOrderId"] = "GPA.9",
            ["lineItems"] = new JsonArray(new JsonObject
            {
                ["productId"] = "pro",
                ["expiryTime"] = "2026-07-04T03:00:00Z",
                ["offerPhase"] = new JsonObject { ["prorationPeriod"] = new JsonObject { ["originalOfferPhaseType"] = "FREE_TRIAL" } }
            })
        }.ToJsonString();
        var e = GoogleEvent("1", 4, "tok-9", purchase, new DateTime(2026, 6, 29, 3, 0, 0, DateTimeKind.Utc));

        Assert.That(Trials(e), Has.Count.EqualTo(1));
        Assert.That(Trials(GoogleEvent("2", 4, "tok-9", Purchase("GPA.9", "2026-07-29T03:00:00Z"), e.Received)), Is.Empty, "a paid phase isn't");
    }

    [Test]
    public void A_paid_google_purchase_refunded_within_a_week_is_not_a_trial()
    {
        var at = new DateTime(2026, 6, 1, 3, 0, 0, DateTimeKind.Utc);
        var batch = GoogleBatch(Sale("GPA.4", at, "13.04"));
        // No offer phase, and revoked after three days: by its length alone it looks like a trial
        var revoked = GoogleEvent("1", 12, "tok-4", Purchase("GPA.4", "2026-06-04T03:00:00Z", phase: null, start: "2026-06-01T03:00:00Z"), at.AddDays(3));

        GooglePending.Apply(batch, [], Orders(revoked), [], null, Now, null, Trials(revoked));

        Assert.That(Trials(revoked), Has.Count.EqualTo(1));
        Assert.That(batch.Subscriptions.Single().TrialStart, Is.Null);
    }

    [Test]
    public void A_google_subscription_whose_first_charge_is_its_first_renewal_began_with_a_trial()
    {
        var earliest = new DateTime(2026, 1, 5, 3, 0, 0, DateTimeKind.Utc);
        var converted = new DateTime(2026, 4, 10, 3, 0, 0, DateTimeKind.Utc);
        var batch = GoogleBatch(Sale("GPA.1", earliest, "13.04"),
            Sale("GPA.2..0", earliest.AddDays(10), "13.04"), // the base order would be before the first report
            Sale("GPA.3..0", converted, "13.04"), Sale("GPA.3..1", converted.AddMonths(1), "13.04"));

        Assert.That(batch.Subscriptions.Single(s => s.ExternalId == "GPA.3").TrialStart, Is.EqualTo(converted.AddDays(-7)));
        Assert.That(batch.Subscriptions.Single(s => s.ExternalId == "GPA.3").TrialEnd, Is.EqualTo(converted));
        Assert.That(batch.Subscriptions.Single(s => s.ExternalId == "GPA.2").TrialStart, Is.Null);
        Assert.That(batch.Subscriptions.Single(s => s.ExternalId == "GPA.1").TrialStart, Is.Null);
    }

    [Test]
    public void A_google_resubscribe_joins_the_customer_of_the_subscription_it_replaced()
    {
        var first = new DateTime(2026, 1, 10, 3, 0, 0, DateTimeKind.Utc);
        var again = new DateTime(2026, 4, 2, 3, 0, 0, DateTimeKind.Utc);
        var batch = GoogleBatch(Sale("GPA.1", first, "13.04"), Sale("GPA.1..0", first.AddMonths(1), "13.04"),
            Sale("GPA.2", again, "13.04"), Sale("GPA.3", again, "13.04"));
        var orders = new List<(string, string, string?)>
        {
            ("tok-1", "GPA.1..0", null),
            ("tok-2", "GPA.2", "tok-1"), // resubscribed after the first ended
            ("tok-3", "GPA.3", "tok-unknown")
        };

        GooglePending.Apply(batch, [], orders, [], null, Now);

        Assert.That(batch.Customers.Select(c => c.ExternalId), Is.EquivalentTo(new[] { "GPA.1", "GPA.3" }));
        Assert.That(batch.Customers.Single(c => c.ExternalId == "GPA.1").FirstSeen, Is.EqualTo(first));
        Assert.That(batch.Subscriptions.Single(x => x.ExternalId == "GPA.2").CustomerExternalId, Is.EqualTo("GPA.1"),
            "its own subscription, the earlier one's customer");
        Assert.That(batch.Transactions.Single(t => t.ExternalId == "GPA.2").CustomerExternalId, Is.EqualTo("GPA.1"));
    }

    [Test]
    public void Google_subscriptions_of_the_same_backend_user_are_one_customer_as_in_chartmogul()
    {
        var first = new DateTime(2026, 1, 10, 3, 0, 0, DateTimeKind.Utc);
        var again = new DateTime(2026, 4, 2, 3, 0, 0, DateTimeKind.Utc);
        var batch = GoogleBatch(Sale("GPA.1", first, "13.04"), Sale("GPA.2", again, "13.04"), Sale("GPA.3", again, "13.04"));
        // Bought again in the app after the first ended: a new token that doesn't name the old one
        var orders = new List<(string, string, string?)> { ("tok-1", "GPA.1", null), ("tok-2", "GPA.2", null), ("tok-3", "GPA.3", null) };

        GooglePending.Apply(batch, [], orders,
            [new UserLink("google", "tok-1", "42"), new UserLink("google", "tok-2", "42")], null, Now);

        Assert.That(batch.Customers.Select(c => c.ExternalId), Is.EquivalentTo(new[] { "user:42", "GPA.3" }));
        var customer = batch.Customers.Single(c => c.ExternalId == "user:42");
        Assert.That((customer.AppUserId, customer.FirstSeen), Is.EqualTo(("42", first)));
        Assert.That(batch.Subscriptions.Where(x => x.CustomerExternalId == "user:42").Select(x => x.ExternalId), Is.EquivalentTo(new[] { "GPA.1", "GPA.2" }));
        Assert.That(batch.Transactions.Where(t => t.CustomerExternalId == "user:42").Count(), Is.EqualTo(2));
    }

    [Test]
    public void ChartMogul_invoices_give_google_order_ids()
    {
        var invoice = JsonNode.Parse("""
            {"uuid":"inv_1","external_id":"GPA.1..2","customer_uuid":"cus_1",
             "line_items":[{"subscription_external_id":"GPA.1","external_id":"li_1"}]}
            """)!;
        Assert.That(ChartMogulConnector.OrderIds(invoice), Is.EquivalentTo(new[] { "GPA.1..2", "GPA.1" }));
        Assert.That(ChartMogulConnector.OrderIds(JsonNode.Parse("""{"external_id":"in_123","line_items":[]}""")!), Is.Empty);
    }

    [Test]
    public void ChartMogul_links_fill_in_users_the_notifications_dont_have_and_join_their_subscriptions()
    {
        var first = new DateTime(2025, 1, 10, 3, 0, 0, DateTimeKind.Utc);
        var again = new DateTime(2026, 4, 2, 3, 0, 0, DateTimeKind.Utc);
        var batch = GoogleBatch(Sale("GPA.1", first, "13.04"), Sale("GPA.1..0", first.AddMonths(1), "13.04"),
            Sale("GPA.2", again, "13.04"), Sale("GPA.3", again, "13.04"));
        var links = new Dictionary<string, string> { ["GPA.1..0"] = "42", ["GPA.2"] = "42", ["GPA.3"] = "99" };

        // GPA.3 is in the app backend's notifications with another user: the app backend's own record wins
        GooglePending.Apply(batch, [], [("tok-3", "GPA.3", null)], [new UserLink("google", "tok-3", "7")], null, Now, links);

        Assert.That(batch.Customers.Select(c => c.ExternalId), Is.EquivalentTo(new[] { "user:42", "user:7" }));
        Assert.That(batch.Subscriptions.Where(x => x.CustomerExternalId == "user:42").Select(x => x.ExternalId), Is.EquivalentTo(new[] { "GPA.1", "GPA.2" }));
        Assert.That(batch.Warnings, Has.Some.Contains("2 more subscriptions linked to their app user through ChartMogul; 1 where ChartMogul names a different user"));
    }
}
