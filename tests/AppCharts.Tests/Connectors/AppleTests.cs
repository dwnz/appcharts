using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using AppCharts.Model;
using AppCharts.Services.Connectors.Apple;
using AppCharts.Services.Ledger;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AppCharts.Tests.Connectors;

[TestFixture]
public class AppleNormalizerTests
{
    // Subscriber report version 1_3 columns, in Apple's order
    private const string Header =
        "Event Date\tApp Name\tApp Apple ID\tSubscription Name\tSubscription Apple ID\tSubscription Group ID\t" +
        "Standard Subscription Duration\tSubscription Offer Name\tPromotional Offer ID\tSubscription Offer Type\t" +
        "Subscription Offer Duration\tMarketing Opt-In Duration\tCustomer Price\tCustomer Currency\tDeveloper Proceeds\t" +
        "Proceeds Currency\tPreserved Pricing\tProceeds Reason\tClient\tDevice\tCountry\tSubscriber ID\t" +
        "Subscriber ID Reset\tRefund\tPurchase Date\tUnits";

    private static string Row(string date, string subscriber, string price, string proceeds, string duration = "1 Month",
        string plan = "111", string name = "Example Pro", string currency = "NZD", string offerType = "",
        string offerDuration = "", string refund = "", string purchaseDate = "", string units = "1") =>
        string.Join('\t', date, "Example App", "999", name, plan, "2000", duration, "", "", offerType, offerDuration,
            "", price, currency, proceeds, currency, "", "", "", "iPhone", "NZ", subscriber, "", refund, purchaseDate, units);

    private static (DateOnly, string) Report(string date, params string[] rows) =>
        (DateOnly.Parse(date), Header + "\n" + string.Join("\n", rows) + "\n");

    private static readonly DateOnly Latest = new(2026, 6, 30);

    [Test]
    public void Monthly_renewals_make_one_active_subscription()
    {
        var batch = AppleNormalizer.Normalize(
        [
            Report("2026-04-10", Row("2026-04-10", "5001", "9.99", "6.99")),
            Report("2026-05-10", Row("2026-05-10", "5001", "9.99", "6.99")),
            Report("2026-06-10", Row("2026-06-10", "5001", "9.99", "6.99")),
        ], Latest);

        Assert.That(batch.Customers.Single().ExternalId, Is.EqualTo("5001"));
        var sub = batch.Subscriptions.Single();
        Assert.That(sub.ExternalId, Is.EqualTo("5001:2000"));
        Assert.That(sub.Status, Is.EqualTo(SubscriptionStatus.Active));
        Assert.That(sub.Interval, Is.EqualTo(BillingInterval.Month));
        Assert.That(sub.Product, Is.EqualTo("Example Pro"));

        var tx = batch.Transactions.Where(t => t.Type == TransactionType.Payment).ToList();
        Assert.That(tx, Has.Count.EqualTo(3));
        Assert.That(tx[0].Gross, Is.EqualTo(999));
        Assert.That(tx[0].Net, Is.EqualTo(699));
        Assert.That(tx[0].Currency, Is.EqualTo("NZD"));
        Assert.That(tx[0].PlanMonths, Is.EqualTo(1m));
        Assert.That(tx[0].PeriodEnd!.Value - tx[0].PeriodStart!.Value, Is.EqualTo(TimeSpan.FromDays(30)));
    }

    [Test]
    public void Events_start_at_the_start_of_the_pacific_day()
    {
        var batch = AppleNormalizer.Normalize([Report("2026-06-10", Row("2026-06-10", "5001", "9.99", "6.99"))], Latest);

        // PDT is UTC−7
        Assert.That(batch.Transactions.Single().Occurred, Is.EqualTo(new DateTime(2026, 6, 10, 7, 0, 0, DateTimeKind.Utc)));
    }

