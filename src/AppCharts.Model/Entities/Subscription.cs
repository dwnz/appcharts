namespace AppCharts.Model.Entities;

public class Subscription : ITenantEntity
{
    public long Id { get; set; }
    public long OrgId { get; set; }
    public long ConnectionId { get; set; }
    public long CustomerId { get; set; }
    public Provider Source { get; set; }

    /// <summary>Stripe subscription id, Apple originalTransactionId, Google base order id</summary>
    public string ExternalId { get; set; } = null!;

    public string? Product { get; set; }
    public string? Plan { get; set; }
    public BillingInterval Interval { get; set; }
    public int IntervalCount { get; set; } = 1;
    public SubscriptionStatus Status { get; set; }

    public DateTime Started { get; set; }
    public DateTime? TrialStart { get; set; }
    public DateTime? TrialEnd { get; set; }

    /// <summary>When auto-renew was turned off or cancellation was requested. The subscription can still be live.</summary>
    public DateTime? CancelRequested { get; set; }

    /// <summary>When it stopped being live</summary>
    public DateTime? Ended { get; set; }

    public Customer Customer { get; set; } = null!;
}
