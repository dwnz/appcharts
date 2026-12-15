using AppCharts.Model;
using AppCharts.Services.Connectors.Stripe;
using static AppCharts.Services.Connectors.Stripe.StripeNormalizer;

namespace AppCharts.Tests.Connectors;

[TestFixture]
public class StripeNormalizerTests
{
    // 2026-01-01T00:00:00Z and a month later
    private const long Jan1 = 1767225600;
    private const long Feb1 = 1769904000;

    private const string CustomerJson = """
        {"id":"cus_1","object":"customer","email":"a@example.com","name":"Ann","created":1767225600,
         "metadata":{"UserId":"4242"}}
        """;

    private const string SubscriptionJson = """
        {"id":"sub_1","object":"subscription","customer":"cus_1","status":"active","start_date":1767225600,
         "created":1767225600,"trial_start":null,"trial_end":null,"canceled_at":null,"cancel_at":null,
         "cancel_at_period_end":false,"ended_at":null,
         "items":{"data":[{"id":"si_1","price":{"id":"price_annual","product":"prod_pro",
           "recurring":{"interval":"year","interval_count":1}}}]}}
        """;

    // Current API: parent, pretax_credit_amounts, taxes with tax_behavior, paid via invoice payment
    private const string InvoiceJson = """
        {"id":"in_1","object":"invoice","customer":"cus_1","status":"paid","currency":"nzd","created":1767225600,
         "amount_paid":11500,"total":11500,"status_transitions":{"paid_at":1767225660},
         "parent":{"type":"subscription_details","subscription_details":{"subscription":"sub_1"}},
         "lines":{"has_more":false,"data":[
           {"id":"il_1","amount":12000,"currency":"nzd",
            "period":{"start":1767225600,"end":1798761600},
            "parent":{"type":"subscription_item_details","subscription_item_details":{"subscription":"sub_1"}},
            "pretax_credit_amounts":[{"type":"discount","amount":2000}],
            "taxes":[{"amount":1500,"tax_behavior":"exclusive"}]}]}}
        """;

    private const string InvoicePaymentJson = """
        {"id":"inpay_1","object":"invoice_payment","invoice":"in_1","status":"paid",
         "payment":{"type":"payment_intent","payment_intent":"pi_1"}}
        """;

    private const string ChargeJson = """
        {"id":"ch_1","object":"charge","customer":"cus_1","payment_intent":"pi_1","paid":true,"status":"succeeded",
         "amount":11500,"amount_refunded":0,"currency":"nzd","created":1767225660,
         "balance_transaction":{"id":"txn_1","amount":11500,"fee":363,"net":11137,"currency":"nzd","available_on":1767571200}}
        """;

    private static List<(string, string)> Base() =>
    [
        (Customer, CustomerJson), (Subscription, SubscriptionJson), (Invoice, InvoiceJson),
        (InvoicePayment, InvoicePaymentJson), (Charge, ChargeJson)
    ];

    [Test]
    public void Keeps_when_the_money_is_available_to_pay_out()
    {
        var tx = Normalize(Base()).Transactions.Single(t => t.Type == TransactionType.Payment);

        Assert.That(tx.AvailableOn, Is.EqualTo(DateTime.UnixEpoch.AddSeconds(1767571200)));
    }

    [Test]
    public void Reads_customer_and_backend_user_id()
    {
        var batch = Normalize(Base());
        var c = batch.Customers.Single();

        Assert.That(c.ExternalId, Is.EqualTo("cus_1"));
        Assert.That(c.Email, Is.EqualTo("a@example.com"));
        Assert.That(c.AppUserId, Is.EqualTo("4242"));
    }

    [Test]
    public void Reads_subscription_interval_and_product()
    {
        var s = Normalize(Base()).Subscriptions.Single();

        Assert.That(s.Interval, Is.EqualTo(BillingInterval.Year));
        Assert.That(s.Product, Is.EqualTo("prod_pro"));
        Assert.That(s.Plan, Is.EqualTo("price_annual"));
        Assert.That(s.Status, Is.EqualTo(SubscriptionStatus.Active));
    }

    [Test]
    public void Gross_is_after_discount_and_excludes_tax()
    {
        var t = Normalize(Base()).Transactions.Single();

        Assert.That(t.Type, Is.EqualTo(TransactionType.Payment));
        Assert.That(t.SubscriptionExternalId, Is.EqualTo("sub_1"));
        Assert.That(t.Gross, Is.EqualTo(10000));
        Assert.That(t.Tax, Is.EqualTo(1500));
        Assert.That(t.Currency, Is.EqualTo("NZD"));
        Assert.That(t.GroupId, Is.EqualTo("in_1"));
        Assert.That(t.PeriodStart, Is.EqualTo(DateTimeOffset.FromUnixTimeSeconds(1767225600).UtcDateTime));
    }

