using System.ComponentModel.DataAnnotations;
using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Services.Connectors;
using AppCharts.Services.Fx;
using AppCharts.Services.Sync;
using AppCharts.Web.Auth;
using AppCharts.Web.Jobs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AppCharts.Web.Controllers;

/// <param name="PaymentRetryChurn">When a renewal the store is still trying to charge counts as churn, in the Linked view</param>
/// <param name="CountPendingSales">Whether payments the app backend saw before the store's own data are counted</param>
/// <param name="RefundRemovesMrr">Linked view: a full refund removes the subscription's MRR from that day</param>
/// <param name="RenewalGraceDays">Days an active subscription stays live after its period ends, while the renewal is imported</param>
/// <param name="DefaultMode">The view people see until they pick one in their browser</param>
/// <param name="DefaultBasis">Gross or net, until people pick one in their browser</param>
/// <param name="DailySyncHour">The hour (in the app's time zone) the daily sync runs from</param>
/// <param name="WeekStart">The first day of a week in weekly charts</param>
/// <param name="AutoSync">Syncs every day on its own; false: only when someone clicks Sync now</param>
public record OrgDto(long Id, string Name, string ReportingCurrency, string TimeZone, string? UserUrl,
    PaymentRetryChurn PaymentRetryChurn = PaymentRetryChurn.PeriodEnd, bool CountPendingSales = true, bool RefundRemovesMrr = true,
    int RenewalGraceDays = 3, MetricsMode DefaultMode = MetricsMode.Linked, MoneyBasis DefaultBasis = MoneyBasis.Gross,
    int DailySyncHour = 7, DayOfWeek WeekStart = DayOfWeek.Monday, bool AutoSync = true)
{
    public static OrgDto From(Organization o, int defaultSyncHour) => new(o.Id, o.Name, o.ReportingCurrency, o.TimeZone, o.UserUrl,
        o.PaymentRetryChurn, o.CountPendingSales, o.RefundRemovesMrr, o.RenewalGraceDays, o.DefaultMode, o.DefaultBasis,
        o.DailySyncHour ?? defaultSyncHour, o.WeekStart, o.AutoSync);
}

/// <summary>Everything but the name is optional: left out, it stays as it is (an empty user link clears it)</summary>
public record UpdateOrgRequest([Required, MaxLength(200)] string Name, string? ReportingCurrency = null, string? TimeZone = null,
    [MaxLength(500)] string? UserUrl = null, PaymentRetryChurn? PaymentRetryChurn = null, bool? CountPendingSales = null,
    bool? RefundRemovesMrr = null, int? RenewalGraceDays = null, MetricsMode? DefaultMode = null, MoneyBasis? DefaultBasis = null,
    int? DailySyncHour = null, DayOfWeek? WeekStart = null, bool? AutoSync = null) : IOrgChoices;

/// <summary>The reporting currencies to choose from</summary>
public record OrgOptionsDto(IReadOnlyList<string> Currencies);

public record MemberDto(long UserId, string Email, string? Name, string Role, DateTime Created);

/// <summary>A new user needs a name and password; someone who already uses another app here only needs their email</summary>
public record AddMemberRequest([Required, EmailAddress] string Email, [MaxLength(200)] string? Name = null, [MinLength(12)] string? Password = null);

