using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Services.Connectors;
using AppCharts.Services.Connectors.Apple;
using AppCharts.Services.Connectors.ChartMogul;
using AppCharts.Services.Connectors.Google;
using AppCharts.Services.Connectors.Backend;
using AppCharts.Services.Connectors.Stripe;
using AppCharts.Services.Security;
using AppCharts.Services.Sync;
using AppCharts.Web.Auth;
using AppCharts.Web.Jobs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AppCharts.Web.Controllers;

public record ConnectionDto(
    long Id, Provider Provider, string Name, ConnectionStatus Status, DateTime Created, DateTime? BackfillCompleted,
    DateTime? LastSync, string? LastError, bool SyncPending, DateOnly? DataFrom = null, bool HasHistoryKey = false,
    DateOnly? HistoryFetched = null, DateTime? SyncStopped = null, int? Links = null);

/// <param name="SkipCheck">Save even if the store refuses access for now (Google can take a day to grant it)</param>
public record CreateConnectionRequest([Required] Provider Provider, [Required, MaxLength(100)] string Name, [Required] JsonElement Credentials,
    bool SkipCheck = false);

public record UpdateCredentialsRequest([Required] JsonElement Credentials);

public record AppleHistoryKeyRequest([Required] string InAppKeyId, [Required] string InAppPrivateKey, [Required] string BundleId);