    [Test]
    public void A_subscription_that_stops_renewing_ends_when_its_last_period_ends()
    {
        var batch = AppleNormalizer.Normalize(
        [
            Report("2026-03-10", Row("2026-03-10", "5001", "9.99", "6.99")),
            Report("2026-04-10", Row("2026-04-10", "5001", "9.99", "6.99")),
        ], Latest);

        var sub = batch.Subscriptions.Single();
        Assert.That(sub.Status, Is.EqualTo(SubscriptionStatus.Ended));
        Assert.That(sub.Ended, Is.EqualTo(AppleNormalizer.StartOfPacificDay(new DateOnly(2026, 5, 10))));
    }

    [Test]
    public void Annual_plans_cover_a_year()
    {
        var batch = AppleNormalizer.Normalize(
            [Report("2026-01-05", Row("2026-01-05", "5002", "79.99", "55.99", duration: "1 Year"))], Latest);

        var t = batch.Transactions.Single();
        Assert.That(t.PlanMonths, Is.EqualTo(12m));
        Assert.That(t.PeriodEnd, Is.EqualTo(AppleNormalizer.StartOfPacificDay(new DateOnly(2027, 1, 5))));
        Assert.That(batch.Subscriptions.Single().Status, Is.EqualTo(SubscriptionStatus.Active));
        Assert.That(batch.Subscriptions.Single().Interval, Is.EqualTo(BillingInterval.Year));
    }

    [Test]
    public void Free_trials_are_not_payments()
    {
        var batch = AppleNormalizer.Normalize(
        [
            Report("2026-06-20", Row("2026-06-20", "5003", "0", "0", offerType: "Free Trial", offerDuration: "2 Weeks")),
        ], Latest);

        Assert.That(batch.Transactions, Is.Empty);
        var sub = batch.Subscriptions.Single();
        Assert.That(sub.Status, Is.EqualTo(SubscriptionStatus.Trialing));
        Assert.That(sub.TrialEnd, Is.EqualTo(AppleNormalizer.StartOfPacificDay(new DateOnly(2026, 7, 4))));
    }

    [Test]
    public void Pay_up_front_offers_cover_the_offer_duration()
    {
        var batch = AppleNormalizer.Normalize(
        [
            Report("2026-06-01", Row("2026-06-01", "5004", "14.99", "10.49", offerType: "Pay Up Front", offerDuration: "3 Months")),
        ], Latest);

        var t = batch.Transactions.Single();
        Assert.That(t.PlanMonths, Is.EqualTo(3m));
        Assert.That(t.PeriodEnd, Is.EqualTo(AppleNormalizer.StartOfPacificDay(new DateOnly(2026, 9, 1))));
    }

    [Test]
    public void Refunds_link_to_the_purchase_and_full_ones_are_flagged()
    {
        var batch = AppleNormalizer.Normalize(
        [
            Report("2026-05-10", Row("2026-05-10", "5001", "9.99", "6.99")),
            Report("2026-06-10", Row("2026-06-10", "5001", "9.99", "6.99")),
            Report("2026-06-12", Row("2026-06-12", "5001", "-9.99", "-6.99", refund: "Yes", purchaseDate: "2026-06-10", units: "-1")),
        ], Latest);

        var refund = batch.Transactions.Single(t => t.Type == TransactionType.Refund);
        var june = batch.Transactions.Single(t => t.Type == TransactionType.Payment && t.Occurred.Month == 6);
        Assert.That(refund.RefundOf, Is.EqualTo(june.GroupId));
        Assert.That(refund.IsFullRefund, Is.True);
        Assert.That(refund.Gross, Is.EqualTo(-999));
        Assert.That(refund.Net, Is.EqualTo(-699));
    }

    [Test]
    public void Partial_refunds_are_not_full()
    {
        var batch = AppleNormalizer.Normalize(
        [
            Report("2026-06-10", Row("2026-06-10", "5001", "9.99", "6.99")),
            Report("2026-06-12", Row("2026-06-12", "5001", "-1.67", "-1.17", refund: "Yes", purchaseDate: "2026-06-10", units: "0")),
        ], Latest);

        var refund = batch.Transactions.Single(t => t.Type == TransactionType.Refund);
        Assert.That(refund.IsFullRefund, Is.False);
        Assert.That(refund.Gross, Is.EqualTo(-167));
    }