/// <summary>
/// The current app (an organization underneath) and its users. Changing the reporting currency or time zone rebuilds every store connection's ledger
/// and the metrics: amounts are converted, and days counted, when the ledger is written. Changing how numbers are counted rebuilds the metrics.
/// </summary>
[ApiController]
[Route("api/org")]
[Authorize]
public class OrgController(AppDbContext db, ITenantContext tenant, UserManager<AppUser> users, TokenService tokens, TimeProvider clock,
    ISyncQueue queue, IEnumerable<IConnector> connectors, IConfiguration config) : ControllerBase
{
    [HttpGet]
    public async Task<OrgDto> Get(CancellationToken ct)
    {
        var o = await db.Organizations.AsNoTracking().SingleAsync(x => x.Id == tenant.OrgId, ct);
        return OrgDto.From(o, OrgSettings.DefaultSyncHour(config));
    }

    [HttpPut]
    public async Task<ActionResult<OrgDto>> Update(UpdateOrgRequest request, CancellationToken ct)
    {
        if (!await IsOwner(ct))
        {
            return Forbid();
        }

        var o = await db.Organizations.SingleAsync(x => x.Id == tenant.OrgId, ct);
        var currency = request.ReportingCurrency?.Trim().ToUpperInvariant() ?? o.ReportingCurrency;
        var timeZone = request.TimeZone?.Trim() ?? o.TimeZone;
        if (OrgSettings.CurrencyError(currency) is { } currencyError)
        {
            return ValidationProblem(currencyError);
        }

        if (OrgSettings.TimeZoneError(timeZone) is { } timeZoneError)
        {
            return ValidationProblem(timeZoneError);
        }

        var userUrl = request.UserUrl == null ? o.UserUrl : request.UserUrl.Trim() is { Length: > 0 } u ? u : null;
        if (userUrl != null && OrgSettings.UserUrlError(userUrl) is { } userUrlError)
        {
            return ValidationProblem(userUrlError);
        }

        if (OrgSettings.Apply(o, request, OrgSettings.DefaultSyncHour(config), out var countingChanged) is { } choiceError)
        {
            return ValidationProblem(choiceError);
        }

        var rebuild = currency != o.ReportingCurrency || timeZone != o.TimeZone;
        o.Name = request.Name.Trim();
        o.ReportingCurrency = currency;
        o.TimeZone = timeZone;
        o.UserUrl = userUrl;
        await db.SaveChangesAsync(ct);
        if (rebuild || countingChanged)
        {
            var writesLedger = connectors.Where(c => c.WritesLedger).Select(c => c.Provider).ToHashSet();
            var ids = await db.Connections.AsNoTracking().Where(c => c.BackfillCompleted != null)
                .Select(c => new { c.Id, c.Provider }).ToListAsync(ct);

            // A new currency or time zone rewrites every ledger; a counting rule only needs the metrics, which every
            // run rebuilds at its end, so one run will do
            var targets = ids.Where(c => writesLedger.Contains(c.Provider)).ToList();
            foreach (var c in rebuild ? targets : targets.Take(1))
            {
                queue.Enqueue(new SyncRequest(o.Id, c.Id, SyncKind.Manual, RebuildOnly: true));
            }
        }

        return OrgDto.From(o, OrgSettings.DefaultSyncHour(config));
    }

    [HttpGet("options")]
    public OrgOptionsDto Options() => new(FxService.ReportingCurrencies);

    [HttpGet("members")]
    public async Task<List<MemberDto>> Members(CancellationToken ct) =>
        await db.OrgMembers.AsNoTracking().Where(m => m.OrgId == tenant.OrgId)
            .OrderBy(m => m.Id)
            .Select(m => new MemberDto(m.UserId, m.User.Email!, m.User.Name, m.Role.ToString(), m.Created))
            .ToListAsync(ct);

    [HttpPost("members")]
    public async Task<ActionResult<MemberDto>> AddMember(AddMemberRequest request, CancellationToken ct)
    {
        if (!await IsOwner(ct))
        {
            return Forbid();
        }

        var now = clock.GetUtcNow().UtcDateTime;
        if (await users.FindByEmailAsync(request.Email) is { } existing)
        {
            if (await db.OrgMembers.AnyAsync(m => m.OrgId == tenant.OrgId && m.UserId == existing.Id, ct))
            {
                return ValidationProblem("They're already a user of this app");
            }

            db.OrgMembers.Add(new OrgMember { OrgId = tenant.OrgId!.Value, UserId = existing.Id, Role = OrgRole.Member, Created = now });
            await db.SaveChangesAsync(ct);
            return new MemberDto(existing.Id, existing.Email!, existing.Name, OrgRole.Member.ToString(), now);
        }

        if (string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrEmpty(request.Password))
        {
            return ValidationProblem("A new user needs a name and a password of 12 or more characters");
        }

        var user = new AppUser { UserName = request.Email, Email = request.Email, Name = request.Name.Trim(), Created = now };
        var result = await users.CreateAsync(user, request.Password);
        if (!result.Succeeded)
        {
            return ValidationProblem(string.Join(" ", result.Errors.Select(e => e.Description)));
        }

        db.OrgMembers.Add(new OrgMember { OrgId = tenant.OrgId!.Value, UserId = user.Id, Role = OrgRole.Member, Created = now });
        await db.SaveChangesAsync(ct);
        return new MemberDto(user.Id, user.Email, user.Name, OrgRole.Member.ToString(), now);
    }

    [HttpDelete("members/{userId:long}")]
    public async Task<IActionResult> RemoveMember(long userId, CancellationToken ct)
    {
        if (!await IsOwner(ct))
        {
            return Forbid();
        }

        if (userId == User.UserId())
        {
            return ValidationProblem("You can't remove yourself");
        }

        var member = await db.OrgMembers.SingleOrDefaultAsync(m => m.OrgId == tenant.OrgId && m.UserId == userId, ct);
        if (member == null)
        {
            return NotFound();
        }

        db.OrgMembers.Remove(member);
        await db.SaveChangesAsync(ct);
        await tokens.RevokeAllAsync(userId, ct);
        if (!await db.OrgMembers.AnyAsync(m => m.UserId == userId, ct))
        {
            var user = await users.FindByIdAsync(userId.ToString());
            if (user != null)
            {
                await users.DeleteAsync(user);
            }
        }

        return NoContent();
    }

    private Task<bool> IsOwner(CancellationToken ct)
    {
        var userId = User.UserId();
        return db.OrgMembers.AnyAsync(m => m.OrgId == tenant.OrgId && m.UserId == userId && m.Role == OrgRole.Owner, ct);
    }
}
