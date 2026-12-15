namespace AppCharts.Model.Entities;

/// <summary>
/// A store notification your app's backend received (its webhook log), read from the app backend's feed. Used to count a sale before
/// the store's own data has it (a pending payment), and to know which Apple purchases to fetch again.
/// </summary>
public class StoreEvent : ITenantEntity
{
    public long Id { get; set; }
    public long OrgId { get; set; }

    /// <summary>The app backend connection it was read through</summary>
    public long ConnectionId { get; set; }

    /// <summary>The feed's id for the event (the position to read on from)</summary>
    public string ExternalId { get; set; } = null!;

    /// <summary>Apple or Google</summary>
    public Provider Store { get; set; }

    /// <summary>When your app's backend received it (UTC)</summary>
    public DateTime Received { get; set; }

    /// <summary>Apple's notificationType (with the subtype after a slash), or Google's notificationType number</summary>
    public string? Type { get; set; }

    /// <summary>Apple: the original transaction id. Google: the purchase token.</summary>
    public string? Token { get; set; }

    /// <summary>Apple: the transaction id. Google: the latest order id.</summary>
    public string? TransactionId { get; set; }

    /// <summary>Your app's user the purchase belongs to, when the feed sends it</summary>
    public string? UserId { get; set; }

    /// <summary>
    /// JSON (jsonb). Apple: the notification's decoded transaction. Google: <c>{ "notification": …, "purchase": … }</c>,
    /// the notification and the purchase the backend looked up.
    /// </summary>
    public string Detail { get; set; } = "{}";
}
