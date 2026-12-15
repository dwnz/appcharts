using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AppCharts.Model;

/// <summary>For `dotnet ef migrations add`: no database connection is made</summary>
public class DesignTimeFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=appcharts;Username=appcharts;Password=design")
            .Options;
        return new AppDbContext(options, new TenantContext());
    }
}
