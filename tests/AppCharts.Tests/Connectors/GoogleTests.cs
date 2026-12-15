using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AppCharts.Model;
using AppCharts.Services.Connectors.Google;

namespace AppCharts.Tests.Connectors;

[TestFixture]
public class GoogleNormalizerTests
{
    private const string SalesHeader =
        "Order Number,Order Charged Date,Order Charged Timestamp,Financial Status,Device Model,Product Title,Product ID," +
        "Product Type,SKU ID,Currency of Sale,Item Price,Taxes Collected,Charged Amount,City of Buyer,State of Buyer," +
        "Postal Code of Buyer,Country of Buyer,Base Plan ID,Offer ID";

    private const string EarningsHeader =
        "Description,Transaction Date,Transaction Time,Tax Type,Transaction Type,Refund Type,Product Title,Product id," +
        "Product Type,Sku Id,Hardware,Buyer Country,Buyer State,Buyer Postal Code,Buyer Currency,Amount (Buyer Currency)," +
        "Currency Conversion Rate,Merchant Currency,Amount (Merchant Currency),Base Plan ID,Offer ID";

    private static long Ts(int y, int m, int d) => new DateTimeOffset(y, m, d, 3, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    private static string Sale(string order, int y, int m, int d, string price, string tax = "0.00", string status = "Charged",
        string sku = "pro", string basePlan = "monthly", string currency = "NZD", string type = "subscription") =>
        $"{order},{y:D4}-{m:D2}-{d:D2},{Ts(y, m, d)},{status},pixel,\"Example Pro (Example App)\",com.example.app," +
        $"{type},{sku},{currency},{price},{tax},{decimal.Parse(price) + decimal.Parse(tax)},,,,NZ,{basePlan},";

    private static string Earning(string order, string date, string type, string amount, string currency = "NZD",
        string productType = "subscription") =>
        $"{order},\"{date}\",1:00:00 AM PST,,{type},,Example Pro,com.example.app,{productType},pro,pixel,NZ,,,NZD,{amount},1,{currency},{amount},monthly,";

    private static string Csv(string header, params string[] rows) => header + "\n" + string.Join("\n", rows) + "\n";

    private static readonly DateTime AsOf = new(2026, 6, 30, 0, 0, 0, DateTimeKind.Utc);

    private const string Products = """
        {"subscriptions":[{"productId":"pro","basePlans":[
          {"basePlanId":"monthly","autoRenewingBasePlanType":{"billingPeriodDuration":"P1M"}},
          {"basePlanId":"annual","autoRenewingBasePlanType":{"billingPeriodDuration":"P1Y"}}]}]}
        """;

    [Test]
    public void An_order_that_has_not_renewed_takes_its_period_from_its_base_plan_or_price()
    {
        var rows = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            rows.Add(Sale($"GPA.1000-0000-0000-0000{i}", 2025, 1, 10 + i, "69.99", basePlan: "pro-a"));
            rows.Add(Sale($"GPA.1000-0000-0000-0000{i}..0", 2026, 1, 10 + i, "69.99", basePlan: "pro-a"));
        }

        rows.Add(Sale("GPA.2000-0000-0000-00001", 2026, 3, 1, "69.99", basePlan: "pro-a")); // same plan
        rows.Add(Sale("GPA.2000-0000-0000-00002", 2026, 3, 1, "69.99", basePlan: "legacy")); // same price
        rows.Add(Sale("GPA.2000-0000-0000-00003", 2026, 3, 1, "12.34", basePlan: "other")); // nothing to go on

        var batch = GoogleNormalizer.Normalize([Csv(SalesHeader, [.. rows])], [], null, AsOf);

        decimal? Months(string order) => batch.Transactions.Single(t => t.ExternalId == order).PlanMonths;
        Assert.That(Months("GPA.2000-0000-0000-00001"), Is.EqualTo(12m));
        Assert.That(Months("GPA.2000-0000-0000-00002"), Is.EqualTo(12m));
        Assert.That(Months("GPA.2000-0000-0000-00003"), Is.EqualTo(1m));
        Assert.That(batch.Warnings, Has.Some.StartsWith("Google: 2 orders took their billing period"));
        Assert.That(batch.Warnings, Has.Some.StartsWith("Google: 1 orders have no known billing period"));
    }

