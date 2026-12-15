using System.ComponentModel.DataAnnotations;
using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AppCharts.Web.Controllers;

public record AppSummaryDto(long Id, string Name, string Role, bool Current);

public record CreateAppRequest([Required, MaxLength(200)] string Name, string? ReportingCurrency = null, string? TimeZone = null,
    PaymentRetryChurn? PaymentRetryChurn = null, bool? CountPendingSales = null, bool? RefundRemovesMrr = null,
    int? RenewalGraceDays = null, MetricsMode? DefaultMode = null, MoneyBasis? DefaultBasis = null, int? DailySyncHour = null,
    DayOfWeek? WeekStart = null, bool? AutoSync = null) : IOrgChoices;

/// <summary>
/// The apps the signed-in user belongs to. Each app is an organization underneath, with its own connections, metrics,
/// settings and users; a session is for one app at a time (<c>POST /api/auth/switch</c> changes it).
/// </summary>
[ApiController]
[Route("api/apps")]
[Authorize]
public class AppsController(AppDbContext db, UserManager<AppUser> users, TokenService tokens, ITenantContext tenant, TimeProvider clock,
    IConfiguration config) : ControllerBase
{
    [HttpGet]
    public async Task<List<AppSummaryDto>> List(CancellationToken ct)
    {
        var userId = User.UserId();
        var members = await db.OrgMembers.AsNoTracking().Include(m => m.Org).Where(m => m.UserId == userId)
            .OrderBy(m => m.Org.Name).ThenBy(m => m.OrgId).ToListAsync(ct);
        return members.Select(m => new AppSummaryDto(m.OrgId, m.Org.Name, m.Role.ToString(), m.OrgId == tenant.OrgId)).ToList();
    }

    /// <summary>Adds an app with the signed-in user as its owner, and switches to it</summary>
    [HttpPost]
    public async Task<ActionResult<TokenResponse>> Create(CreateAppRequest request, CancellationToken ct)
    {
        var user = await users.FindByIdAsync(User.UserId().ToString());
        if (user == null)
        {
            return Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return ValidationProblem("The app needs a name");
        }

        var currency = request.ReportingCurrency?.Trim().ToUpperInvariant() ?? OrgSettings.DefaultCurrency;
        var timeZone = request.TimeZone?.Trim() ?? OrgSettings.DefaultTimeZone;
        if ((OrgSettings.CurrencyError(currency) ?? OrgSettings.TimeZoneError(timeZone)) is { } error)
        {
            return ValidationProblem(error);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var org = new Organization { Name = request.Name.Trim(), Created = now, ReportingCurrency = currency, TimeZone = timeZone };
        if (OrgSettings.Apply(org, request, OrgSettings.DefaultSyncHour(config), out _) is { } choiceError)
        {
            return ValidationProblem(choiceError);
        }

        var member = new OrgMember { Org = org, UserId = user.Id, Role = OrgRole.Owner, Created = now };
        db.Organizations.Add(org);
        db.OrgMembers.Add(member);
        await db.SaveChangesAsync(ct);

        return await AuthController.SignInToAsync(HttpContext, tokens, user, member, ct);
    }
}
