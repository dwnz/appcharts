using AppCharts.Model;

namespace AppCharts.Services.Ledger;

// What a connector's normaliser produces from raw store data, before it's written to the ledger.

public record NCustomer(string ExternalId, string? Email, string? Name, string? AppUserId, DateTime FirstSeen);

public record NSubscription(
    string ExternalId,
    string CustomerExternalId,
    string? Product,
    string? Plan,
    BillingInterval Interval,
    int IntervalCount,
    SubscriptionStatus Status,
    DateTime Started,
    DateTime? TrialStart,
    DateTime? TrialEnd,
    DateTime? CancelRequested,
    DateTime? Ended);

public record NTransaction(
    string ExternalId,
    string CustomerExternalId,
    string? SubscriptionExternalId,
    string? GroupId,
    TransactionType Type,
    DateTime Occurred,
    DateTime? PeriodStart,
    DateTime? PeriodEnd,
    string Currency,
    long Gross,
    long Tax,
    long? Net,
    string? NetCurrency,
    bool NetEstimated,
    string? RefundOf,
    bool IsFullRefund,
    Provenance Provenance,
    bool Verified,
    decimal? PlanMonths = null,
    bool IsProration = false,
    DateTime? AvailableOn = null);

public class NormalizedBatch
{
    public List<NCustomer> Customers { get; } = [];
    public List<NSubscription> Subscriptions { get; } = [];
    public List<NTransaction> Transactions { get; } = [];

    /// <summary>Things that were skipped or looked wrong, for the sync log</summary>
    public List<string> Warnings { get; } = [];
}