    [Test]
    public void A_renewal_charged_late_continues_the_period_before()
    {
        var sales = Csv(SalesHeader,
            Sale("GPA.1111-2222-3333-55555", 2026, 3, 10, "8.69"),
            Sale("GPA.1111-2222-3333-55555..0", 2026, 4, 21, "8.69"), // retried for 11 days
            Sale("GPA.1111-2222-3333-55555..1", 2026, 7, 30, "8.69"), // 69 days after: too late to be a retry
            Sale("GPA.1111-2222-3333-66666", 2026, 3, 10, "8.69"),
            Sale("GPA.1111-2222-3333-66666..0", 2026, 4, 10, "8.69")); // on time

        var batch = GoogleNormalizer.Normalize([sales], [], Products, new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc));

        var late = batch.Transactions.Where(t => t.SubscriptionExternalId == "GPA.1111-2222-3333-55555").OrderBy(t => t.Occurred).ToList();
        Assert.That(late[1].Occurred, Is.EqualTo(new DateTime(2026, 4, 21, 3, 0, 0, DateTimeKind.Utc)), "dated when it was charged");
        Assert.That(late[1].PeriodStart, Is.EqualTo(late[0].PeriodEnd), "continuous with the period before");
        Assert.That(late[1].PeriodEnd, Is.EqualTo(new DateTime(2026, 5, 21, 3, 0, 0, DateTimeKind.Utc)));
        Assert.That(late[2].PeriodStart, Is.EqualTo(new DateTime(2026, 7, 30, 3, 0, 0, DateTimeKind.Utc)), "a gap past the window stays a gap");
        Assert.That(late.All(t => t.PlanMonths == 1m), Is.True, "MRR is still one month's price");
        Assert.That(batch.Warnings.Single(w => w.Contains("renewals were charged")), Does.StartWith("Google: 1 renewals"));
    }

    [Test]
    public void Renewals_share_the_base_order_as_one_subscription()
    {
        var sales = Csv(SalesHeader,
            Sale("GPA.1111-2222-3333-44444", 2026, 4, 10, "8.69", "1.30"),
            Sale("GPA.1111-2222-3333-44444..0", 2026, 5, 10, "8.69", "1.30"),
            Sale("GPA.1111-2222-3333-44444..1", 2026, 6, 10, "8.69", "1.30"));

        var batch = GoogleNormalizer.Normalize([sales], [], Products, AsOf);

        var sub = batch.Subscriptions.Single();
        Assert.That(sub.ExternalId, Is.EqualTo("GPA.1111-2222-3333-44444"));
        Assert.That(sub.Status, Is.EqualTo(SubscriptionStatus.Active));
        Assert.That(sub.Interval, Is.EqualTo(BillingInterval.Month));
        Assert.That(batch.Customers.Single().ExternalId, Is.EqualTo("GPA.1111-2222-3333-44444"));

        var t = batch.Transactions.First();
        Assert.That(batch.Transactions, Has.Count.EqualTo(3));
        Assert.That(t.Gross, Is.EqualTo(999), "what the customer paid, tax included");
        Assert.That(t.Tax, Is.EqualTo(130));
        Assert.That(t.PlanMonths, Is.EqualTo(1m));
        Assert.That(t.Occurred, Is.EqualTo(new DateTime(2026, 4, 10, 3, 0, 0, DateTimeKind.Utc)), "the charge timestamp, not the date");
        Assert.That(t.PeriodEnd, Is.EqualTo(new DateTime(2026, 5, 10, 3, 0, 0, DateTimeKind.Utc)));
    }

    [Test]
    public void Net_comes_from_earnings_once_published_and_is_estimated_before()
    {
        var sales = Csv(SalesHeader,
            Sale("GPA.1111-2222-3333-44444", 2026, 5, 10, "10.00"),
            Sale("GPA.1111-2222-3333-44444..0", 2026, 6, 10, "10.00"));
        var earnings = Csv(EarningsHeader,
            Earning("GPA.1111-2222-3333-44444", "May 10, 2026", "Charge", "11.50"),
            Earning("GPA.1111-2222-3333-44444", "May 10, 2026", "Tax", "-1.50"),
            Earning("GPA.1111-2222-3333-44444", "May 10, 2026", "Google fee", "-1.50"));

        var batch = GoogleNormalizer.Normalize([sales], [earnings], Products, AsOf);
        var may = batch.Transactions.Single(t => t.ExternalId == "GPA.1111-2222-3333-44444");
        var june = batch.Transactions.Single(t => t.ExternalId.EndsWith("..0"));

        Assert.That(may.Net, Is.EqualTo(850));
        Assert.That(may.NetEstimated, Is.False);
        Assert.That(june.Net, Is.EqualTo(850));
        Assert.That(june.NetEstimated, Is.True);
        Assert.That(batch.Warnings, Has.Some.Contains("estimated"));
    }

    [Test]
    public void Older_earnings_reports_with_a_numeric_product_type_are_read()
    {
        var sales = Csv(SalesHeader, Sale("GPA.1", 2024, 6, 10, "10.00"), Sale("GPA.2", 2024, 6, 10, "10.00"));
        var earnings = Csv(EarningsHeader,
            Earning("GPA.1", "Jun 10, 2024", "Charge", "10.00", productType: "1"),
            Earning("GPA.1", "Jun 10, 2024", "Google fee", "-1.50", productType: "1"),
            Earning("GPA.2", "Jun 10, 2024", "Charge", "10.00", productType: "0"));

        var batch = GoogleNormalizer.Normalize([sales], [earnings], Products, AsOf);

        var subscription = batch.Transactions.Single(t => t.ExternalId == "GPA.1");
        Assert.That((subscription.Net, subscription.NetEstimated), Is.EqualTo(((long?)850, false)));
        Assert.That(batch.Transactions.Single(t => t.ExternalId == "GPA.2").NetEstimated, Is.True, "0 is an in-app product");
    }

    [Test]
    public void Earnings_in_another_payout_currency_set_the_net_currency()
    {
        var sales = Csv(SalesHeader, Sale("GPA.1", 2026, 6, 10, "4.99", currency: "USD"));
        var earnings = Csv(EarningsHeader,
            Earning("GPA.1", "Jun 10, 2026", "Charge", "8.30"),
            Earning("GPA.1", "Jun 10, 2026", "Google fee", "-1.25"));

        var t = GoogleNormalizer.Normalize([sales], [earnings], Products, AsOf).Transactions.Single();

        Assert.That(t.Currency, Is.EqualTo("USD"));
        Assert.That(t.Gross, Is.EqualTo(499));
        Assert.That(t.NetCurrency, Is.EqualTo("NZD"));
        Assert.That(t.Net, Is.EqualTo(705));
    }

    [Test]
    public void Annual_base_plans_cover_a_year()
    {
        var sales = Csv(SalesHeader, Sale("GPA.2", 2026, 1, 5, "69.99", basePlan: "annual"));

        var batch = GoogleNormalizer.Normalize([sales], [], Products, AsOf);

        Assert.That(batch.Transactions.Single().PlanMonths, Is.EqualTo(12m));
        Assert.That(batch.Subscriptions.Single().Interval, Is.EqualTo(BillingInterval.Year));
        Assert.That(batch.Subscriptions.Single().Status, Is.EqualTo(SubscriptionStatus.Active));
    }

    [Test]
    public void Without_base_plans_the_period_comes_from_renewal_gaps()
    {
        var sales = Csv(SalesHeader,
            Sale("GPA.3", 2025, 3, 1, "69.99", sku: "legacy_sku", basePlan: ""),
            Sale("GPA.3..0", 2026, 3, 1, "69.99", sku: "legacy_sku", basePlan: ""));

        var batch = GoogleNormalizer.Normalize([sales], [], null, AsOf);

        Assert.That(batch.Transactions.Select(t => t.PlanMonths), Has.All.EqualTo(12m));
        Assert.That(batch.Warnings, Has.None.Contains("no known billing period"));
    }

    [Test]
    public void A_lone_order_with_no_clue_counts_as_monthly_with_a_warning()
    {
        var sales = Csv(SalesHeader, Sale("GPA.4", 2026, 6, 20, "9.99", sku: "xyz", basePlan: ""));

        var batch = GoogleNormalizer.Normalize([sales], [], null, AsOf);

        Assert.That(batch.Transactions.Single().PlanMonths, Is.EqualTo(1m));
        Assert.That(batch.Warnings, Has.Some.Contains("no known billing period"));
    }

    [Test]
    public void A_subscription_that_stops_renewing_ends()
    {
        var sales = Csv(SalesHeader,
            Sale("GPA.5", 2026, 3, 10, "9.99"),
            Sale("GPA.5..0", 2026, 4, 10, "9.99"));

        var sub = GoogleNormalizer.Normalize([sales], [], Products, AsOf).Subscriptions.Single();

        Assert.That(sub.Status, Is.EqualTo(SubscriptionStatus.Ended));
        Assert.That(sub.Ended, Is.EqualTo(new DateTime(2026, 5, 10, 3, 0, 0, DateTimeKind.Utc)));
    }

    [Test]
    public void Refunds_are_dated_by_earnings_and_full_ones_flagged()
    {
        var sales = Csv(SalesHeader,
            Sale("GPA.6", 2026, 6, 1, "9.99", "1.50"),
            Sale("GPA.6", 2026, 6, 1, "9.99", "1.50", status: "Refund"));
        var earnings = Csv(EarningsHeader,
            Earning("GPA.6", "Jun 1, 2026", "Charge", "11.49"),
            Earning("GPA.6", "Jun 1, 2026", "Google fee", "-1.50"),
            Earning("GPA.6", "Jun 4, 2026", "Charge refund", "-11.49"),
            Earning("GPA.6", "Jun 4, 2026", "Google fee refund", "1.50"));

        var batch = GoogleNormalizer.Normalize([sales], [earnings], Products, AsOf);
        var payment = batch.Transactions.Single(t => t.Type == TransactionType.Payment);
        var refund = batch.Transactions.Single(t => t.Type == TransactionType.Refund);

        Assert.That(payment.Net, Is.EqualTo(999), "net excludes refund lines");
        Assert.That(refund.RefundOf, Is.EqualTo("GPA.6"));
        Assert.That(refund.IsFullRefund, Is.True);
        Assert.That(refund.Gross, Is.EqualTo(-1149), "tax included");
        Assert.That(refund.Net, Is.EqualTo(-999));
        Assert.That(refund.Occurred, Is.EqualTo(new DateTime(2026, 6, 4, 0, 0, 0, DateTimeKind.Utc)));
    }

    [Test]
    public void Partial_refunds_are_not_full()
    {
        var sales = Csv(SalesHeader,
            Sale("GPA.7", 2026, 6, 1, "9.99"),
            Sale("GPA.7", 2026, 6, 1, "4.00", status: "Partial refund"));

        var refund = GoogleNormalizer.Normalize([sales], [], Products, AsOf).Transactions.Single(t => t.Type == TransactionType.Refund);

        Assert.That(refund.IsFullRefund, Is.False);
        Assert.That(refund.Gross, Is.EqualTo(-400));
    }

    [Test]
    public void One_time_products_are_left_out()
    {
        var sales = Csv(SalesHeader, Sale("GPA.8", 2026, 6, 1, "4.99", type: "inapp"));

        Assert.That(GoogleNormalizer.Normalize([sales], [], Products, AsOf).Transactions, Is.Empty);
    }

    [Test]
    public void An_order_in_two_monthly_files_counts_once()
    {
        var row = Sale("GPA.9", 2026, 5, 31, "9.99");

        var batch = GoogleNormalizer.Normalize([Csv(SalesHeader, row), Csv(SalesHeader, row)], [], Products, AsOf);

        Assert.That(batch.Transactions, Has.Count.EqualTo(1));
    }

    [Test]
    public void Unexpected_columns_are_reported_with_the_header()
    {
        var batch = GoogleNormalizer.Normalize(["Foo,Bar\n1,2\n"], [], null, AsOf);

        Assert.That(batch.Warnings.Single(), Does.Contain("Foo | Bar"));
    }

    [Test]
    public void Reads_the_package_name()
    {
        Assert.That(GoogleNormalizer.PackageName([Csv(SalesHeader, Sale("GPA.1", 2026, 6, 1, "1.00"))]), Is.EqualTo("com.example.app"));
    }

    [TestCase("P1M", 1, 0)]
    [TestCase("P1Y", 12, 0)]
    [TestCase("P3M", 3, 0)]
    [TestCase("P1W", 0, 7)]
    [TestCase("P4W", 0, 28)]
    public void Parses_billing_periods(string iso, int months, int days)
    {
        Assert.That(GoogleNormalizer.ParseIso(iso), Is.EqualTo(new GoogleNormalizer.Period(months, days)));
    }

    [Test]
    public void Bad_billing_periods_are_null()
    {
        Assert.That(GoogleNormalizer.ParseIso("monthly"), Is.Null);
        Assert.That(GoogleNormalizer.ParseIso(null), Is.Null);
    }
}

