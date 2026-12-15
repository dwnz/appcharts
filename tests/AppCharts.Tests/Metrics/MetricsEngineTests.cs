using AppCharts.Model;
using AppCharts.Services.Metrics;

namespace AppCharts.Tests.Metrics;

[TestFixture]
public class MetricsEngineTests
{
    private static readonly TimeZoneInfo Nz = TimeZoneInfo.FindSystemTimeZoneById("Pacific/Auckland");
    private static readonly DateOnly Today = new(2026, 6, 30);

    private static EngineOptions Options(MetricsMode mode = MetricsMode.Linked, bool refundRemoves = true) =>
        new(mode, Today, Nz, refundRemoves);

    // Noon NZT on the day, so the local date is unambiguous
    private static DateTime Day(int y, int m, int d) =>
        TimeZoneInfo.ConvertTimeToUtc(new DateTime(y, m, d, 12, 0, 0, DateTimeKind.Unspecified), Nz);

    private static EngineSubscription Sub(long id, string customer = "c1", Provider source = Provider.Stripe,
        BillingInterval interval = BillingInterval.Month, SubscriptionStatus status = SubscriptionStatus.Active,
        DateTime? ended = null, DateTime? trialStart = null, DateTime? trialEnd = null) =>
        new(id, id, customer, source, interval, 1, status, Day(2026, 1, 1), trialStart, trialEnd, ended);

    private static EngineTransaction Pay(long sub, DateTime start, DateTime end, long nzd, string id,
        long? native = null, string currency = "NZD", long? net = null) =>
        new(sub, TransactionType.Payment, start, start, end, currency, native ?? nzd, nzd, net ?? nzd, id, id, null,
            false, true);

    private static EngineTransaction Refund(long sub, DateTime on, string of, bool full = true) =>
        new(sub, TransactionType.Refund, on, null, null, "NZD", -1000, -1000, -1000, "re_" + of, null, of, full, true);

    private static IEnumerable<EngineTransaction> Monthly(long sub, int fromMonth, int toMonth, long nzd = 1000)
    {
        for (var m = fromMonth; m < toMonth; m++)
        {
            yield return Pay(sub, Day(2026, m, 1), Day(2026, m + 1, 1), nzd, $"in_{sub}_{m}");
        }
    }

    private static DayMetric On(EngineResult r, DateOnly date, Provider? source = null) =>
        r.Days.Single(d => d.Date == date && d.Source == source);

    [Test]
    public void Monthly_renewals_are_one_new_movement_and_steady_mrr()
    {
        var r = MetricsEngine.Run([Sub(1)], Monthly(1, 1, 7).ToList(), Options());

        Assert.That(r.Movements, Has.Count.EqualTo(1));
        Assert.That(r.Movements[0].Type, Is.EqualTo(MovementType.New));
        Assert.That(r.Movements[0].Date, Is.EqualTo(new DateOnly(2026, 1, 1)));
        Assert.That(r.Segments, Has.Count.EqualTo(1), "renewals at the same price merge");
        Assert.That(On(r, new DateOnly(2026, 3, 15)).MrrGross, Is.EqualTo(1000));
        Assert.That(On(r, new DateOnly(2026, 3, 15)).Customers, Is.EqualTo(1));
        Assert.That(On(r, new DateOnly(2026, 3, 15)).Subscriptions, Is.EqualTo(1));
    }

    [Test]
    public void Annual_plans_count_a_twelfth()
    {
        var r = MetricsEngine.Run([Sub(1, interval: BillingInterval.Year)],
            [Pay(1, Day(2026, 1, 1), Day(2027, 1, 1), 12000, "in_1")], Options());

        Assert.That(On(r, new DateOnly(2026, 5, 1)).MrrGross, Is.EqualTo(1000));
    }