    [Test]
    public void Refunds_without_a_subscriber_id_are_skipped_with_a_warning()
    {
        var batch = AppleNormalizer.Normalize(
            [Report("2026-06-12", Row("2026-06-12", "", "-9.99", "-6.99", refund: "Yes", purchaseDate: "2025-01-10"))], Latest);

        Assert.That(batch.Transactions, Is.Empty);
        Assert.That(batch.Warnings.Single(), Does.Contain("no Subscriber ID"));
    }

    [Test]
    public void Upgrades_stay_in_one_subscription()
    {
        var batch = AppleNormalizer.Normalize(
        [
            Report("2026-06-01", Row("2026-06-01", "5001", "9.99", "6.99")),
            Report("2026-06-15", Row("2026-06-15", "5001", "79.99", "55.99", duration: "1 Year", plan: "222", name: "Example Pro Annual")),
        ], Latest);

        var sub = batch.Subscriptions.Single();
        Assert.That(sub.Plan, Is.EqualTo("222"));
        Assert.That(sub.Interval, Is.EqualTo(BillingInterval.Year));
        Assert.That(batch.Transactions.Count(t => t.SubscriptionExternalId == sub.ExternalId), Is.EqualTo(2));
    }

    [Test]
    public void Ids_are_stable_across_rebuilds_and_columns_are_found_by_name()
    {
        // Columns in another order (a newer report version) still parse
        var cols = Header.Split('\t').Reverse().ToArray();
        var values = Row("2026-06-10", "5001", "9.99", "6.99").Split('\t').Reverse().ToArray();
        var reordered = (new DateOnly(2026, 6, 10), string.Join('\t', cols) + "\n" + string.Join('\t', values));

        var a = AppleNormalizer.Normalize([reordered], Latest).Transactions.Single();
        var b = AppleNormalizer.Normalize([reordered], Latest).Transactions.Single();
        Assert.That(a.ExternalId, Is.EqualTo(b.ExternalId));
        Assert.That(a.Gross, Is.EqualTo(999));
    }

    [Test]
    public void A_report_missing_columns_is_skipped_with_a_warning()
    {
        var batch = AppleNormalizer.Normalize([(new DateOnly(2026, 6, 10), "Event Date\tUnits\n2026-06-10\t1\n")], Latest);

        Assert.That(batch.Transactions, Is.Empty);
        Assert.That(batch.Warnings.Single(), Does.Contain("missing columns"));
    }

    [Test]
    public void Weeks_and_seven_days_are_weekly()
    {
        Assert.That(AppleNormalizer.Months("7 Days"), Is.EqualTo(12m / 52m));
        Assert.That(AppleNormalizer.Months("1 Week"), Is.EqualTo(12m / 52m));
        Assert.That(AppleNormalizer.Months("6 Months"), Is.EqualTo(6m));
    }
}

[TestFixture]
public class AppleReportsClientTests
{
    private ECDsa Key = null!;
    private string Pem => Key.ExportPkcs8PrivateKeyPem();

    [OneTimeSetUp]
    public void CreateKey() => Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    [OneTimeTearDown]
    public void DisposeKey() => Key.Dispose();

    private class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    private AppleReportsClient Client(FakeHandler handler) =>
        new(new HttpClient(handler), new AppleCredentials("issuer-1", "KEY123", Pem, "85912345"), TimeProvider.System);

