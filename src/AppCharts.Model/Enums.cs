namespace AppCharts.Model;

// Stored as numbers: never renumber.

public enum Provider
{
    Stripe = 1,
    Apple = 2,
    Google = 3,
    Backend = 4,

    /// <summary>Who's who for Google Play orders (app user per order), read from ChartMogul: no money</summary>
    ChartMogul = 5
}

public enum ConnectionStatus
{
    New = 1,
    Backfilling = 2,
    Ready = 3,
    Error = 4
}

public enum BillingInterval
{
    Day = 1,
    Week = 2,
    Month = 3,
    Year = 4
}

public enum SubscriptionStatus
{
    Trialing = 1,
    Active = 2,
    PastDue = 3,
    Cancelled = 4,
    Ended = 5,
    Paused = 6,
    Incomplete = 7
}

public enum TransactionType
{
    /// <summary>A payment for a service period (first or renewal)</summary>
    Payment = 1,
    Refund = 2,
    Chargeback = 3,
    /// <summary>A one-off payment that isn't part of a subscription (a gift purchase, say): never MRR</summary>
    OneOff = 4
}

public enum Provenance
{
    /// <summary>Read from the store's API (Stripe objects, App Store Server API, Play Developer API)</summary>
    Api = 1,
    /// <summary>Read from a store's sales or financial report</summary>
    Report = 2,
    /// <summary>
    /// Told to us by your app's backend (a store notification it received) and not yet in the store's own data: a pending payment.
    /// Counted, but shown as pending, and replaced once the store's data has it.
    /// </summary>
    BackendHint = 3
}

public enum SyncKind
{
    Backfill = 1,
    Daily = 2,
    Manual = 3,
    Feed = 4
}

public enum SyncStatus
{
    Running = 1,
    Succeeded = 2,
    Failed = 3
}

/// <summary>Which rules the metrics engine applies</summary>
public enum MetricsMode
{
    /// <summary>
    /// Matches ChartMogul so numbers can be checked against it: no linking across sources, refunds don't remove MRR,
    /// past-due Stripe subscriptions keep MRR until cancelled
    /// </summary>
    ChartMogul = 1,

    /// <summary>The truth view: customers linked across sources by their app user id</summary>
    Linked = 2
}

public enum MovementType
{
    New = 1,
    Expansion = 2,
    Contraction = 3,
    Churn = 4,
    Reactivation = 5,
    /// <summary>
    /// Same subscriptions and native prices, but the value moved: exchange rates (the value in the reporting currency) or processor fees
    /// (net value)
    /// </summary>
    Fx = 6
}

public enum OrgRole
{
    Owner = 1,
    Member = 2
}

/// <summary>When a renewal the store can't charge counts as churn (the Linked view; the ChartMogul view follows ChartMogul)</summary>
public enum PaymentRetryChurn
{
    /// <summary>Churned when the paid period ends; if the store collects, the history is rewritten so it never churned</summary>
    PeriodEnd = 1,

    /// <summary>Still a subscriber while the store retries, churned once it gives up (as ChartMogul)</summary>
    StoreGivesUp = 2
}

/// <summary>Whether money is shown with or without fees and tax</summary>
public enum MoneyBasis
{
    Gross = 1,
    Net = 2
}