    [Test]
    public void Weekly_plans_count_52_over_12()
    {
        var r = MetricsEngine.Run([Sub(1, interval: BillingInterval.Week)],
            [Pay(1, Day(2026, 1, 1), Day(2026, 1, 8), 1200, "in_1")], Options());

        Assert.That(On(r, new DateOnly(2026, 1, 3)).MrrGross, Is.EqualTo(5200));
    }

    [Test]
    public void Cancel_at_period_end_churns_at_period_end()
    {
        var r = MetricsEngine.Run([Sub(1, status: SubscriptionStatus.Ended, ended: Day(2026, 4, 1))],
            Monthly(1, 1, 4).ToList(), Options());

        var churn = r.Movements.Single(m => m.Type == MovementType.Churn);
        Assert.That(churn.Date, Is.EqualTo(new DateOnly(2026, 4, 1)));
        Assert.That(churn.DeltaGross, Is.EqualTo(-1000));
        Assert.That(On(r, new DateOnly(2026, 3, 31)).MrrGross, Is.EqualTo(1000));
        Assert.That(On(r, new DateOnly(2026, 4, 1)).MrrGross, Is.EqualTo(0));
    }

    [Test]
    public void Immediate_cancellation_stops_mrr_mid_period()
    {
        var r = MetricsEngine.Run([Sub(1, status: SubscriptionStatus.Ended, ended: Day(2026, 3, 10))],
            Monthly(1, 1, 4).ToList(), Options());

        Assert.That(r.Movements.Single(m => m.Type == MovementType.Churn).Date, Is.EqualTo(new DateOnly(2026, 3, 10)));
    }

    [Test]
    public void Returning_after_a_gap_is_reactivation()
    {
        var txs = Monthly(1, 1, 3).Concat(Monthly(1, 5, 7)).ToList();
        var r = MetricsEngine.Run([Sub(1)], txs, Options());

        Assert.That(r.Movements.Select(m => m.Type),
            Is.EqualTo(new[] { MovementType.New, MovementType.Churn, MovementType.Reactivation }));
    }

    [Test]
    public void Same_day_plan_switch_is_expansion_not_churn_and_new()
    {
        var monthly = Sub(1, status: SubscriptionStatus.Ended, ended: Day(2026, 3, 1));
        var annual = Sub(2, interval: BillingInterval.Year);
        var txs = Monthly(1, 1, 3).Append(Pay(2, Day(2026, 3, 1), Day(2027, 3, 1), 18000, "in_2")).ToList();

        var r = MetricsEngine.Run([monthly, annual], txs, Options());

        Assert.That(r.Movements.Select(m => m.Type), Is.EqualTo(new[] { MovementType.New, MovementType.Expansion }));
        Assert.That(r.Movements[1].DeltaGross, Is.EqualTo(500));
    }

    [Test]
    public void Mid_period_upgrade_replaces_the_rest_of_the_old_period()
    {
        var txs = new List<EngineTransaction>
        {
            Pay(1, Day(2026, 1, 1), Day(2026, 2, 1), 1000, "in_a"),
            Pay(1, Day(2026, 1, 15), Day(2026, 2, 15), 2000, "in_b")
        };
        var r = MetricsEngine.Run([Sub(1)], txs, Options());

        Assert.That(On(r, new DateOnly(2026, 1, 14)).MrrGross, Is.EqualTo(1000));
        Assert.That(On(r, new DateOnly(2026, 1, 20)).MrrGross, Is.EqualTo(2000));
        // Unpaid after 15 Feb, so it churns then
        Assert.That(r.Movements.Select(m => m.Type),
            Is.EqualTo(new[] { MovementType.New, MovementType.Expansion, MovementType.Churn }));
        Assert.That(r.Movements[2].Date, Is.EqualTo(new DateOnly(2026, 2, 15)));
    }

