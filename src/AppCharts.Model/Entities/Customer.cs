namespace AppCharts.Model.Entities;

public class Customer : ITenantEntity
{
    public long Id { get; set; }
    public long OrgId { get; set; }
    public long ConnectionId { get; set; }
    public Provider Source { get; set; }

    /// <summary>The store's id for the customer (Stripe customer id; for Apple and Google, the subscription key)</summary>
    public string ExternalId { get; set; } = null!;

    public string? Email { get; set; }
    public string? Name { get; set; }

    /// <summary>Your app's user id, when known. Links one person across sources in the linked view.</summary>
    public string? AppUserId { get; set; }

    public DateTime FirstSeen { get; set; }
}
