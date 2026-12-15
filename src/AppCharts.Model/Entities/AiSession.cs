namespace AppCharts.Model.Entities;

/// <summary>
/// Read-only access to an app's data for an AI agent, through an agent token. The token is only valid while its
/// session hasn't ended or expired, so ending the session cuts the agent off at once. The token isn't stored.
/// </summary>
public class AiSession : ITenantEntity
{
    public long Id { get; set; }
    public long OrgId { get; set; }

    /// <summary>The user who started it. The agent can only read what they can, and only while they're a member</summary>
    public long CreatedByUserId { get; set; }

    public string? Label { get; set; }
    public DateTime Created { get; set; }
    public DateTime Expires { get; set; }
    public DateTime? Ended { get; set; }
    public DateTime? LastUsed { get; set; }
    public int Requests { get; set; }
}