    [Test]
    public void Full_refund_churns_in_linked_mode_only()
    {
        var txs = Monthly(1, 1, 4).Append(Refund(1, Day(2026, 3, 5), "in_1_3")).ToList();

        var linked = MetricsEngine.Run([Sub(1)], txs, Options());
        var compat = MetricsEngine.Run([Sub(1)], txs, Options(MetricsMode.ChartMogul));
        var switchedOff = MetricsEngine.Run([Sub(1)], txs, Options(refundRemoves: false));

        Assert.That(linked.Movements.Single(m => m.Type == MovementType.Churn).Date, Is.EqualTo(new DateOnly(2026, 3, 5)));
        Assert.That(compat.Movements.Any(m => m.Type == MovementType.Churn && m.Date < new DateOnly(2026, 4, 1)), Is.False);
        Assert.That(switchedOff.Movements.Any(m => m.Type == MovementType.Churn && m.Date < new DateOnly(2026, 4, 1)), Is.False);
    }

    [Test]
    public void Partial_refund_never_churns()
    {
        var txs = Monthly(1, 1, 4).Append(Refund(1, Day(2026, 3, 5), "in_1_3", full: false)).ToList();
        var r = MetricsEngine.Run([Sub(1)], txs, Options());

        Assert.That(r.Movements.Any(m => m.Type == MovementType.Churn && m.Date < new DateOnly(2026, 4, 1)), Is.False);
    }

    [Test]
    public void Past_due_stripe_keeps_mrr_in_chartmogul_mode()
    {
        var sub = Sub(1, status: SubscriptionStatus.PastDue);
        var txs = Monthly(1, 1, 4).ToList(); // paid to 1 April, Today is 30 June

        var compat = MetricsEngine.Run([sub], txs, Options(MetricsMode.ChartMogul));
        var linked = MetricsEngine.Run([sub], txs, Options());

        Assert.That(On(compat, Today).MrrGross, Is.EqualTo(1000));
        Assert.That(On(linked, Today).MrrGross, Is.EqualTo(0));
    }

    [Test]
    public void Exchange_rate_moves_on_renewal_are_fx_not_expansion()
    {
        var txs = new List<EngineTransaction>
        {
            Pay(1, Day(2026, 1, 1), Day(2026, 2, 1), 1650, "in_a", native: 999, currency: "USD"),
            Pay(1, Day(2026, 2, 1), Day(2026, 3, 1), 1700, "in_b", native: 999, currency: "USD")
        };
        var r = MetricsEngine.Run([Sub(1)], txs, Options());

        Assert.That(r.Movements[1].Type, Is.EqualTo(MovementType.Fx));
        Assert.That(r.Movements[1].DeltaGross, Is.EqualTo(50));
    }

    [Test]
    public void Moving_from_apple_to_stripe_is_churn_and_new_unless_linked()
    {
        var apple = Sub(1, "apple:1", Provider.Apple, status: SubscriptionStatus.Ended, ended: Day(2026, 3, 1));
        var stripe = Sub(2, "stripe:2", Provider.Stripe);
        var txs = Monthly(1, 1, 3).Concat(Monthly(2, 3, 5)).ToList();

        var separate = MetricsEngine.Run([apple, stripe], txs, Options(MetricsMode.ChartMogul));
        var linked = MetricsEngine.Run([apple with { CustomerKey = "user:9" }, stripe with { CustomerKey = "user:9" }], txs,
            Options());

        Assert.That(separate.Movements.Count(m => m.Type == MovementType.New), Is.EqualTo(2));
        Assert.That(separate.Movements.Count(m => m.Type == MovementType.Churn && m.Date == new DateOnly(2026, 3, 1)), Is.EqualTo(1));
        Assert.That(linked.Movements.Count(m => m.Type == MovementType.New), Is.EqualTo(1));
        Assert.That(linked.Movements.Any(m => m.Date == new DateOnly(2026, 3, 1)), Is.False);
        Assert.That(On(linked, new DateOnly(2026, 3, 15)).Customers, Is.EqualTo(1));
        Assert.That(On(linked, new DateOnly(2026, 3, 15), Provider.Stripe).MrrGross, Is.EqualTo(1000));
        Assert.That(On(linked, new DateOnly(2026, 2, 15), Provider.Apple).MrrGross, Is.EqualTo(1000));
    }