    [Test]
    public async Task Token_is_an_es256_jwt_apple_accepts()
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
        Assert.That(jwt.Alg, Is.EqualTo("ES256"));
        Assert.That(jwt.Kid, Is.EqualTo("KEY123"));
        Assert.That(jwt.Typ, Is.EqualTo("JWT"));
        Assert.That(jwt.ValidTo - jwt.IssuedAt, Is.LessThanOrEqualTo(TimeSpan.FromMinutes(20)));
    }

    [Test]
    public async Task Downloads_and_unzips_a_report()
    {
        var gz = new MemoryStream();
        await using (var z = new GZipStream(gz, CompressionLevel.Fastest, leaveOpen: true))
        {
            await z.WriteAsync(Encoding.UTF8.GetBytes("Event Date\tUnits\n"));
        }

        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(gz.ToArray()) });
        var (result, text) = await Client(handler).SubscriberReportAsync(new DateOnly(2026, 6, 10), CancellationToken.None);

        Assert.That(result, Is.EqualTo(ReportResult.Found));
        Assert.That(text, Is.EqualTo("Event Date\tUnits\n"));
        var url = Uri.UnescapeDataString(handler.Requests.Single().RequestUri!.ToString());
        Assert.That(url, Does.Contain("filter[reportType]=SUBSCRIBER"));
        Assert.That(url, Does.Contain("filter[reportSubType]=DETAILED"));
        Assert.That(url, Does.Contain("filter[frequency]=DAILY"));
        Assert.That(url, Does.Contain("filter[reportDate]=2026-06-10"));
        Assert.That(url, Does.Contain("filter[vendorNumber]=85912345"));
        Assert.That(url, Does.Contain("filter[version]=1_3"));
        Assert.That(handler.Requests.Single().Headers.Authorization!.Scheme, Is.EqualTo("Bearer"));
    }

    [Test]
    public async Task Not_found_means_no_report_that_day()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("""{"errors":[{"status":"404","code":"NOT_FOUND","title":"The specified resource does not exist","detail":"There were no sales for the date specified."}]}""")
        });

        var (result, text) = await Client(handler).SubscriberReportAsync(new DateOnly(2026, 6, 10), CancellationToken.None);

        Assert.That(result, Is.EqualTo(ReportResult.None));
        Assert.That(text, Is.Null);
    }

    [Test]
    public async Task Gone_means_older_than_apple_keeps()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.Gone)
        {
            Content = new StringContent("""{"errors":[{"status":"410","code":"GONE","title":"The requested resource is no longer available","detail":"Report is no longer available. Daily reports are available for 365 days, weekly reports for 52 weeks, monthly reports for 12 months, and yearly reports indefinitely."}]}""")
        });

        var (result, _) = await Client(handler).SubscriberReportAsync(new DateOnly(2025, 1, 1), CancellationToken.None);

        Assert.That(result, Is.EqualTo(ReportResult.Expired));
    }

    [Test]
    public void Unauthorised_throws_with_apples_message()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("""{"errors":[{"status":"401","code":"NOT_AUTHORIZED","title":"Authentication credentials are missing or invalid.","detail":"Provide a properly configured and signed bearer token."}]}""")
        });

        var e = Assert.ThrowsAsync<AppleApiException>(() => Client(handler).SubscriberReportAsync(new DateOnly(2026, 6, 10), CancellationToken.None));
        Assert.That(e!.Status, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(e.Message, Does.Contain("Authentication credentials are missing or invalid"));
    }

    [Test]
    public void Credentials_are_checked_before_calling_apple()
    {
        Assert.That(new AppleCredentials("i", "k", Pem, "85912345").Validate(), Is.Null);
        Assert.That(new AppleCredentials("i", "k", "not a key", "85912345").Validate(), Does.Contain(".p8"));
        Assert.That(new AppleCredentials("i", "k", Pem, "VENDOR").Validate(), Does.Contain("vendor number"));
        // Pasted without the BEGIN/END lines
        var body = string.Concat(Pem.Split('\n').Where(l => !l.StartsWith("-----")));
        Assert.That(new AppleCredentials("i", "k", body, "85912345").Validate(), Is.Null);
    }
}
