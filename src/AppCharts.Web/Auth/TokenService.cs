using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using AppCharts.Model;
using AppCharts.Model.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AppCharts.Web.Auth;

public record IssuedTokens(string AccessToken, DateTime AccessExpires, string RefreshToken, DateTime RefreshExpires);

/// <summary>
/// Access tokens are short-lived JWTs (signed with the framework's JsonWebTokenHandler). Refresh tokens are random,
/// stored only as a SHA-256 hash, and rotated on every use. Presenting a revoked refresh token revokes all of that
/// user's tokens, since it means one was copied.
/// </summary>
public class TokenService(AppDbContext db, SigningKeyStore keys, TimeProvider clock)
{
    public const string Issuer = "appcharts";
    public const string Audience = "appcharts";
    public const string OrgClaim = "org";
    public static readonly TimeSpan AccessLifetime = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan RefreshLifetime = TimeSpan.FromDays(30);

    public async Task<IssuedTokens> IssueAsync(AppUser user, long orgId, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var accessExpires = now.Add(AccessLifetime);
        var access = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = accessExpires,
            SigningCredentials = new SigningCredentials(keys.Key, SecurityAlgorithms.HmacSha256),
            Subject = new ClaimsIdentity(
            [
                new Claim(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
                new Claim(JwtRegisteredClaimNames.Email, user.Email ?? ""),
                new Claim(JwtRegisteredClaimNames.Name, user.Name ?? user.Email ?? ""),
                new Claim(OrgClaim, orgId.ToString())
            ])
        });

        var refresh = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        var refreshExpires = now.Add(RefreshLifetime);
        db.RefreshTokens.Add(new RefreshToken
        {
            UserId = user.Id,
            OrgId = orgId,
            TokenHash = Hash(refresh),
            Created = now,
            Expires = refreshExpires
        });
        await db.SaveChangesAsync(ct);
        return new IssuedTokens(access, accessExpires, refresh, refreshExpires);
    }

    /// <summary>Swaps a refresh token for new tokens. Null when it isn't valid.</summary>
    public async Task<(AppUser User, IssuedTokens Tokens)?> RefreshAsync(string refreshToken, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var hash = Hash(refreshToken);
        var stored = await db.RefreshTokens.SingleOrDefaultAsync(t => t.TokenHash == hash, ct);
        if (stored == null)
        {
            return null;
        }

        if (stored.Revoked != null)
        {
            await RevokeAllAsync(stored.UserId, ct);
            return null;
        }

        if (stored.Expires <= now)
        {
            return null;
        }

        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == stored.UserId, ct);
        var stillMember = await db.OrgMembers.AnyAsync(m => m.UserId == stored.UserId && m.OrgId == stored.OrgId, ct);
        if (user == null || !stillMember || (user.LockoutEnd != null && user.LockoutEnd > clock.GetUtcNow()))
        {
            return null;
        }

        stored.Revoked = now;
        var tokens = await IssueAsync(user, stored.OrgId, ct);
        return (user, tokens);
    }

    public async Task RevokeAsync(string refreshToken, CancellationToken ct)
    {
        var hash = Hash(refreshToken);
        await db.RefreshTokens.Where(t => t.TokenHash == hash && t.Revoked == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Revoked, clock.GetUtcNow().UtcDateTime), ct);
    }

    public async Task RevokeAllAsync(long userId, CancellationToken ct, string? exceptToken = null)
    {
        var keep = exceptToken == null ? null : Hash(exceptToken);
        await db.RefreshTokens.Where(t => t.UserId == userId && t.Revoked == null && t.TokenHash != keep)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Revoked, clock.GetUtcNow().UtcDateTime), ct);
    }

    private static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