[ApiController]
[Route("api/connections")]
[Authorize]
public class ConnectionsController(
    AppDbContext db, ITenantContext tenant, CredentialProtector protector, IEnumerable<IConnector> connectors, ISyncQueue queue)
    : ControllerBase
{
    [HttpGet]
    public async Task<List<ConnectionDto>> List(CancellationToken ct)
    {
        var rows = await db.Connections.AsNoTracking().OrderBy(c => c.Id).ToListAsync(ct);
        var links = await LinkCountsAsync(rows.Where(c => c.Provider == Provider.ChartMogul).Select(c => c.Id).ToList(), ct);
        return rows.Select(c => ToDto(c, links.TryGetValue(c.Id, out var n) ? n : null)).ToList();
    }

    /// <summary>Changing where data comes from is for owners; members can view and sync</summary>
    private Task<bool> IsOwner(CancellationToken ct)
    {
        var userId = User.UserId();
        return db.OrgMembers.AnyAsync(m => m.OrgId == tenant.OrgId && m.UserId == userId && m.Role == OrgRole.Owner, ct);
    }

    [HttpPost]
    public async Task<ActionResult<ConnectionDto>> Create(CreateConnectionRequest request, CancellationToken ct)
    {
        if (!await IsOwner(ct))
        {
            return Forbid();
        }

        var connector = connectors.SingleOrDefault(c => c.Provider == request.Provider);
        if (connector == null)
        {
            return ValidationProblem($"{request.Provider} isn't supported yet");
        }

        var (encrypted, error) = Protect(request.Provider, request.Credentials);
        if (error != null)
        {
            return ValidationProblem(error);
        }

        var testError = request.SkipCheck ? null : await connector.TestAsync(encrypted!, ct);
        if (testError != null)
        {
            return ValidationProblem(testError);
        }

        var connection = new Connection
        {
            Provider = request.Provider,
            Name = request.Name.Trim(),
            EncryptedCredentials = encrypted!,
            Status = ConnectionStatus.New,
            Created = DateTime.UtcNow
        };
        db.Connections.Add(connection);
        await db.SaveChangesAsync(ct);
        queue.Enqueue(new SyncRequest(tenant.OrgId!.Value, connection.Id, SyncKind.Backfill));
        return ToDto(connection);
    }

    [HttpPut("{id:long}/credentials")]
    public async Task<ActionResult<ConnectionDto>> UpdateCredentials(long id, UpdateCredentialsRequest request, CancellationToken ct)
    {
        if (!await IsOwner(ct))
        {
            return Forbid();
        }

        var connection = await db.Connections.SingleOrDefaultAsync(c => c.Id == id, ct);
        if (connection == null)
        {
            return NotFound();
        }

        var (encrypted, error) = Protect(connection.Provider, request.Credentials);
        if (error != null)
        {
            return ValidationProblem(error);
        }

        var testError = await connectors.Single(c => c.Provider == connection.Provider).TestAsync(encrypted!, ct);
        if (testError != null)
        {
            return ValidationProblem(testError);
        }

        connection.EncryptedCredentials = encrypted!;
        var resumed = connection.SyncStopped != null;
        connection.SyncStopped = null;
        await db.SaveChangesAsync(ct);
        if (resumed)
        {
            queue.Enqueue(new SyncRequest(tenant.OrgId!.Value, connection.Id, SyncKind.Manual));
        }

        return ToDto(connection);
    }

    /// <summary>Fetches new data now</summary>
    [HttpPost("{id:long}/sync")]
    public Task<IActionResult> Sync(long id, CancellationToken ct) => Queue(id, SyncKind.Manual, false, ct);

    /// <summary>Fetches all history again</summary>
    [HttpPost("{id:long}/backfill")]
    public async Task<IActionResult> Backfill(long id, CancellationToken ct) =>
        await IsOwner(ct) ? await Queue(id, SyncKind.Backfill, false, ct) : Forbid();

    /// <summary>
    /// Google Play only: report files downloaded by hand (Play Console → Download reports → Financial, or the bucket),
    /// for when the service account doesn't have access yet. Stored as the bucket's own files, then rebuilt.
    /// </summary>
    [HttpPost("{id:long}/upload")]
    [RequestSizeLimit(512L * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 512L * 1024 * 1024)]
    public async Task<IActionResult> Upload(long id, [FromForm] List<IFormFile> files, CancellationToken ct)
    {
        if (!await IsOwner(ct))
        {
            return Forbid();
        }

        var connection = await db.Connections.SingleOrDefaultAsync(c => c.Id == id, ct);
        if (connection == null)
        {
            return NotFound();
        }

        if (connection.Provider != Provider.Google)
        {
            return ValidationProblem("Uploads are only for Google Play connections");
        }

        var google = connectors.OfType<GoogleConnector>().Single();
        var imported = new List<string>();
        var skipped = new List<string>();
        foreach (var file in files)
        {
            if (GoogleConnector.UploadTarget(file.FileName) == null)
            {
                skipped.Add(file.FileName);
                continue;
            }

            using var buffer = new MemoryStream();
            await file.CopyToAsync(buffer, ct);
            try
            {
                await google.ImportUploadAsync(connection.Id, file.FileName, buffer.ToArray(), ct);
                imported.Add(file.FileName);
            }
            catch (InvalidDataException)
            {
                skipped.Add(file.FileName);
            }
        }

        await db.SaveChangesAsync(ct);
        var queued = imported.Count > 0 && queue.Enqueue(new SyncRequest(tenant.OrgId!.Value, id, SyncKind.Manual, RebuildOnly: true));
        return Ok(new { imported, skipped, queued });
    }

    /// <summary>
    /// Apple only: adds an In-App Purchase key (App Store Server API), so the sync fetches each app subscription's
    /// full transaction history. The reports key stays as it is.
    /// </summary>
    [HttpPost("{id:long}/apple-history-key")]
    public async Task<ActionResult<ConnectionDto>> AppleHistoryKey(long id, AppleHistoryKeyRequest request, CancellationToken ct)
    {
        if (!await IsOwner(ct))
        {
            return Forbid();
        }

        var connection = await db.Connections.SingleOrDefaultAsync(c => c.Id == id, ct);
        if (connection == null)
        {
            return NotFound();
        }

        if (connection.Provider != Provider.Apple)
        {
            return ValidationProblem("In-App Purchase keys are only for App Store connections");
        }

        var current = protector.Unprotect<AppleCredentials>(connection.EncryptedCredentials);
        var updated = (current with
        {
            InAppKeyId = request.InAppKeyId, InAppPrivateKey = request.InAppPrivateKey, BundleId = request.BundleId
        }).Trimmed();
        if (updated.ValidateHistoryKey() is { } invalid)
        {
            return ValidationProblem(invalid);
        }

        var encrypted = protector.Protect(updated);
        if (await connectors.OfType<AppleConnector>().Single().TestHistoryKeyAsync(encrypted, ct) is { } testError)
        {
            return ValidationProblem(testError);
        }

        connection.EncryptedCredentials = encrypted;
        await db.SaveChangesAsync(ct);
        return ToDto(connection);
    }

    /// <summary>
    /// Apple only: the CSV of app subscriptions (store, token, user_id), which says whose transaction histories to
    /// fetch and links each subscription to its app user. Replaces the previous upload; then syncs.
    /// </summary>
    [HttpPost("{id:long}/user-links")]
    [RequestSizeLimit(64L * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 64L * 1024 * 1024)]
    public async Task<IActionResult> UserLinks(long id, IFormFile file, CancellationToken ct)
    {
        if (!await IsOwner(ct))
        {
            return Forbid();
        }

        var connection = await db.Connections.SingleOrDefaultAsync(c => c.Id == id, ct);
        if (connection == null)
        {
            return NotFound();
        }

        if (connection.Provider != Provider.Apple)
        {
            return ValidationProblem("user links are only for App Store connections");
        }

        using var reader = new StreamReader(file.OpenReadStream());
        int apple;
        try
        {
            apple = await connectors.OfType<AppleConnector>().Single().ImportUserLinksAsync(id, await reader.ReadToEndAsync(ct), ct);
        }
        catch (InvalidDataException e)
        {
            return ValidationProblem($"That file has no user links: {e.Message}");
        }

        await db.SaveChangesAsync(ct);
        var queued = queue.Enqueue(new SyncRequest(tenant.OrgId!.Value, id, SyncKind.Manual, RebuildOnly: false));
        return Ok(new { apple, queued });
    }

    /// <summary>Rebuilds the ledger and metrics from stored raw data, without fetching</summary>
    [HttpPost("{id:long}/rebuild")]
    public Task<IActionResult> Rebuild(long id, CancellationToken ct) => Queue(id, SyncKind.Manual, true, ct);

    private async Task<IActionResult> Queue(long id, SyncKind kind, bool rebuildOnly, CancellationToken ct)
    {
        var stopped = await db.Connections.Where(c => c.Id == id).Select(c => new { c.SyncStopped }).SingleOrDefaultAsync(ct);
        if (stopped == null)
        {
            return NotFound();
        }

        if (stopped.SyncStopped != null && !rebuildOnly)
        {
            return Conflict(new ProblemDetails { Title = "Syncing is stopped for this connection. Add an API key to start it again." });
        }

        var queued = queue.Enqueue(new SyncRequest(tenant.OrgId!.Value, id, kind, rebuildOnly));
        return Accepted(new { queued });
    }

    /// <summary>
    /// Stops syncing ChartMogul links for good, keeping the links already read, and wipes the API key: for once you've
    /// left ChartMogul. Saving a new key (PUT credentials) starts it again.
    /// </summary>
    [HttpPost("{id:long}/stop-sync")]
    public async Task<ActionResult<ConnectionDto>> StopSync(long id, CancellationToken ct)
    {
        if (!await IsOwner(ct))
        {
            return Forbid();
        }

        var connection = await db.Connections.SingleOrDefaultAsync(c => c.Id == id, ct);
        if (connection == null)
        {
            return NotFound();
        }

        if (connection.Provider != Provider.ChartMogul)
        {
            return ValidationProblem("Only ChartMogul links can be stopped: the other connections are where the numbers come from");
        }

        if (connection.BackfillCompleted == null)
        {
            return ValidationProblem("It hasn't read any links yet: let it sync once first, or remove it");
        }

        if (queue.IsPending(id))
        {
            return Conflict(new ProblemDetails { Title = "A sync for this connection is running. Try again when it finishes." });
        }

        connection.SyncStopped ??= DateTime.UtcNow;
        connection.EncryptedCredentials = protector.Protect(new ChartMogulCredentials(""));
        connection.Status = ConnectionStatus.Ready;
        connection.LastError = null;
        await db.SaveChangesAsync(ct);
        return await ToDtoAsync(connection, ct);
    }

    /// <summary>Removes the connection and everything imported from it, then rebuilds the metrics</summary>
    [HttpDelete("{id:long}")]
    public async Task<IActionResult> Delete(long id, CancellationToken ct)
    {
        if (!await IsOwner(ct))
        {
            return Forbid();
        }

        var connection = await db.Connections.SingleOrDefaultAsync(c => c.Id == id, ct);
        if (connection == null)
        {
            return NotFound();
        }

        if (queue.IsPending(id))
        {
            return Conflict(new ProblemDetails { Title = "A sync for this connection is running. Try again when it finishes." });
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Transactions.Where(t => t.ConnectionId == id).ExecuteDeleteAsync(ct);
        await db.Subscriptions.Where(s => s.ConnectionId == id).ExecuteDeleteAsync(ct);
        await db.Customers.Where(c => c.ConnectionId == id).ExecuteDeleteAsync(ct);
        await db.RawImports.Where(r => r.ConnectionId == id).ExecuteDeleteAsync(ct);
        await db.StoreEvents.Where(e => e.ConnectionId == id).ExecuteDeleteAsync(ct);
        db.Connections.Remove(connection);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        await HttpContext.RequestServices.GetRequiredService<AppCharts.Services.Metrics.MetricsRebuilder>().RebuildAsync(ct);
        return NoContent();
    }

    private (string? Encrypted, string? Error) Protect(Provider provider, JsonElement credentials)
    {
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        switch (provider)
        {
            case Provider.Stripe:
                var stripe = credentials.Deserialize<StripeCredentials>(options);
                if (string.IsNullOrWhiteSpace(stripe?.ApiKey))
                {
                    return (null, "Enter a Stripe API key");
                }

                if (!stripe.ApiKey.StartsWith("rk_", StringComparison.Ordinal))
                {
                    return (null, "Use a restricted key (rk_live_… or rk_test_…) with read-only access, not a secret key");
                }

                return (protector.Protect(stripe with { ApiKey = stripe.ApiKey.Trim() }), null);
            case Provider.Apple:
                var apple = credentials.Deserialize<AppleCredentials>(options);
                if (apple == null)
                {
                    return (null, "Enter the App Store Connect API key details");
                }

                apple = apple.Trimmed();
                var invalid = apple.Validate();
                return invalid != null ? (null, invalid) : (protector.Protect(apple), null);
            case Provider.Google:
                var google = credentials.Deserialize<GoogleCredentials>(options);
                if (google == null || string.IsNullOrWhiteSpace(google.ServiceAccountJson) || string.IsNullOrWhiteSpace(google.Bucket))
                {
                    return (null, "Enter the service account key and the reports bucket");
                }

                google = google.Trimmed();
                var googleError = google.Validate();
                return googleError != null ? (null, googleError) : (protector.Protect(google), null);
            case Provider.ChartMogul:
                var chartMogul = credentials.Deserialize<ChartMogulCredentials>(options);
                return string.IsNullOrWhiteSpace(chartMogul?.ApiKey)
                    ? (null, "Enter a ChartMogul API key")
                    : (protector.Protect(new ChartMogulCredentials(chartMogul.ApiKey.Trim())), null);
            case Provider.Backend:
                var backend = credentials.Deserialize<BackendCredentials>(options);
                if (backend == null || backend.FeedUrl == null || backend.Key == null)
                {
                    return (null, "Enter the feed's address and key");
                }

                backend = backend.Trimmed();
                var backendError = backend.Validate();
                return backendError != null ? (null, backendError) : (protector.Protect(backend), null);
            default:
                return (null, $"{provider} isn't supported yet");
        }
    }

    private ConnectionDto ToDto(Connection c) => ToDto(c, null);

    private ConnectionDto ToDto(Connection c, int? links) =>
        new(c.Id, c.Provider, c.Name, c.Status, c.Created, c.BackfillCompleted, c.LastSync, c.LastError, queue.IsPending(c.Id),
            DataFrom(c), c.Provider == Provider.Apple && protector.Unprotect<AppleCredentials>(c.EncryptedCredentials).HasHistoryKey,
            HistoryFetched(c), c.SyncStopped, links);

    private async Task<ConnectionDto> ToDtoAsync(Connection c, CancellationToken ct)
    {
        var links = await LinkCountsAsync([c.Id], ct);
        return ToDto(c, links.TryGetValue(c.Id, out var n) ? n : null);
    }

    /// <summary>How many Google orders each ChartMogul connection's latest links name a user for</summary>
    private async Task<Dictionary<long, int>> LinkCountsAsync(List<long> ids, CancellationToken ct)
    {
        var result = new Dictionary<long, int>();
        foreach (var id in ids)
        {
            var payload = await db.RawImports.AsNoTracking()
                .Where(r => r.ConnectionId == id && r.ObjectType == ChartMogulConnector.GoogleLinks)
                .OrderByDescending(r => r.Fetched).ThenByDescending(r => r.Id)
                .Select(r => r.Payload).FirstOrDefaultAsync(ct);
            result[id] = payload == null ? 0 : JsonSerializer.Deserialize<Dictionary<string, string>>(payload)?.Count ?? 0;
        }

        return result;
    }

    /// <summary>The first day a store's own data covers, where it doesn't keep everything (Apple: about a year)</summary>
    private static DateOnly? DataFrom(Connection c)
    {
        if (c.Provider != Provider.Apple)
        {
            return null;
        }

        var cursors = JsonSerializer.Deserialize<Dictionary<string, string>>(c.Cursors) ?? [];
        // With the transaction histories, the data goes back to each subscriber's first purchase
        return cursors.ContainsKey(AppleConnector.HistoryCursor) ? null : AppleConnector.Cursor(cursors, AppleConnector.EarliestCursor);
    }

    private static DateOnly? HistoryFetched(Connection c) =>
        c.Provider == Provider.Apple
            ? AppleConnector.Cursor(JsonSerializer.Deserialize<Dictionary<string, string>>(c.Cursors) ?? [], AppleConnector.HistoryCursor)
            : null;
}
