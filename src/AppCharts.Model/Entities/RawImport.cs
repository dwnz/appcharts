namespace AppCharts.Model.Entities;

/// <summary>
/// An object or report exactly as a store returned it. A new row is written only when the content changes, so this is
/// a versioned history, and customers, subscriptions and transactions can be rebuilt from it without re-downloading.
/// </summary>
public class RawImport : ITenantEntity
{
    public long Id { get; set; }
    public long OrgId { get; set; }
    public long ConnectionId { get; set; }

    /// <summary>The store's object type, e.g. "invoice", "subscription", "salesreport"</summary>
    public string ObjectType { get; set; } = null!;

    public string ExternalId { get; set; } = null!;
    public DateTime Fetched { get; set; }

    /// <summary>SHA-256 of Payload, hex</summary>
    public string ContentHash { get; set; } = null!;

    /// <summary>JSON for API objects (jsonb). Reports are stored as JSON strings of the file text.</summary>
    public string Payload { get; set; } = null!;
}