    [Test]
    public void Net_is_the_line_share_minus_the_whole_fee()
    {
        var t = Normalize(Base()).Transactions.Single();

        // 11500 × 10000/11500 − 363 × 11500/11500
        Assert.That(t.Net, Is.EqualTo(10000 - 363));
        Assert.That(t.NetCurrency, Is.EqualTo("NZD"));
    }

    [Test]
    public void Inclusive_tax_comes_out_of_gross()
    {
        var json = InvoiceJson.Replace("\"tax_behavior\":\"exclusive\"", "\"tax_behavior\":\"inclusive\"");
        var raw = Base();
        raw[2] = (Invoice, json);

        var t = Normalize(raw).Transactions.Single();

        Assert.That(t.Gross, Is.EqualTo(12000 - 2000 - 1500));
    }

    [Test]
    public void Reads_the_older_api_shape()
    {
        const string oldInvoice = """
            {"id":"in_old","object":"invoice","customer":"cus_1","status":"paid","currency":"usd","created":1767225600,
             "amount_paid":999,"subscription":"sub_1","charge":"ch_old",
             "lines":{"data":[{"id":"il_old","amount":999,"subscription":"sub_1",
               "period":{"start":1767225600,"end":1769904000},
               "discount_amounts":[],"tax_amounts":[{"amount":0,"inclusive":false}]}]}}
            """;
        const string oldCharge = """
            {"id":"ch_old","object":"charge","customer":"cus_1","paid":true,"status":"succeeded","amount":999,
             "currency":"usd","created":1767225600,
             "balance_transaction":{"id":"txn_old","amount":1650,"fee":80,"net":1570,"currency":"nzd"}}
            """;

        var batch = Normalize([(Customer, CustomerJson), (Subscription, SubscriptionJson), (Invoice, oldInvoice), (Charge, oldCharge)]);
        var t = batch.Transactions.Single();

        Assert.That(t.Gross, Is.EqualTo(999));
        Assert.That(t.Currency, Is.EqualTo("USD"));
        Assert.That(t.Net, Is.EqualTo(1570), "net comes from the settlement currency");
        Assert.That(t.NetCurrency, Is.EqualTo("NZD"));
    }

    [Test]
    public void Charges_without_an_invoice_are_one_off()
    {
        const string gift = """
            {"id":"ch_gift","object":"charge","customer":null,"payment_intent":"pi_gift","paid":true,
             "status":"succeeded","amount":5000,"currency":"nzd","created":1767225600,
             "balance_transaction":{"id":"txn_g","amount":5000,"fee":170,"net":4830,"currency":"nzd"}}
            """;
        var raw = Base();
        raw.Add((Charge, gift));

        var t = Normalize(raw).Transactions.Single(x => x.ExternalId == "ch_gift");

        Assert.That(t.Type, Is.EqualTo(TransactionType.OneOff));
        Assert.That(t.SubscriptionExternalId, Is.Null);
        Assert.That(t.CustomerExternalId, Is.EqualTo("guest:ch_gift"));
    }

    [Test]
    public void Full_refund_points_at_the_invoice_and_is_ex_tax()
    {
        var raw = Base();
        raw[4] = (Charge, ChargeJson.Replace("\"amount_refunded\":0", "\"amount_refunded\":11500"));
        raw.Add((Refund, """
            {"id":"re_1","object":"refund","charge":"ch_1","amount":11500,"currency":"nzd","status":"succeeded",
             "created":1769904000,"balance_transaction":{"id":"txn_r","amount":-11500,"fee":0,"net":-11500,"currency":"nzd"}}
            """));

        var r = Normalize(raw).Transactions.Single(x => x.Type == TransactionType.Refund);

        Assert.That(r.RefundOf, Is.EqualTo("in_1"));
        Assert.That(r.IsFullRefund, Is.True);
        Assert.That(r.Gross, Is.EqualTo(-10000));
        Assert.That(r.Tax, Is.EqualTo(-1500));
        Assert.That(r.SubscriptionExternalId, Is.EqualTo("sub_1"));
    }

