using System.Security.Claims;
using AppCharts.Model;
using AppCharts.Model.Entities;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AppCharts.Web.Auth;

/// <summary>
/// Tokens for AI agents. A JWT signed like the access tokens (JsonWebTokenHandler) but for its own audience, so it
/// works only on <c>/api/agent</c>, and the sign-in token doesn't work there. It names its <see cref="AiSession"/>,
/// and is accepted only while that session is open: ending it cuts the agent off straight away.
/// </summary>
public class AgentTokens(SigningKeyStore keys)
{
    public const string Scheme = "Agent";
    public const string Audience = "appcharts-agent";
    public const string SessionClaim = "ai_session";
    public const string PathPrefix = "/api/agent";
    public static readonly int[] LifetimeHours = [1, 4, 24];

    public string Issue(AiSession session) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Issuer = TokenService.Issuer,
        Audience = Audience,
        IssuedAt = session.Created,
        NotBefore = session.Created,
        Expires = session.Expires,
        SigningCredentials = new SigningCredentials(keys.Key, SecurityAlgorithms.HmacSha256),
        Subject = new ClaimsIdentity(
        [
            new Claim(JwtRegisteredClaimNames.Sub, session.CreatedByUserId.ToString()),
            new Claim(TokenService.OrgClaim, session.OrgId.ToString()),
            new Claim(SessionClaim, session.Id.ToString())
        ])
    });

    /// <summary>Fails the token unless its session is open, and counts the request against the session</summary>
    public static async Task CheckSessionAsync(TokenValidatedContext context)
    {
        var principal = context.Principal!;
        if (!long.TryParse(principal.FindFirst(SessionClaim)?.Value, out var sessionId) ||
            !long.TryParse(principal.FindFirst(TokenService.OrgClaim)?.Value, out var orgId))
        {
            context.Fail("Not an agent token");
            return;
        }

        var services = context.HttpContext.RequestServices;
        var db = services.GetRequiredService<AppDbContext>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        // The tenant isn't set yet, so the org is matched here rather than by the query filter
        var open = await db.AiSessions.IgnoreQueryFilters()
            .Where(s => s.Id == sessionId && s.OrgId == orgId && s.Ended == null && s.Expires > now)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Requests, x => x.Requests + 1).SetProperty(x => x.LastUsed, now),
                context.HttpContext.RequestAborted);
        if (open == 0)
        {
            context.Fail("This AI session has ended");
        }
    }
}

public static class AgentClaims
{
    public static long? AiSessionId(this ClaimsPrincipal user) =>
        long.TryParse(user.FindFirst(AgentTokens.SessionClaim)?.Value, out var id) ? id : null;
}