    [Test]
    public void Trials_are_counted_but_not_mrr()
    {
        var sub = Sub(1, trialStart: Day(2026, 1, 1), trialEnd: Day(2026, 1, 15));
        var r = MetricsEngine.Run([sub], [Pay(1, Day(2026, 1, 15), Day(2026, 2, 15), 1000, "in_1")], Options());

        Assert.That(On(r, new DateOnly(2026, 1, 5)).Trialing, Is.EqualTo(1));
        Assert.That(On(r, new DateOnly(2026, 1, 5)).MrrGross, Is.EqualTo(0));
        Assert.That(On(r, new DateOnly(2026, 1, 20)).Trialing, Is.EqualTo(0));
        Assert.That(r.Movements[0].Type, Is.EqualTo(MovementType.New));
        Assert.That(r.Movements[0].Date, Is.EqualTo(new DateOnly(2026, 1, 15)), "new MRR starts at conversion, not at trial start");
    }

    [Test]
    public void Zero_price_and_unverified_payments_are_ignored()
    {
        var unverified = Pay(1, Day(2026, 1, 1), Day(2026, 2, 1), 1000, "in_a") with { Verified = false };
        var free = Pay(1, Day(2026, 2, 1), Day(2026, 3, 1), 0, "in_b");
        var r = MetricsEngine.Run([Sub(1)], [unverified, free], Options());

        Assert.That(r.Segments, Is.Empty);
        Assert.That(r.Movements, Is.Empty);
    }

    [Test]
    public void Future_churn_is_not_reported_yet()
    {
        var sub = Sub(1, status: SubscriptionStatus.Cancelled, ended: Day(2026, 8, 1));
        var r = MetricsEngine.Run([sub], [Pay(1, Day(2026, 6, 1), Day(2026, 8, 1), 1000, "in_1")], Options());

        Assert.That(r.Movements.Select(m => m.Type), Is.EqualTo(new[] { MovementType.New }));
        Assert.That(r.Days.Max(d => d.Date), Is.EqualTo(Today));
    }

    [Test]
    public void Net_mrr_follows_net_amounts()
    {
        var r = MetricsEngine.Run([Sub(1)], [Pay(1, Day(2026, 1, 1), Day(2026, 2, 1), 1000, "in_1", net: 850)], Options());

        Assert.That(On(r, new DateOnly(2026, 1, 10)).MrrNet, Is.EqualTo(850));
    }

    [Test]
    public void Switching_monthly_to_annual_keeps_past_mrr()
    {
        // The subscription now says yearly, but the earlier monthly payments were monthly
        var txs = Monthly(1, 1, 4).ToList();
        txs.Add(Pay(1, Day(2026, 4, 1), Day(2027, 4, 1), 9600, "in_year") with { PlanMonths = 12 });
        var r = MetricsEngine.Run([Sub(1, interval: BillingInterval.Year)], txs, Options());

        Assert.That(On(r, new DateOnly(2026, 2, 15)).MrrGross, Is.EqualTo(1000));
        Assert.That(On(r, new DateOnly(2026, 5, 15)).MrrGross, Is.EqualTo(800));
        Assert.That(r.Movements.Single(m => m.Date == new DateOnly(2026, 4, 1)).Type, Is.EqualTo(MovementType.Contraction));
    }

    [Test]
    public void Period_length_sets_the_months_when_the_plan_is_unknown()
    {
        var txs = Monthly(1, 1, 3).ToList();
        txs.Add(Pay(1, Day(2026, 3, 1), Day(2027, 3, 1), 12000, "in_year"));
        var r = MetricsEngine.Run([Sub(1)], txs, Options());

        Assert.That(On(r, new DateOnly(2026, 5, 1)).MrrGross, Is.EqualTo(1000));
    }

