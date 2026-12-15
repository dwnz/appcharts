namespace AppCharts.Model.Entities;

/// <summary>
/// One money movement: the ledger the metrics are built from. Amounts are integer minor units of their currency
/// (zero-decimal currencies such as JPY are whole units).
/// </summary>
public class Transaction : ITenantEntity
{
    public long Id { get; set; }
    public long OrgId { get; set; }
    public long ConnectionId { get; set; }
    public long CustomerId { get; set; }
    public long? SubscriptionId { get; set; }
    public Provider Source { get; set; }

    /// <summary>Unique per connection: Stripe invoice line or refund id, Apple transactionId, Google order id</summary>
    public string ExternalId { get; set; } = null!;

    /// <summary>Groups lines from one payment (Stripe invoice id), for refunds that cover a whole invoice</summary>
    public string? GroupId { get; set; }

    public TransactionType Type { get; set; }
    public DateTime Occurred { get; set; }
    public DateTime? PeriodStart { get; set; }
    public DateTime? PeriodEnd { get; set; }

    public string Currency { get; set; } = null!;

    /// <summary>What the customer paid, excluding tax, after discounts. Negative for refunds.</summary>
    public long Gross { get; set; }

    public long Tax { get; set; }

    /// <summary>What reached us after the store's or processor's cut, in NetCurrency. Negative for refunds.</summary>
    public long? Net { get; set; }

    public string? NetCurrency { get; set; }

    /// <summary>Gross in the org's reporting currency, minor units, at the rate on the transaction date</summary>
    public long? GrossReporting { get; set; }

    public long? NetReporting { get; set; }

    public Provenance Provenance { get; set; }

    /// <summary>Confirmed by the store's own data. Unverified rows count only when pending (BackendHint).</summary>
    public bool Verified { get; set; }

    /// <summary>Net is an estimate (e.g. commission rate applied) rather than a figure from the store</summary>
    public bool NetEstimated { get; set; }

    /// <summary>For refunds: the Transaction.ExternalId (or GroupId) that was refunded</summary>
    public string? RefundOf { get; set; }

    /// <summary>
    /// For payments: how many months the plan's full billing period lasts (1 monthly, 12 annual, 12/52 weekly), from
    /// the price that was charged. Null when unknown: the engine then works it out from the period's length.
    /// </summary>
    public decimal? PlanMonths { get; set; }

    /// <summary>A proration: a charge for part of a period after a plan change</summary>
    public bool IsProration { get; set; }

    /// <summary>Stripe: when the money becomes available to pay out (the balance transaction's available_on)</summary>
    public DateTime? AvailableOn { get; set; }

    /// <summary>For refunds: covers the whole of what was paid</summary>
    public bool IsFullRefund { get; set; }
}
