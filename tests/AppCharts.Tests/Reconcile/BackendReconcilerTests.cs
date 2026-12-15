using AppCharts.Model;
using AppCharts.Services.Connectors.Apple;
using AppCharts.Services.Reconcile;

namespace AppCharts.Tests.Reconcile;

[TestFixture]
public class BackendReconcilerTests
{
    private static readonly DateTime Now = new(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc);

    private static ReconSubscription Sub(long id, Provider source, string token, bool paying,
        SubscriptionStatus status = SubscriptionStatus.Active, int paidThroughDays = 20, DateTime? trialEnd = null,
        bool refunded = false) =>
        new(id, id * 100, source, token, status, null, paying, Now.AddDays(paidThroughDays - 30), Now.AddDays(paidThroughDays), trialEnd, null,
            refunded);

    [Test]
    public void Matches_apple_and_stripe_by_token_and_explains_each_difference()
    {
        var csv = """
            store,token,user_id,product,created,status,expires,trialends
            apple,1000000001,1,pro,2025-01-01,active,2026-07-01,
            apple,1000000002,2,pro,2025-01-01,active,2026-07-01,
            apple,1000000003,3,pro,2025-01-01,grace_period,2026-06-20,
            apple,1000000004,4,pro,2025-01-01,active,2026-07-01,
            apple,1000000011,11,pro,2025-01-01,active,2026-06-01,
            apple,2000000012345678,12,pro,2025-01-01,active,2026-06-01,
            apple,1000000005,5,pro,2025-01-01,active,2026-07-01,
            apple,1000000006,6,pro,2025-01-01,active,2026-07-01,2026-06-20
            apple,1000000007,7,pro,2025-01-01,canceled,2026-05-01,
            apple,1000000008-ARCHIVED,8,pro,2025-01-01,active,2026-07-01,
            stripe,sub_A,10,pro,2025-01-01,active,2026-07-01,
            stripe,sub_B-ARCHIVED,11,pro,2025-01-01,active,2026-07-01,
            google,tok.1,20,pro,2025-01-01,active,2026-07-01,
            google,tok.2,20,pro,2025-01-01,revoked,2026-07-01,
            """;
        var links = AppleHistoryNormalizer.ParseUserLinks(csv);
        var subscriptions = new List<ReconSubscription>
        {
            Sub(1, Provider.Apple, "1000000001", true),
            Sub(2, Provider.Apple, "1000000002", false, SubscriptionStatus.PastDue, -3),
            Sub(3, Provider.Apple, "1000000003", false, refunded: true),
            Sub(4, Provider.Apple, "1000000004", false, SubscriptionStatus.Ended, -14),
            Sub(11, Provider.Apple, "1000000011", false, SubscriptionStatus.Ended, -14),
            // 5: the app has it, the store data doesn't
            Sub(6, Provider.Apple, "1000000006", false, SubscriptionStatus.Trialing, trialEnd: Now.AddDays(5)),
            Sub(7, Provider.Apple, "1000000007", true),
            Sub(8, Provider.Apple, "1000000008", true),
            Sub(9, Provider.Apple, "1000000009", true),
            Sub(10, Provider.Stripe, "sub_A", true),
            Sub(11, Provider.Stripe, "sub_B", true),
            Sub(20, Provider.Google, "GPA.1", true),
            Sub(21, Provider.Google, "GPA.2", true)
        };

        var r = BackendReconciler.Reconcile(links, subscriptions, Now);

        var apple = r.Summary.Single(s => s.Store == "apple");
        Assert.That(apple, Is.EqualTo(new ReconSummary("apple", 8, 8, 4, 1, 7, 3)));
        Assert.That(r.Summary.Single(s => s.Store == "stripe"), Is.EqualTo(new ReconSummary("stripe", 1, 1, 2, 1, 0, 1)));
        Assert.That(r.Summary.Single(s => s.Store == "google"), Is.EqualTo(new ReconSummary("google", 1, 1, 2, null, null, null)));

        var reasons = r.Differences.ToDictionary(d => (d.Source, d.Token), d => (d.Side, d.Reason));
        Assert.That(reasons, Is.EquivalentTo(new Dictionary<(Provider, string), (ReconSide, ReconReason)>
        {
            [(Provider.Apple, "1000000002")] = (ReconSide.BackendOnly, ReconReason.InBillingRetry),
            [(Provider.Apple, "1000000003")] = (ReconSide.BackendOnly, ReconReason.Refunded),
            [(Provider.Apple, "1000000004")] = (ReconSide.BackendOnly, ReconReason.StoreEnded),
            [(Provider.Apple, "1000000005")] = (ReconSide.BackendOnly, ReconReason.NotInStoreData),
            [(Provider.Apple, "1000000011")] = (ReconSide.BackendOnly, ReconReason.BackendMissedExpiry),
            [(Provider.Apple, "2000000012345678")] = (ReconSide.BackendOnly, ReconReason.Sandbox),
            [(Provider.Apple, "1000000006")] = (ReconSide.BackendOnly, ReconReason.OnTrial),
            [(Provider.Apple, "1000000007")] = (ReconSide.AppChartsOnly, ReconReason.BackendNotCurrent),
            [(Provider.Apple, "1000000008")] = (ReconSide.AppChartsOnly, ReconReason.BackendOnlyRetired),
            [(Provider.Apple, "1000000009")] = (ReconSide.AppChartsOnly, ReconReason.NoBackendRow),
            [(Provider.Stripe, "sub_B")] = (ReconSide.AppChartsOnly, ReconReason.BackendOnlyRetired)
        }));

        var notCurrent = r.Differences.Single(d => d.Token == "1000000007");
        Assert.That((notCurrent.AppUserId, notCurrent.BackendStatus), Is.EqualTo(("7", "canceled")));
    }

    [Test]
    public void A_purchase_that_moved_accounts_counts_once()
    {
        var links = AppleHistoryNormalizer.ParseUserLinks(
            "store,token,user_id,status\napple,1000000001-DELETED-2025-1-1,1,active\napple,1000000001,2,active\n");
        var r = BackendReconciler.Reconcile(links, [Sub(1, Provider.Apple, "1000000001", true)], Now);

        Assert.That(r.Summary.Single(s => s.Store == "apple"), Is.EqualTo(new ReconSummary("apple", 1, 1, 1, 1, 0, 0)));
        Assert.That(r.Differences, Is.Empty);
    }

    [Test]
    public void Parses_the_status_export_columns()
    {
        var n = AppleHistoryNormalizer.ParseUserLinks(
            "store,token,user_id,product,created,status,expires,trialends\nstripe,sub_1AbcDEF2ghiJKL3mnoPQR4s-ARCHIVED,9,pro,2024-01-01 10:00:00,grace_period,2026-07-01 02:03:04,\n")
            .Single();

        Assert.That(n, Is.EqualTo(new UserLink("stripe", "sub_1AbcDEF2ghiJKL3mnoPQR4s", "9", true, "grace_period",
            new DateTime(2026, 7, 1, 2, 3, 4, DateTimeKind.Utc))));
        Assert.That(n.Current, Is.False);
        Assert.That(new UserLink("apple", "1", "9", Status: "grace_period").Current, Is.True);
        Assert.That(new UserLink("apple", "1", "9", Status: "expired").Current, Is.False);
    }
}