    [Test]
    public void Active_subscription_awaiting_renewal_is_not_churned()
    {
        // Paid through 29 June; today's renewal hasn't arrived yet
        var r = MetricsEngine.Run([Sub(1)],
            [Pay(1, Day(2026, 5, 29), Day(2026, 6, 29), 1000, "in_1")], Options());

        Assert.That(On(r, Today).MrrGross, Is.EqualTo(1000));
        Assert.That(r.Movements.Any(m => m.Type == MovementType.Churn), Is.False);
    }

    [Test]
    public void Proration_counts_at_the_full_period_rate()
    {
        // Upgrade on 16 March: the prorated charge for the rest of the month is about half of a 2000 plan
        var txs = Monthly(1, 1, 4).ToList();
        txs.Add(Pay(1, Day(2026, 3, 16), Day(2026, 4, 1), 1000, "in_pro") with { IsProration = true, PlanMonths = 1 });
        var r = MetricsEngine.Run([Sub(1)], txs, Options());

        Assert.That(On(r, new DateOnly(2026, 3, 20)).MrrGross, Is.InRange(1900, 2100));
    }

    [Test]
    public void Several_items_for_one_period_add_up()
    {
        var r = MetricsEngine.Run([Sub(1)],
        [
            Pay(1, Day(2026, 3, 1), Day(2026, 4, 1), 1000, "in_a"),
            Pay(1, Day(2026, 3, 1), Day(2026, 4, 1), 500, "in_b"),
        ], Options());

        Assert.That(On(r, new DateOnly(2026, 3, 15)).MrrGross, Is.EqualTo(1500));
    }

    [Test]
    public void Fee_only_change_is_fx_not_expansion()
    {
        var r = MetricsEngine.Run([Sub(1)],
        [
            Pay(1, Day(2026, 3, 1), Day(2026, 4, 1), 1000, "in_a", net: 900),
            Pay(1, Day(2026, 4, 1), Day(2026, 5, 1), 1000, "in_b", net: 850),
        ], Options());

        var apr = r.Movements.Single(m => m.Date == new DateOnly(2026, 4, 1));
        Assert.That(apr.Type, Is.EqualTo(MovementType.Fx));
    }

    [Test]
    public void Without_tax_takes_the_tax_off_gross_and_its_reporting_amount()
    {
        var t = new EngineTransaction(1, TransactionType.Payment, new DateTime(2026, 1, 1), null, null, "AUD", 1150, 1265, 900,
            "o", null, null, false, true);
        var x = MetricsRebuilder.WithoutTax(t, 150);
        Assert.That((x.Gross, x.GrossReporting, x.NetReporting), Is.EqualTo((1000L, (long?)1100, (long?)900)));

        var refund = t with { Type = TransactionType.Refund, Gross = -1150, GrossReporting = -1265 };
        Assert.That(MetricsRebuilder.WithoutTax(refund, -150).GrossReporting, Is.EqualTo(-1100));
    }

    [Test]
    public void Late_renewal_grace_is_a_setting()
    {
        // Paid through 26 June, today is 30 June: four days late
        var sub = Sub(1);
        var txs = new List<EngineTransaction> { Pay(1, Day(2026, 5, 26), Day(2026, 6, 26), 1000, "in_1") };

        Assert.That(On(MetricsEngine.Run([sub], txs, Options()), Today).MrrGross, Is.EqualTo(0), "past the default 3 days");
        Assert.That(On(MetricsEngine.Run([sub], txs, Options() with { RenewalGraceDays = 7 }), Today).MrrGross, Is.EqualTo(1000));

        var late = new List<EngineTransaction> { Pay(1, Day(2026, 5, 29), Day(2026, 6, 29), 1000, "in_1") };
        Assert.That(On(MetricsEngine.Run([sub], late, Options() with { RenewalGraceDays = 0 }), Today).MrrGross, Is.EqualTo(0),
            "no grace: churned the day its period ends");
    }

