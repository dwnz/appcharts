namespace AppCharts.Model;

/// <summary>A row that belongs to one organization. The DbContext filters these by the current org.</summary>
public interface ITenantEntity
{
    long OrgId { get; set; }
}

/// <summary>The org the current request or job works for. Null means no org: tenant queries return nothing.</summary>
public interface ITenantContext
{
    long? OrgId { get; }
}

public class TenantContext : ITenantContext
{
    public long? OrgId { get; private set; }

    public void Set(long orgId)
    {
        if (OrgId != null && OrgId != orgId)
        {
            throw new InvalidOperationException("The tenant for this scope is already set to another org");
        }

        OrgId = orgId;
    }
}
