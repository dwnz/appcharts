using AppCharts.Model;
using AppCharts.Services.Connectors.Backend;

namespace AppCharts.Tests.Connectors;

[TestFixture]
public class PaymentRetriesTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc);
    private static long id;

    private static RenewalSettings.Change C(string token, string type, int daysAgo) => new(token, type, Now.AddDays(-daysAgo), ++id);

    [Test]
    public void Apple_failed_renewal_is_retried_until_it_renews_expires_or_the_window_passes()
    {
        var retrying = PaymentRetries.Retrying(Provider.Apple,
        [
            C("failing", "DID_RENEW", 40), C("failing", "DID_FAIL_TO_RENEW/GRACE_PERIOD", 10), C("failing", "DID_FAIL_TO_RENEW", 4),
            C("failing", "GRACE_PERIOD_EXPIRED", 3), // still retrying after the grace period: says nothing
            C("recovered", "DID_FAIL_TO_RENEW", 10), C("recovered", "DID_RENEW/BILLING_RECOVERY", 2),
            C("gave-up", "DID_FAIL_TO_RENEW", 50), C("gave-up", "EXPIRED/BILLING_RETRY", 1),
            C("too-old", "DID_FAIL_TO_RENEW", 70),
            C("resubscribed", "DID_FAIL_TO_RENEW", 20), C("resubscribed", "SUBSCRIBED/RESUBSCRIBE", 5)
        ], Now);

        Assert.That(retrying.Keys, Is.EquivalentTo(new[] { "failing" }));
        Assert.That(retrying["failing"], Is.EqualTo(Now.AddDays(-10)), "from the first failure of this run");
    }

    [Test]
    public void Google_grace_period_and_account_hold_until_recovered_or_ended()
    {
        var retrying = PaymentRetries.Retrying(Provider.Google,
        [
            C("grace", "2", 35), C("grace", "6", 3),
            C("hold", "6", 20), C("hold", "5", 13),
            C("recovered", "5", 10), C("recovered", "1", 1),
            C("expired", "5", 30), C("expired", "13", 1),
            C("old-token", "6", 2)
        ], Now, replaced: new HashSet<string> { "old-token" });

        Assert.That(retrying.Keys, Is.EquivalentTo(new[] { "grace", "hold" }));
        Assert.That(retrying["hold"], Is.EqualTo(Now.AddDays(-20)));
    }

    [Test]
    public void Runs_cover_every_retry_until_collected_ended_or_the_window_passes()
    {
        var runs = PaymentRetries.Runs(Provider.Apple,
        [
            C("a", "DID_RENEW", 200),
            C("a", "DID_FAIL_TO_RENEW", 150), C("a", "DID_FAIL_TO_RENEW/GRACE_PERIOD", 148), C("a", "DID_RENEW/BILLING_RECOVERY", 140),
            C("a", "DID_FAIL_TO_RENEW", 100), // never settled: the store gave up after 60 days
            C("a", "DID_FAIL_TO_RENEW", 5), C("a", "GRACE_PERIOD_EXPIRED", 2), // still retrying
            C("b", "DID_RENEW", 30)
        ], Now);

        Assert.That(runs.Keys, Is.EquivalentTo(new[] { "a" }));
        Assert.That(runs["a"], Is.EqualTo(new[]
        {
            new PaymentRetries.Run(Now.AddDays(-150), Now.AddDays(-140)),
            new PaymentRetries.Run(Now.AddDays(-100), Now.AddDays(-40)),
            new PaymentRetries.Run(Now.AddDays(-5), null)
        }));
    }

    [Test]
    public void Runs_drop_an_open_retry_on_a_replaced_google_token()
    {
        var runs = PaymentRetries.Runs(Provider.Google, [C("old", "6", 10), C("new", "6", 3), C("new", "1", 1)], Now,
            replaced: new HashSet<string> { "old" });

        Assert.That(runs.Keys, Is.EquivalentTo(new[] { "new" }));
        Assert.That(runs["new"].Single().Settled, Is.EqualTo(Now.AddDays(-1)));
    }
}