[TestFixture]
public class GoogleCredentialsTests
{
    private static string ServiceAccount()
    {
        using var rsa = RSA.Create(2048);
        return JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["type"] = "service_account",
            ["project_id"] = "test",
            ["private_key_id"] = "abc",
            ["private_key"] = rsa.ExportPkcs8PrivateKeyPem(),
            ["client_email"] = "reports@test.iam.gserviceaccount.com",
            ["client_id"] = "1",
            ["token_uri"] = "https://oauth2.googleapis.com/token"
        });
    }

    [Test]
    public void Bucket_is_read_from_the_console_uri()
    {
        Assert.That(GoogleCredentials.NormalizeBucket("gs://pubsite_prod_rev_0123/sales/"), Is.EqualTo("pubsite_prod_rev_0123"));
        Assert.That(GoogleCredentials.NormalizeBucket(" pubsite_prod_rev_0123 "), Is.EqualTo("pubsite_prod_rev_0123"));
    }

    [Test]
    public void Credentials_are_checked_before_calling_google()
    {
        var sa = ServiceAccount();
        Assert.That(new GoogleCredentials(sa, "gs://pubsite_prod_rev_0123/").Validate(), Is.Null);
        Assert.That(new GoogleCredentials(sa, "gs://pubsite_prod_rev_0123/").ClientEmail(), Is.EqualTo("reports@test.iam.gserviceaccount.com"));
        Assert.That(new GoogleCredentials("{not json", "pubsite_prod_rev_0123").Validate(), Does.Contain("JSON"));
        Assert.That(new GoogleCredentials("""{"type":"authorized_user"}""", "pubsite_prod_rev_0123").Validate(), Does.Contain("service account"));
        Assert.That(new GoogleCredentials(sa, "my-bucket").Validate(), Does.Contain("bucket"));
    }

    [Test]
    public void Reads_csvs_from_zips_and_utf16()
    {
        var zipped = new MemoryStream();
        using (var zip = new ZipArchive(zipped, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var w = new StreamWriter(zip.CreateEntry("salesreport_202606.csv").Open(), Encoding.UTF8);
            w.Write("Order Number\nGPA.1\n");
        }

        Assert.That(GooglePlayClient.ReadCsvs(zipped.ToArray()).Single(), Is.EqualTo("Order Number\nGPA.1\n"));
        var utf16 = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("A,B\n")).ToArray();
        Assert.That(GooglePlayClient.ReadCsvs(utf16).Single(), Is.EqualTo("A,B\n"));
    }

[TestFixture]
public class GoogleUploadTests
{
    [TestCase("salesreport_202601.zip", "sales_report", "sales/salesreport_202601.zip")]
    [TestCase("salesreport_202601.csv", "sales_report", "sales/salesreport_202601.zip")]
    [TestCase("salesreport_202601 (1).zip", "sales_report", "sales/salesreport_202601.zip")]
    [TestCase("earnings_202601_1234567890123456789-1.zip", "earnings_report", "earnings/earnings_202601_1234567890123456789-1.zip")]
    [TestCase("C:\\Downloads\\earnings_202512_99-2.csv", "earnings_report", "earnings/earnings_202512_99-2.zip")]
    public void Uploads_map_to_the_bucket_object(string file, string type, string objectName)
    {
        Assert.That(GoogleConnector.UploadTarget(file), Is.EqualTo((type, objectName)));
    }

    [TestCase("notes.txt")]
    [TestCase("salesreport.zip")]
    [TestCase("installs_202601.zip")]
    public void Other_files_are_refused(string file)
    {
        Assert.That(GoogleConnector.UploadTarget(file), Is.Null);
    }
}
}
