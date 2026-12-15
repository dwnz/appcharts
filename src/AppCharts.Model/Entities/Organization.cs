using AppCharts.Model;

namespace AppCharts.Model.Entities;

public class Organization
{
    public long Id { get; set; }
    public string Name { get; set; } = null!;
    public DateTime Created { get; set; }

    /// <summary>ISO 4217 code all money is reported in</summary>
    public string ReportingCurrency { get; set; } = "USD";

    /// <summary>IANA time zone used to bucket days</summary>
    public string TimeZone { get; set; } = "UTC";

    /// <summary>A link to a user's page in your app's admin, with <c>{id}</c> where the user id goes. Optional.</summary>
    public string? UserUrl { get; set; }

    // How numbers are counted. Each default is how appcharts has always counted.

    /// <summary>When a renewal the store is still trying to charge counts as churn</summary>
    public PaymentRetryChurn PaymentRetryChurn { get; set; } = PaymentRetryChurn.PeriodEnd;

    /// <summary>Count payments the app backend saw before the store's own data has them</summary>
    public bool CountPendingSales { get; set; } = true;

    /// <summary>Linked view: a full refund or chargeback removes the subscription's MRR from that day</summary>
    public bool RefundRemovesMrr { get; set; } = true;

    /// <summary>Days an active subscription stays live after its period ends while the renewal is imported</summary>
    public int RenewalGraceDays { get; set; } = 3;

    /// <summary>The view people see until they pick one in their browser</summary>
    public MetricsMode DefaultMode { get; set; } = MetricsMode.Linked;

    /// <summary>Gross or net, until people pick one in their browser</summary>
    public MoneyBasis DefaultBasis { get; set; } = MoneyBasis.Gross;

    /// <summary>
    /// Sync every day and poll the app backend feed on its own. Off: connections sync only when someone clicks Sync now
    /// (a new connection's first import still runs).
    /// </summary>
    public bool AutoSync { get; set; } = true;

    /// <summary>The hour (in the app's time zone) the daily sync runs from; null uses the server's Sync:DailyHourLocal</summary>
    public int? DailySyncHour { get; set; }

    /// <summary>The first day of a week in weekly charts: Monday or Sunday</summary>
    public DayOfWeek WeekStart { get; set; } = DayOfWeek.Monday;
}
