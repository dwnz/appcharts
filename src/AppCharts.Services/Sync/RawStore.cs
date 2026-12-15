using System.Security.Cryptography;
using System.Text;
using AppCharts.Model;
using AppCharts.Model.Entities;
using Microsoft.EntityFrameworkCore;

namespace AppCharts.Services.Sync;

/// <summary>
/// Saves objects exactly as a store returned them. A new version is written only when the content changed, so the
/// table is a history of every version seen, and the ledger can be rebuilt from it.
/// </summary>
public class RawStore(AppDbContext db)
{
    private readonly Dictionary<(long, string, string), string> latestHashes = new();
    private readonly HashSet<(long, string)> loaded = [];

    /// <returns>True when this is new or changed</returns>
    public async Task<bool> SaveAsync(long connectionId, string objectType, string externalId, string json,
        CancellationToken ct)
    {
        await LoadHashesAsync(connectionId, objectType, ct);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
        var key = (connectionId, objectType, externalId);
        if (latestHashes.TryGetValue(key, out var existing) && existing == hash)
        {
            return false;
        }

        // A version can come back after changing (A, B, A): keep the history unique per content
        var seen = await db.RawImports.AnyAsync(r => r.ConnectionId == connectionId && r.ObjectType == objectType &&
                                                     r.ExternalId == externalId && r.ContentHash == hash, ct);
        latestHashes[key] = hash;
        if (seen)
        {
            var row = await db.RawImports.FirstAsync(r => r.ConnectionId == connectionId && r.ObjectType == objectType &&
                                                          r.ExternalId == externalId && r.ContentHash == hash, ct);
            row.Fetched = DateTime.UtcNow;
            return true;
        }

        db.RawImports.Add(new RawImport
        {
            ConnectionId = connectionId,
            ObjectType = objectType,
            ExternalId = externalId,
            ContentHash = hash,
            Payload = json,
            Fetched = DateTime.UtcNow
        });
        return true;
    }

    private async Task LoadHashesAsync(long connectionId, string objectType, CancellationToken ct)
    {
        if (!loaded.Add((connectionId, objectType)))
        {
            return;
        }

        var latest = await db.RawImports.AsNoTracking()
            .Where(r => r.ConnectionId == connectionId && r.ObjectType == objectType)
            .GroupBy(r => r.ExternalId)
            .Select(g => g.OrderByDescending(r => r.Fetched).ThenByDescending(r => r.Id).Select(r => new { r.ExternalId, r.ContentHash }).First())
            .ToListAsync(ct);
        foreach (var r in latest)
        {
            latestHashes[(connectionId, objectType, r.ExternalId)] = r.ContentHash;
        }
    }

    /// <summary>The latest version of every object of these types for a connection</summary>
    public async Task<List<(string ObjectType, string Payload)>> LatestAsync(long connectionId, string[] objectTypes,
        CancellationToken ct)
    {
        var rows = await db.RawImports.AsNoTracking()
            .Where(r => r.ConnectionId == connectionId && objectTypes.Contains(r.ObjectType))
            .GroupBy(r => new { r.ObjectType, r.ExternalId })
            .Select(g => g.OrderByDescending(r => r.Fetched).ThenByDescending(r => r.Id).Select(r => new { r.ObjectType, r.Payload }).First())
            .ToListAsync(ct);
        return rows.Select(r => (r.ObjectType, r.Payload)).ToList();
    }

    /// <summary>Like <see cref="LatestAsync"/>, with each object's external id (a report's date, for example)</summary>
    public async Task<List<(string ExternalId, string Payload)>> LatestWithIdsAsync(long connectionId, string objectType,
        CancellationToken ct)
    {
        var rows = await db.RawImports.AsNoTracking()
            .Where(r => r.ConnectionId == connectionId && r.ObjectType == objectType)
            .GroupBy(r => r.ExternalId)
            .Select(g => g.OrderByDescending(r => r.Fetched).ThenByDescending(r => r.Id).Select(r => new { r.ExternalId, r.Payload }).First())
            .ToListAsync(ct);
        return rows.Select(r => (r.ExternalId, r.Payload)).ToList();
    }
}
