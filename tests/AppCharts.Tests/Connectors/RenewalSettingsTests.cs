using AppCharts.Model;
using AppCharts.Services.Connectors.Backend;
using AppCharts.Services.Ledger;

namespace AppCharts.Tests.Connectors;

[TestFixture]
public class RenewalSettingsTests
{
    private static readonly DateTime Day = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
    private static long id;

    private static RenewalSettings.Change C(string token, string type, int day) => new(token, type, Day.AddDays(day), ++id);

    [Test]
    public void Apple_turning_renewal_off_counts_until_its_turned_back_on()
    {
        var off = RenewalSettings.Off(Provider.Apple,
        [
            C("1000", "SUBSCRIBED/INITIAL_BUY", 0),
            C("1000", "DID_CHANGE_RENEWAL_STATUS/AUTO_RENEW_DISABLED", 3),
            C("2000", "DID_CHANGE_RENEWAL_STATUS/AUTO_RENEW_DISABLED", 3),
            C("2000", "DID_CHANGE_RENEWAL_STATUS/AUTO_RENEW_ENABLED", 5),
            C("3000", "DID_CHANGE_RENEWAL_STATUS/AUTO_RENEW_DISABLED", 2),
            C("3000", "SUBSCRIBED/RESUBSCRIBE", 9),
            C("4000", "DID_CHANGE_RENEWAL_STATUS/AUTO_RENEW_DISABLED", 4),
            C("4000", "PRICE_INCREASE/ACCEPTED", 6)
        ]);

        Assert.That(off.Keys, Is.EquivalentTo(new[] { "1000", "4000" }), "a notice that says nothing about renewal doesn't change it");
        Assert.That(off["1000"], Is.EqualTo(Day.AddDays(3)));
    }

    [Test]
    public void Google_cancelled_until_restarted_and_a_replaced_purchase_doesnt_count()
    {
        var off = RenewalSettings.Off(Provider.Google,
        [
            C("tok-a", "4", 0), C("tok-a", "3", 2),
            C("tok-b", "3", 2), C("tok-b", "7", 4),
            C("tok-c", "3", 1), C("tok-c", "2", 30),
            C("tok-old", "3", 5)
        ], replaced: new HashSet<string> { "tok-old" });

        Assert.That(off.Keys, Is.EquivalentTo(new[] { "tok-a" }));
    }

    [Test]
    public void A_paying_subscription_becomes_cancelled_and_a_trial_stays_a_trial()
    {
        var batch = new NormalizedBatch();
        NSubscription Sub(string ext, SubscriptionStatus status, DateTime started, DateTime? ended = null) =>
            new(ext, "c" + ext, "pro", "pro", BillingInterval.Year, 1, status, started, null, null, null, ended);
        batch.Subscriptions.AddRange(
        [
            Sub("paying", SubscriptionStatus.Active, Day.AddMonths(-3)),
            Sub("trial", SubscriptionStatus.Trialing, Day.AddDays(-2)),
            Sub("ended", SubscriptionStatus.Ended, Day.AddMonths(-3), Day.AddDays(-1)),
            Sub("later", SubscriptionStatus.Active, Day.AddDays(10)),
            Sub("untouched", SubscriptionStatus.Active, Day.AddMonths(-3))
        ]);

        var marked = RenewalSettings.Apply(batch, new Dictionary<string, DateTime>
        {
            ["paying"] = Day, ["trial"] = Day, ["ended"] = Day,
            ["later"] = Day // turned off on an earlier purchase, before this one started
        });

        Assert.That(marked, Is.EqualTo(2));
        var byId = batch.Subscriptions.ToDictionary(s => s.ExternalId);
        Assert.That((byId["paying"].Status, byId["paying"].CancelRequested), Is.EqualTo((SubscriptionStatus.Cancelled, (DateTime?)Day)));
        Assert.That((byId["trial"].Status, byId["trial"].CancelRequested), Is.EqualTo((SubscriptionStatus.Trialing, (DateTime?)Day)));
        Assert.That(byId["ended"].Status, Is.EqualTo(SubscriptionStatus.Ended));
        Assert.That((byId["later"].Status, byId["untouched"].Status), Is.EqualTo((SubscriptionStatus.Active, SubscriptionStatus.Active)));
    }

    [Test]
    public void A_payment_after_renewal_was_turned_off_means_it_was_turned_back_on()
    {
        // Apple keeps the original transaction id when someone resubscribes: a 2024 purchase set to cancel in 2025,
        // then bought again in 2026, is one subscription, and no notice turned renewal back on
        var batch = new NormalizedBatch();
        NSubscription Sub(string ext) =>
            new(ext, "c" + ext, "pro", "pro", BillingInterval.Year, 1, SubscriptionStatus.Active, Day.AddYears(-2), null, null, null, null);
        NTransaction Paid(string ext, DateTime when) =>
            new("t" + ext + when.Ticks, "c" + ext, ext, null, TransactionType.Payment, when, when, when.AddYears(1), "NZD", 9999, 0, null, null,
                false, null, false, Provenance.Report, true);
        batch.Subscriptions.AddRange([Sub("resubscribed"), Sub("still-off")]);
        batch.Transactions.AddRange(
        [
            Paid("resubscribed", Day.AddYears(-2)), Paid("resubscribed", Day.AddMonths(-2)),
            Paid("still-off", Day.AddYears(-2)), Paid("still-off", Day.AddMonths(-13))
        ]);

        var marked = RenewalSettings.Apply(batch, new Dictionary<string, DateTime>
        {
            ["resubscribed"] = Day.AddYears(-1), // turned off, then paid again two months ago
            ["still-off"] = Day.AddMonths(-2) // turned off after its last payment
        });

        Assert.That(marked, Is.EqualTo(1));
        var byId = batch.Subscriptions.ToDictionary(s => s.ExternalId);
        Assert.That((byId["resubscribed"].Status, byId["resubscribed"].CancelRequested), Is.EqualTo((SubscriptionStatus.Active, (DateTime?)null)));
        Assert.That(byId["still-off"].Status, Is.EqualTo(SubscriptionStatus.Cancelled));
    }
}
