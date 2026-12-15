namespace AppCharts.Model.Entities;

// Rebuilt from the ledger after every sync: safe to delete.

/// <summary>A run of days a subscription contributed MRR, in the org's reporting currency (minor units)</summary>
public class MrrSegment : ITenantEntity
{
    public long Id { get; set; }
    public long OrgId { get; set; }
    public MetricsMode Mode { get; set; }
    public long SubscriptionId { get; set; }
    public string CustomerKey { get; set; } = null!;
    public Provider Source { get; set; }

    /// <summary>First day (org time zone) included</summary>
    public DateOnly Start { get; set; }

    /// <summary>First day not included</summary>
    public DateOnly End { get; set; }

    public long MrrGross { get; set; }
    public long MrrNet { get; set; }

    /// <summary>The native price and currency, so exchange-rate moves aren't reported as expansion</summary>
    public string NativeKey { get; set; } = null!;
}

public class MrrMovement : ITenantEntity
{
    public long Id { get; set; }
    public long OrgId { get; set; }
    public MetricsMode Mode { get; set; }
    public DateOnly Date { get; set; }
    public string CustomerKey { get; set; } = null!;
    public MovementType Type { get; set; }

    /// <summary>Change in MRR (negative for churn and contraction)</summary>
    public long DeltaGross { get; set; }

    public long DeltaNet { get; set; }

    /// <summary>Source the customer is on after the move (before it, for churn)</summary>
    public Provider Source { get; set; }
}

public class DailyMetric : ITenantEntity
{
    public long Id { get; set; }
    public long OrgId { get; set; }
    public MetricsMode Mode { get; set; }
    public DateOnly Date { get; set; }

    /// <summary>Null for all sources combined</summary>
    public Provider? Source { get; set; }

    public long MrrGross { get; set; }
    public long MrrNet { get; set; }
    public int Subscriptions { get; set; }
    public int Customers { get; set; }
    public int Trialing { get; set; }
}

public class SyncRun : ITenantEntity
{
    public long Id { get; set; }
    public long OrgId { get; set; }
    public long? ConnectionId { get; set; }
    public SyncKind Kind { get; set; }
    public SyncStatus Status { get; set; }
    public DateTime Started { get; set; }
    public DateTime? Finished { get; set; }
    public int Fetched { get; set; }
    public int Changed { get; set; }
    public string? Error { get; set; }

    /// <summary>A short human-readable log of the run</summary>
    public string Log { get; set; } = "";
}