    [Test]
    public void Partial_refund_is_not_full()
    {
        var raw = Base();
        raw[4] = (Charge, ChargeJson.Replace("\"amount_refunded\":0", "\"amount_refunded\":2300"));
        raw.Add((Refund, """
            {"id":"re_2","object":"refund","charge":"ch_1","amount":2300,"currency":"nzd","status":"succeeded","created":1769904000}
            """));

        var r = Normalize(raw).Transactions.Single(x => x.Type == TransactionType.Refund);

        Assert.That(r.IsFullRefund, Is.False);
        Assert.That(r.Gross, Is.EqualTo(-2000));
    }

    [Test]
    public void Unpaid_invoices_are_ignored()
    {
        var raw = Base();
        raw[2] = (Invoice, InvoiceJson.Replace("\"status\":\"paid\"", "\"status\":\"open\""));

        Assert.That(Normalize(raw).Transactions.Where(t => t.Type == TransactionType.Payment), Is.Empty);
    }

    [Test]
    public void Cancelled_and_ended_statuses()
    {
        var raw = Base();
        raw[1] = (Subscription, SubscriptionJson
            .Replace("\"status\":\"active\"", "\"status\":\"canceled\"")
            .Replace("\"ended_at\":null", $"\"ended_at\":{Feb1}")
            .Replace("\"canceled_at\":null", $"\"canceled_at\":{Jan1 + 86400}"));

        var s = Normalize(raw).Subscriptions.Single();

        Assert.That(s.Status, Is.EqualTo(SubscriptionStatus.Ended));
        Assert.That(s.Ended, Is.EqualTo(DateTimeOffset.FromUnixTimeSeconds(Feb1).UtcDateTime));
        Assert.That(s.CancelRequested, Is.EqualTo(DateTimeOffset.FromUnixTimeSeconds(Jan1 + 86400).UtcDateTime));
    }

    [Test]
    public void Invoices_for_deleted_subscriptions_get_an_inferred_subscription()
    {
        var raw = Base();
        raw.RemoveAt(1);

        var batch = Normalize(raw);

        Assert.That(batch.Subscriptions.Single().ExternalId, Is.EqualTo("sub_1"));
        Assert.That(batch.Subscriptions.Single().Interval, Is.EqualTo(BillingInterval.Year));
        Assert.That(batch.Warnings, Has.Some.Contains("inferred"));
    }

    [Test]
    public void Refunds_that_add_up_to_the_charge_make_the_last_one_full()
    {
        var raw = Base();
        raw[4] = (Charge, ChargeJson.Replace("\"amount_refunded\":0", "\"amount_refunded\":11500"));
        raw.Add((Refund, """
            {"id":"re_a","object":"refund","charge":"ch_1","amount":5000,"currency":"nzd","status":"succeeded","created":1769904000}
            """));
        raw.Add((Refund, """
            {"id":"re_b","object":"refund","charge":"ch_1","amount":6500,"currency":"nzd","status":"succeeded","created":1772000000}
            """));

        var refunds = Normalize(raw).Transactions.Where(x => x.Type == TransactionType.Refund)
            .ToDictionary(x => x.ExternalId);

        Assert.That(refunds["re_a"].IsFullRefund, Is.False);
        Assert.That(refunds["re_b"].IsFullRefund, Is.True);
    }

    [Test]
    public void Plan_months_come_from_the_line_price()
    {
        var t = Normalize(Base().Select(x => x.Item1 == Invoice
            ? (Invoice, InvoiceJson.Replace("\"period\":", "\"price\":{\"id\":\"price_annual\",\"recurring\":{\"interval\":\"year\",\"interval_count\":1}},\"period\":"))
            : x).ToList()).Transactions.Single();

        Assert.That(t.PlanMonths, Is.EqualTo(12m));
        Assert.That(t.IsProration, Is.False);
    }

    [Test]
    public void Plan_months_come_from_a_basil_price_reference()
    {
        // Current API: the line names its price by id only
        var json = InvoiceJson.Replace("\"period\":",
            "\"pricing\":{\"type\":\"price_details\",\"price_details\":{\"price\":\"price_quarter\"}},\"period\":")
            .Replace("\"subscription_item_details\":{\"subscription\":\"sub_1\"}",
                "\"subscription_item_details\":{\"subscription\":\"sub_1\",\"proration\":true}");
        var raw = Base();
        raw[2] = (Invoice, json);
        raw.Add((Price, """
            {"id":"price_quarter","object":"price","recurring":{"interval":"month","interval_count":3}}
            """));

        var t = Normalize(raw).Transactions.Single();

        Assert.That(t.PlanMonths, Is.EqualTo(3m));
        Assert.That(t.IsProration, Is.True);
    }
}
