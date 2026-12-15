namespace AppCharts.Model.Entities;

/// <summary>A data source for an org: a Stripe account, an Apple app, a Google Play app, your app's backend, or ChartMogul</summary>
public class Connection : ITenantEntity
{
    public long Id { get; set; }
    public long OrgId { get; set; }
    public Provider Provider { get; set; }
    public string Name { get; set; } = null!;

    /// <summary>Credentials JSON, encrypted with ASP.NET Data Protection</summary>
    public string EncryptedCredentials { get; set; } = null!;

    public ConnectionStatus Status { get; set; }

    /// <summary>Provider-specific sync checkpoints (jsonb), so a restarted backfill resumes</summary>
    public string Cursors { get; set; } = "{}";

    public DateTime Created { get; set; }
    public DateTime? BackfillCompleted { get; set; }
    public DateTime? LastSync { get; set; }
    public string? LastError { get; set; }

    /// <summary>
    /// When syncing was stopped for good, keeping what was already read (ChartMogul links, once you've left ChartMogul).
    /// A stopped connection is never fetched, and its credentials are wiped.
    /// </summary>
    public DateTime? SyncStopped { get; set; }
}
