using System.ComponentModel.DataAnnotations;
using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AppCharts.Web.Controllers;

public record SetupRequest(
    [Required, MaxLength(200)] string OrgName,
    [Required, MaxLength(200)] string Name,
    [Required, EmailAddress] string Email,
    [Required, MinLength(12)] string Password,
    string? ReportingCurrency = null,
    string? TimeZone = null,
    PaymentRetryChurn? PaymentRetryChurn = null, bool? CountPendingSales = null, bool? RefundRemovesMrr = null,
    int? RenewalGraceDays = null, MetricsMode? DefaultMode = null, MoneyBasis? DefaultBasis = null, int? DailySyncHour = null,
    DayOfWeek? WeekStart = null, bool? AutoSync = null) : IOrgChoices;

/// <summary>First run: creates the org and its owner. Closed for good once any user exists.</summary>
[ApiController]
[Route("api/setup")]
[AllowAnonymous]
public class SetupController(AppDbContext db, UserManager<AppUser> users, TokenService tokens, TimeProvider clock,
    IConfiguration config) : ControllerBase
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    [HttpGet]
    public async Task<object> Status(CancellationToken ct) =>
        new { needsSetup = !await db.Users.AnyAsync(ct), currencies = AppCharts.Services.Fx.FxService.ReportingCurrencies };

    [HttpPost]
    public async Task<ActionResult<TokenResponse>> Create(SetupRequest request, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            if (await db.Users.AnyAsync(ct))
            {
                return NotFound();
            }

            var currency = request.ReportingCurrency?.Trim().ToUpperInvariant() ?? OrgSettings.DefaultCurrency;
            var timeZone = request.TimeZone?.Trim() ?? OrgSettings.DefaultTimeZone;
            if ((OrgSettings.CurrencyError(currency) ?? OrgSettings.TimeZoneError(timeZone)) is { } error)
            {
                return ValidationProblem(error);
            }

            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var now = clock.GetUtcNow().UtcDateTime;
            var org = new Organization { Name = request.OrgName.Trim(), Created = now, ReportingCurrency = currency, TimeZone = timeZone };
            if (OrgSettings.Apply(org, request, OrgSettings.DefaultSyncHour(config), out _) is { } choiceError)
            {
                return ValidationProblem(choiceError);
            }

            db.Organizations.Add(org);
            await db.SaveChangesAsync(ct);

            var user = new AppUser { UserName = request.Email, Email = request.Email, Name = request.Name.Trim(), Created = now };
            var result = await users.CreateAsync(user, request.Password);
            if (!result.Succeeded)
            {
                return ValidationProblem(string.Join(" ", result.Errors.Select(e => e.Description)));
            }

            var member = new OrgMember { OrgId = org.Id, UserId = user.Id, Role = OrgRole.Owner, Created = now, Org = org };
            db.OrgMembers.Add(member);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);

            var issued = await tokens.IssueAsync(user, org.Id, ct);
            Response.Cookies.Append(AuthController.RefreshCookie, issued.RefreshToken, new CookieOptions
            {
                HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = Request.IsHttps, Path = "/api/auth",
                Expires = issued.RefreshExpires
            });
            return new TokenResponse(issued.AccessToken, issued.AccessExpires, AuthController.ToDto(user, member));
        }
        finally
        {
            Gate.Release();
        }
    }
}
