using Microsoft.AspNetCore.Identity;

namespace AppCharts.Model.Entities;

public class AppUser : IdentityUser<long>
{
    public string? Name { get; set; }
    public DateTime Created { get; set; }
}

/// <summary>A user's membership of an org. Users have one for now, but the model allows several.</summary>
public class OrgMember
{
    public long Id { get; set; }
    public long OrgId { get; set; }
    public long UserId { get; set; }
    public OrgRole Role { get; set; }
    public DateTime Created { get; set; }

    public Organization Org { get; set; } = null!;
    public AppUser User { get; set; } = null!;
}

public class RefreshToken
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public long OrgId { get; set; }

    /// <summary>SHA-256 of the token, hex. The token itself is never stored.</summary>
    public string TokenHash { get; set; } = null!;

    public DateTime Created { get; set; }
    public DateTime Expires { get; set; }
    public DateTime? Revoked { get; set; }
}
