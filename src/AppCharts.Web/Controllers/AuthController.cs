using System.ComponentModel.DataAnnotations;
using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AppCharts.Web.Controllers;

public record LoginRequest([Required, EmailAddress] string Email, [Required] string Password);

public record TokenResponse(string AccessToken, DateTime ExpiresAt, UserDto User);

public record UserDto(long Id, string Email, string? Name, long OrgId, string OrgName, string Role);

public record SwitchAppRequest([Required] long AppId);

public record ChangePasswordRequest([Required] string CurrentPassword, [Required, MinLength(12)] string NewPassword);

/// <summary>
/// The access token goes back in the body and the SPA keeps it in memory. The refresh token is an HttpOnly,
/// SameSite=Strict cookie scoped to /api/auth, so page scripts can't read it and other sites can't send it.
/// </summary>
[ApiController]
[Route("api/auth")]
public class AuthController(AppDbContext db, UserManager<AppUser> users, TokenService tokens) : ControllerBase
{
    public const string RefreshCookie = "appcharts_refresh";

    [HttpPost("login")]
    [AllowAnonymous]
    public async Task<ActionResult<TokenResponse>> Login(LoginRequest request, CancellationToken ct)
    {
        var user = await users.FindByEmailAsync(request.Email);
        if (user == null)
        {
            return Unauthorized(new ProblemDetails { Title = "Wrong email or password" });
        }

        if (await users.IsLockedOutAsync(user))
        {
            return Unauthorized(new ProblemDetails { Title = "Too many failed attempts. Try again in 15 minutes." });
        }

        if (!await users.CheckPasswordAsync(user, request.Password))
        {
            await users.AccessFailedAsync(user);
            return Unauthorized(new ProblemDetails { Title = "Wrong email or password" });
        }

        await users.ResetAccessFailedCountAsync(user);
        var member = await db.OrgMembers.Include(m => m.Org).OrderBy(m => m.Id).FirstOrDefaultAsync(m => m.UserId == user.Id, ct);
        if (member == null)
        {
            return Unauthorized(new ProblemDetails { Title = "This user isn't in any app" });
        }

        var issued = await tokens.IssueAsync(user, member.OrgId, ct);
        SetRefreshCookie(issued);
        return new TokenResponse(issued.AccessToken, issued.AccessExpires, ToDto(user, member));
    }

    [HttpPost("refresh")]
    [AllowAnonymous]
    public async Task<ActionResult<TokenResponse>> Refresh(CancellationToken ct)
    {
        if (!Request.Cookies.TryGetValue(RefreshCookie, out var refresh) || string.IsNullOrEmpty(refresh))
        {
            return Unauthorized();
        }

        var result = await tokens.RefreshAsync(refresh, ct);
        if (result == null)
        {
            Response.Cookies.Delete(RefreshCookie, new CookieOptions { Path = "/api/auth" });
            return Unauthorized();
        }

        var (user, issued) = result.Value;
        SetRefreshCookie(issued);
        var orgId = long.Parse(new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(issued.AccessToken).GetClaim(TokenService.OrgClaim).Value);
        var member = await db.OrgMembers.Include(m => m.Org).SingleAsync(m => m.UserId == user.Id && m.OrgId == orgId, ct);
        return new TokenResponse(issued.AccessToken, issued.AccessExpires, ToDto(user, member));
    }

    [HttpPost("logout")]
    [AllowAnonymous]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        if (Request.Cookies.TryGetValue(RefreshCookie, out var refresh) && !string.IsNullOrEmpty(refresh))
        {
            await tokens.RevokeAsync(refresh, ct);
        }

        Response.Cookies.Delete(RefreshCookie, new CookieOptions { Path = "/api/auth" });
        return NoContent();
    }

    /// <summary>Signs in to another app the user is a member of: a new refresh token for it replaces this one</summary>
    [HttpPost("switch")]
    [Authorize]
    public async Task<ActionResult<TokenResponse>> Switch(SwitchAppRequest request, CancellationToken ct)
    {
        var user = await users.FindByIdAsync(User.UserId().ToString());
        if (user == null)
        {
            return Unauthorized();
        }

        var member = await db.OrgMembers.Include(m => m.Org).SingleOrDefaultAsync(m => m.UserId == user.Id && m.OrgId == request.AppId, ct);
        if (member == null)
        {
            return NotFound();
        }

        return await SignInToAsync(HttpContext, tokens, user, member, ct);
    }

    /// <summary>Issues tokens for this app, revoking the refresh token the request came with</summary>
    internal static async Task<TokenResponse> SignInToAsync(HttpContext http, TokenService tokens, AppUser user, OrgMember member,
        CancellationToken ct)
    {
        if (http.Request.Cookies.TryGetValue(RefreshCookie, out var current) && !string.IsNullOrEmpty(current))
        {
            await tokens.RevokeAsync(current, ct);
        }

        var issued = await tokens.IssueAsync(user, member.OrgId, ct);
        SetRefreshCookie(http, issued);
        return new TokenResponse(issued.AccessToken, issued.AccessExpires, ToDto(user, member));
    }

    [HttpPost("password")]
    [Authorize]
    public async Task<IActionResult> ChangePassword(ChangePasswordRequest request, CancellationToken ct)
    {
        var user = await users.FindByIdAsync(User.UserId().ToString());
        if (user == null)
        {
            return Unauthorized();
        }

        var result = await users.ChangePasswordAsync(user, request.CurrentPassword, request.NewPassword);
        if (!result.Succeeded)
        {
            return ValidationProblem(string.Join(" ", result.Errors.Select(e => e.Description)));
        }

        // Other sessions end; this one keeps its refresh token
        Request.Cookies.TryGetValue(RefreshCookie, out var current);
        await tokens.RevokeAllAsync(user.Id, ct, string.IsNullOrEmpty(current) ? null : current);
        return NoContent();
    }

    private void SetRefreshCookie(IssuedTokens issued) => SetRefreshCookie(HttpContext, issued);

    private static void SetRefreshCookie(HttpContext http, IssuedTokens issued)
    {
        http.Response.Cookies.Append(RefreshCookie, issued.RefreshToken, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = http.Request.IsHttps,
            Path = "/api/auth",
            Expires = issued.RefreshExpires
        });
    }

    public static UserDto ToDto(AppUser user, OrgMember member) =>
        new(user.Id, user.Email!, user.Name, member.OrgId, member.Org.Name, member.Role.ToString());
}
