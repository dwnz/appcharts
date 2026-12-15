using AppCharts.Model;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AppCharts.Web.Controllers;

public record SyncRunDto(long Id, long? ConnectionId, string? ConnectionName, SyncKind Kind, SyncStatus Status, DateTime Started,
    DateTime? Finished, int Fetched, int Changed, string? Error, string Log);

[ApiController]
[Route("api/syncruns")]
[Authorize]
public class SyncRunsController(AppDbContext db) : ControllerBase
{
    [HttpGet]
    public async Task<List<SyncRunDto>> List([FromQuery] long? connectionId, [FromQuery] int limit = 50, CancellationToken ct = default)
    {
        var names = await db.Connections.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.Name, ct);
        var runs = await db.SyncRuns.AsNoTracking()
            .Where(r => connectionId == null || r.ConnectionId == connectionId)
            .OrderByDescending(r => r.Started)
            .Take(Math.Clamp(limit, 1, 500))
            .ToListAsync(ct);
        return runs.Select(r => new SyncRunDto(r.Id, r.ConnectionId,
            r.ConnectionId != null && names.TryGetValue(r.ConnectionId.Value, out var n) ? n : null,
            r.Kind, r.Status, r.Started, r.Finished, r.Fetched, r.Changed, r.Error, r.Log)).ToList();
    }
}
