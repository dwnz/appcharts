using AppCharts.Model;
using Microsoft.EntityFrameworkCore;

namespace AppCharts.Web.Auth;

/// <summary>Sets the request's org from the access token's org claim, so EF only returns that org's rows</summary>
public class TenantMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, TenantContext tenant, AppDbContext db)
    {
        var claim = context.User.FindFirst(TokenService.OrgClaim)?.Value;
        if (context.User.Identity?.IsAuthenticated == true && long.TryParse(claim, out var orgId))
        {
            // Checked on every request, so removing someone from the org takes effect at once rather than when
            // their access token expires
            var userId = context.User.UserId();
            if (!await db.OrgMembers.AnyAsync(m => m.OrgId == orgId && m.UserId == userId, context.RequestAborted))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            tenant.Set(orgId);
        }

        await next(context);
    }
}

public static class ClaimsExtensions
{
    public static long UserId(this System.Security.Claims.ClaimsPrincipal user) =>
        long.Parse(user.FindFirst("sub")?.Value ?? user.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value);
}
