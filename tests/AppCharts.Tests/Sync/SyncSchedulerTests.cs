using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Web.Jobs;

namespace AppCharts.Tests.Sync;

[TestFixture]
public class SyncSchedulerTests
{
    private static readonly DateOnly Today = new(2026, 12, 15);

    private static Connection C(Provider provider = Provider.Stripe, ConnectionStatus status = ConnectionStatus.Ready, bool backfilled = true) =>
        new() { Provider = provider, Status = status, BackfillCompleted = backfilled ? DateTime.UtcNow.AddDays(-10) : null };

    private static SyncKind? Due(bool autoSync, Connection c, DateOnly? lastRun = null, int hour = 9, bool resume = false) =>
        SyncScheduler.Due(autoSync, c, lastRun, Today, hour, dailyHour: 7, resume);

    [Test]
    public void Syncing_on_its_own_runs_the_daily_sync_and_reads_the_feed()
    {
        Assert.That(Due(true, C()), Is.EqualTo(SyncKind.Daily));
        Assert.That(Due(true, C(), lastRun: Today), Is.Null, "once a day");
        Assert.That(Due(true, C(), hour: 6), Is.Null, "not before the daily hour");
        Assert.That(Due(true, C(Provider.Backend)), Is.EqualTo(SyncKind.Feed));
        Assert.That(Due(true, C(status: ConnectionStatus.Error, backfilled: false)), Is.EqualTo(SyncKind.Backfill), "a failed first import is retried daily");
    }

    [Test]
    public void Manual_sync_only_runs_nothing_but_first_imports()
    {
        Assert.That(Due(false, C()), Is.Null);
        Assert.That(Due(false, C(Provider.Backend)), Is.Null, "the feed isn't read either");
        Assert.That(Due(false, C(status: ConnectionStatus.Error, backfilled: false)), Is.Null, "a failed first import waits for a click");
        Assert.That(Due(false, C(status: ConnectionStatus.New, backfilled: false)), Is.EqualTo(SyncKind.Backfill), "a new connection still imports its history");
        Assert.That(Due(false, C(status: ConnectionStatus.Backfilling, backfilled: false), resume: true), Is.EqualTo(SyncKind.Backfill),
            "an import cut off by a restart picks up again");
    }
}