    private static EngineOptions KeepRetrying(params (long Sub, RetryRun Run)[] runs) => Options() with
    {
        KeepWhileRetrying = true,
        Retries = runs.GroupBy(r => r.Sub).ToDictionary(g => g.Key, g => (IReadOnlyList<RetryRun>)g.Select(r => r.Run).ToList())
    };

    [Test]
    public void Kept_while_retrying_a_store_subscription_churns_when_the_store_gives_up()
    {
        // Paid to 1 April; Apple retried from then and gave up on 20 April. Its data reads as ended on 1 April.
        var sub = Sub(1, source: Provider.Apple, status: SubscriptionStatus.Ended, ended: Day(2026, 4, 1));
        var txs = Monthly(1, 1, 4).ToList();

        var byDefault = MetricsEngine.Run([sub], txs, Options());
        var kept = MetricsEngine.Run([sub], txs, KeepRetrying((1, new RetryRun(Day(2026, 4, 1), Day(2026, 4, 20)))));

        Assert.That(byDefault.Movements.Single(m => m.Type == MovementType.Churn).Date, Is.EqualTo(new DateOnly(2026, 4, 1)));
        Assert.That(kept.Movements.Single(m => m.Type == MovementType.Churn).Date, Is.EqualTo(new DateOnly(2026, 4, 20)));
        Assert.That(On(kept, new DateOnly(2026, 4, 10)).MrrGross, Is.EqualTo(1000));
    }

    [Test]
    public void Kept_while_retrying_a_collected_renewal_never_churns()
    {
        // Payment failed on 1 April, collected on 12 April: the store starts the next period then
        var sub = Sub(1, source: Provider.Apple);
        var txs = Monthly(1, 1, 4).Append(Pay(1, Day(2026, 4, 12), Day(2026, 5, 12), 1000, "in_late")).ToList();

        var byDefault = MetricsEngine.Run([sub], txs, Options());
        var kept = MetricsEngine.Run([sub], txs, KeepRetrying((1, new RetryRun(Day(2026, 4, 1), Day(2026, 4, 12)))));

        Assert.That(byDefault.Movements.Select(m => m.Type), Is.EqualTo(new[] { MovementType.New, MovementType.Churn, MovementType.Reactivation, MovementType.Churn }));
        Assert.That(kept.Movements.Select(m => m.Type), Is.EqualTo(new[] { MovementType.New, MovementType.Churn }));
        Assert.That(kept.Movements[1].Date, Is.EqualTo(new DateOnly(2026, 5, 12)));
    }

    [Test]
    public void Kept_while_retrying_a_renewal_still_being_retried_counts_today()
    {
        // Paid to 20 June, failing since then and still retrying
        var sub = Sub(1, source: Provider.Google, status: SubscriptionStatus.Ended, ended: Day(2026, 6, 20));
        var txs = new List<EngineTransaction> { Pay(1, Day(2026, 5, 20), Day(2026, 6, 20), 1000, "gpa_1") };

        var kept = MetricsEngine.Run([sub], txs, KeepRetrying((1, new RetryRun(Day(2026, 6, 20), null))));
        Assert.That(On(kept, Today).MrrGross, Is.EqualTo(1000));
        Assert.That(kept.Movements.Any(m => m.Type == MovementType.Churn), Is.False);

        // A failure that isn't this period's renewal (months earlier) keeps nothing
        var unrelated = MetricsEngine.Run([sub], txs, KeepRetrying((1, new RetryRun(Day(2026, 2, 1), null))));
        Assert.That(On(unrelated, Today).MrrGross, Is.EqualTo(0));
    }

    [Test]
    public void Kept_while_retrying_stripe_past_due_keeps_mrr_in_linked_mode()
    {
        var sub = Sub(1, status: SubscriptionStatus.PastDue);
        var r = MetricsEngine.Run([sub], Monthly(1, 1, 4).ToList(), Options() with { KeepWhileRetrying = true });

        Assert.That(On(r, Today).MrrGross, Is.EqualTo(1000));
    }
}
