using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AppCharts.Web.Controllers;

public record StartAiSessionRequest(int Hours = 4, string? Label = null);

/// <param name="Token">Shown once: it isn't stored</param>
public record StartedAiSession(AiSessionDto Session, string Token, string BaseUrl, string GuideUrl);

public record AiSessionDto(long Id, string? Label, string StartedBy, DateTime Created, DateTime Expires, DateTime? Ended,
    DateTime? LastUsed, int Requests, bool Open);

/// <summary>Starts, lists and ends AI sessions: read-only access to this app's data for an AI agent</summary>
[ApiController]
[Route("api/ai-sessions")]
[Authorize]
public class AiSessionsController(AppDbContext db, ITenantContext tenant, AgentTokens tokens, TimeProvider clock) : ControllerBase
{
    [HttpGet]
    public async Task<List<AiSessionDto>> List(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var since = now.AddDays(-30);
        var sessions = await db.AiSessions.AsNoTracking()
            .Where(s => s.Ended == null && s.Expires > now || s.Created > since)
            .OrderByDescending(s => s.Created).Take(50).ToListAsync(ct);
        var userIds = sessions.Select(s => s.CreatedByUserId).Distinct().ToList();
        var names = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.Name ?? u.Email ?? "", ct);
        return sessions.Select(s => Dto(s, names.GetValueOrDefault(s.CreatedByUserId) ?? "", now)).ToList();
    }

    [HttpPost]
    public async Task<ActionResult<StartedAiSession>> Start(StartAiSessionRequest request, CancellationToken ct)
    {
        if (!AgentTokens.LifetimeHours.Contains(request.Hours))
        {
            return ValidationProblem($"Hours must be one of {string.Join(", ", AgentTokens.LifetimeHours)}");
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var session = new AiSession
        {
            OrgId = tenant.OrgId!.Value,
            CreatedByUserId = User.UserId(),
            Label = string.IsNullOrWhiteSpace(request.Label) ? null : request.Label.Trim()[..Math.Min(100, request.Label.Trim().Length)],
            Created = now,
            Expires = now.AddHours(request.Hours)
        };
        db.AiSessions.Add(session);
        await db.SaveChangesAsync(ct);

        var baseUrl = $"{Request.Scheme}://{Request.Host}{Request.PathBase}";
        var name = User.FindFirst("name")?.Value ?? "";
        return new StartedAiSession(Dto(session, name, now), tokens.Issue(session), baseUrl, $"{baseUrl}{AgentTokens.PathPrefix}/guide");
    }

    /// <summary>Ends a session: its token stops working at once. The person who started it, or an owner, can end it.</summary>
    [HttpDelete("{id:long}")]
    public async Task<IActionResult> End(long id, CancellationToken ct)
    {
        var session = await db.AiSessions.SingleOrDefaultAsync(s => s.Id == id, ct);
        if (session == null)
        {
            return NotFound();
        }

        var userId = User.UserId();
        if (session.CreatedByUserId != userId &&
            !await db.OrgMembers.AnyAsync(m => m.OrgId == tenant.OrgId && m.UserId == userId && m.Role == OrgRole.Owner, ct))
        {
            return Forbid();
        }

        session.Ended ??= clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    private static AiSessionDto Dto(AiSession s, string startedBy, DateTime now) =>
        new(s.Id, s.Label, startedBy, s.Created, s.Expires, s.Ended, s.LastUsed, s.Requests, s.Ended == null && s.Expires > now);
}
