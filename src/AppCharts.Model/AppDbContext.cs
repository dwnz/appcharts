using AppCharts.Model.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace AppCharts.Model;

public class AppDbContext(DbContextOptions<AppDbContext> options, ITenantContext tenant)
    : IdentityDbContext<AppUser, IdentityRole<long>, long>(options)
{
    /// <summary>Read by the query filters on every query, so it must be a member of the context</summary>
    private long? CurrentOrgId => tenant.OrgId;

    public DbSet<Organization> Organizations => Set<Organization>();
    public DbSet<OrgMember> OrgMembers => Set<OrgMember>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<Connection> Connections => Set<Connection>();
    public DbSet<RawImport> RawImports => Set<RawImport>();
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<Subscription> Subscriptions => Set<Subscription>();
    public DbSet<Transaction> Transactions => Set<Transaction>();
    public DbSet<FxRate> FxRates => Set<FxRate>();
    public DbSet<MrrSegment> MrrSegments => Set<MrrSegment>();
    public DbSet<MrrMovement> MrrMovements => Set<MrrMovement>();
    public DbSet<DailyMetric> DailyMetrics => Set<DailyMetric>();
    public DbSet<SyncRun> SyncRuns => Set<SyncRun>();
    public DbSet<StoreEvent> StoreEvents => Set<StoreEvent>();
    public DbSet<AiSession> AiSessions => Set<AiSession>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);

        b.Entity<Organization>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.UserUrl).HasMaxLength(500);
        });

        b.Entity<OrgMember>(e =>
        {
            e.HasIndex(x => new { x.OrgId, x.UserId }).IsUnique();
            e.HasIndex(x => x.UserId);
        });

        b.Entity<RefreshToken>(e =>
        {
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => x.UserId);
        });

        b.Entity<Connection>(e =>
        {
            e.HasIndex(x => x.OrgId);
            e.Property(x => x.Cursors).HasColumnType("jsonb");
            e.HasQueryFilter(x => x.OrgId == CurrentOrgId);
        });

        b.Entity<RawImport>(e =>
        {
            e.HasIndex(x => new { x.OrgId, x.ConnectionId, x.ObjectType, x.ExternalId, x.Fetched });
            e.HasIndex(x => new { x.ConnectionId, x.ObjectType, x.ExternalId, x.ContentHash }).IsUnique();
            e.Property(x => x.Payload).HasColumnType("jsonb");
            e.HasQueryFilter(x => x.OrgId == CurrentOrgId);
        });

        b.Entity<StoreEvent>(e =>
        {
            e.HasIndex(x => new { x.ConnectionId, x.ExternalId }).IsUnique();
            e.HasIndex(x => new { x.OrgId, x.Store, x.Received });
            e.HasIndex(x => new { x.OrgId, x.Store, x.Token });
            e.Property(x => x.ExternalId).HasMaxLength(100);
            e.Property(x => x.Type).HasMaxLength(100);
            e.Property(x => x.Token).HasMaxLength(500);
            e.Property(x => x.TransactionId).HasMaxLength(100);
            e.Property(x => x.UserId).HasMaxLength(200);
            e.Property(x => x.Detail).HasColumnType("jsonb");
            e.HasQueryFilter(x => x.OrgId == CurrentOrgId);
        });

        b.Entity<Customer>(e =>
        {
            e.HasIndex(x => new { x.OrgId, x.ConnectionId, x.ExternalId }).IsUnique();
            e.HasIndex(x => new { x.OrgId, x.AppUserId });
            e.HasIndex(x => new { x.OrgId, x.Email });
            e.HasQueryFilter(x => x.OrgId == CurrentOrgId);
        });

        b.Entity<Subscription>(e =>
        {
            e.HasIndex(x => new { x.OrgId, x.ConnectionId, x.ExternalId }).IsUnique();
            e.HasIndex(x => new { x.OrgId, x.CustomerId });
            e.HasQueryFilter(x => x.OrgId == CurrentOrgId);
        });

        b.Entity<Transaction>(e =>
        {
            e.HasIndex(x => new { x.OrgId, x.ConnectionId, x.ExternalId }).IsUnique();
            e.HasIndex(x => new { x.OrgId, x.SubscriptionId });
            e.HasIndex(x => new { x.OrgId, x.CustomerId });
            e.HasIndex(x => new { x.OrgId, x.Occurred });
            e.Property(x => x.Currency).HasMaxLength(3);
            e.Property(x => x.NetCurrency).HasMaxLength(3);
            e.Property(x => x.PlanMonths).HasPrecision(10, 6);
            e.HasQueryFilter(x => x.OrgId == CurrentOrgId);
        });

        b.Entity<FxRate>(e =>
        {
            e.HasKey(x => new { x.Base, x.Currency, x.Date });
            e.Property(x => x.Rate).HasPrecision(18, 8);
        });

        b.Entity<MrrSegment>(e =>
        {
            e.HasIndex(x => new { x.OrgId, x.Mode, x.CustomerKey });
            e.HasIndex(x => new { x.OrgId, x.Mode, x.SubscriptionId });
            e.HasQueryFilter(x => x.OrgId == CurrentOrgId);
        });

        b.Entity<MrrMovement>(e =>
        {
            e.HasIndex(x => new { x.OrgId, x.Mode, x.Date });
            e.HasIndex(x => new { x.OrgId, x.Mode, x.CustomerKey });
            e.HasQueryFilter(x => x.OrgId == CurrentOrgId);
        });

        b.Entity<DailyMetric>(e =>
        {
            e.HasIndex(x => new { x.OrgId, x.Mode, x.Source, x.Date }).IsUnique().AreNullsDistinct(false);
            e.HasQueryFilter(x => x.OrgId == CurrentOrgId);
        });

        b.Entity<SyncRun>(e =>
        {
            e.HasIndex(x => new { x.OrgId, x.Started });
            e.HasQueryFilter(x => x.OrgId == CurrentOrgId);
        });

        b.Entity<AiSession>(e =>
        {
            e.HasIndex(x => new { x.OrgId, x.Created });
            e.Property(x => x.Label).HasMaxLength(100);
            e.HasQueryFilter(x => x.OrgId == CurrentOrgId);
        });

        UseLowerCaseNames(b);
    }

    /// <summary>
    /// Lowercase table and column names with no separators (e.g. <c>rawimports.contenthash</c>), so they can be
    /// queried without quoting.
    /// </summary>
    private static void UseLowerCaseNames(ModelBuilder b)
    {
        foreach (var entity in b.Model.GetEntityTypes())
        {
            var table = entity.GetTableName();
            if (table != null)
            {
                entity.SetTableName(table.ToLowerInvariant());
            }

            foreach (var property in entity.GetProperties())
            {
                property.SetColumnName(property.Name.ToLowerInvariant());
            }

            foreach (var key in entity.GetKeys())
            {
                key.SetName(key.GetName()?.ToLowerInvariant());
            }

            foreach (var fk in entity.GetForeignKeys())
            {
                fk.SetConstraintName(fk.GetConstraintName()?.ToLowerInvariant());
            }

            foreach (var index in entity.GetIndexes())
            {
                index.SetDatabaseName(index.GetDatabaseName()?.ToLowerInvariant());
            }
        }
    }

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        StampTenant();
        return base.SaveChangesAsync(cancellationToken);
    }

    public override int SaveChanges()
    {
        StampTenant();
        return base.SaveChanges();
    }

    /// <summary>
    /// New tenant rows get the current org. A row for another org, or any tenant write with no org set, is refused,
    /// so one org's job can never write into another's data.
    /// </summary>
    private void StampTenant()
    {
        foreach (var entry in ChangeTracker.Entries<ITenantEntity>())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
            {
                continue;
            }

            if (CurrentOrgId == null)
            {
                throw new InvalidOperationException($"Tried to write {entry.Entity.GetType().Name} with no org set");
            }

            if (entry.State == EntityState.Added && entry.Entity.OrgId == 0)
            {
                entry.Entity.OrgId = CurrentOrgId.Value;
            }
            else if (entry.Entity.OrgId != CurrentOrgId)
            {
                throw new InvalidOperationException(
                    $"Tried to write {entry.Entity.GetType().Name} for org {entry.Entity.OrgId} while working for org {CurrentOrgId}");
            }
        }
    }
}
