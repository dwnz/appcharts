using System.Threading.Channels;
using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Services.Metrics;
using AppCharts.Services.Sync;
using Microsoft.EntityFrameworkCore;

namespace AppCharts.Web.Jobs;

public interface ISyncQueue
{
    /// <returns>False when the same request is already waiting</returns>
    bool Enqueue(SyncRequest request);

    bool IsPending(long connectionId);
}

/// <summary>
/// Runs syncs one at a time: requests from the UI, a backfill for each new connection, and a daily sync per connection
/// (unless the app syncs manually only) once the org's local time passes its daily sync hour (set per app; otherwise Sync:DailyHourLocal, default 7am, after
/// Apple's and Google's daily reports land).
/// Connections left mid-backfill by a restart are picked up again. An app backend connection's feed is read every few
/// minutes (Sync:FeedMinutes, default 5); when it has new store notifications, the Apple connections fetch the
/// purchases they name and the Google connections rebuild, so the sales count as pending straight away.
/// </summary>
public class SyncScheduler(IServiceScopeFactory scopes, SyncRunner runner, IConfiguration config, TimeProvider clock,
    ILogger<SyncScheduler> logger) : BackgroundService, ISyncQueue
{
    private readonly Channel<SyncRequest> queue = Channel.CreateUnbounded<SyncRequest>();
    private readonly HashSet<long> pending = [];

    // Rebuilds asked for while a sync for the connection is queued or running (new uploads, say): run after it
    private readonly Dictionary<long, SyncRequest> followUps = [];
    private readonly Lock gate = new();
    private readonly Dictionary<long, DateTime> lastFeedPoll = [];

    public bool Enqueue(SyncRequest request)
    {
        lock (gate)
        {
            if (!pending.Add(request.ConnectionId))
            {
                if (request.RebuildOnly)
                {
                    followUps[request.ConnectionId] = request;
                    logger.LogInformation("Connection {ConnectionId}: rebuild queued to run after the current sync", request.ConnectionId);
                    return true;
                }

                logger.LogInformation("Connection {ConnectionId}: a sync is already queued or running", request.ConnectionId);
                return false;
            }
        }

        // The app backend's feed is polled every few minutes: too often for the log
        logger.Log(request.Kind == SyncKind.Feed ? LogLevel.Debug : LogLevel.Information,
            "Connection {ConnectionId}: queued {Kind}{Rebuild}", request.ConnectionId, request.Kind,
            request.RebuildOnly ? " (rebuild only)" : "");
        queue.Writer.TryWrite(request);
        return true;
    }

    public bool IsPending(long connectionId)
    {
        lock (gate)
        {
            return pending.Contains(connectionId);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Sync scheduler started: daily syncs after {Hour}:00 in each org's time zone, unless the app sets its own hour",
            config.GetValue("Sync:DailyHourLocal", 7));
        var worker = Task.Run(() => WorkAsync(stoppingToken), stoppingToken);
        var resumed = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await QueueDueAsync(resumeInterrupted: !resumed, stoppingToken);
                resumed = true;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Checking for due syncs failed");
            }

            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }

        await worker;
    }

    private async Task WorkAsync(CancellationToken ct)
    {
        await foreach (var request in queue.Reader.ReadAllAsync(ct))
        {
            try
            {
                var outcome = await runner.RunAsync(request, ct);
                if (outcome is { Provider: Provider.Backend, Succeeded: true, Changed: > 0 })
                {
                    await QueueFeedFollowUpsAsync(request.OrgId, ct);
                }
                else if (outcome is { Provider: Provider.ChartMogul, Succeeded: true, Changed: > 0 })
                {
                    await QueueFeedFollowUpsAsync(request.OrgId, ct, googleOnly: true);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Sync {@Request} failed", request);
            }
            finally
            {
                SyncRequest? next;
                lock (gate)
                {
                    pending.Remove(request.ConnectionId);
                    followUps.Remove(request.ConnectionId, out next);
                }

                if (next != null)
                {
                    Enqueue(next);
                }
            }
        }
    }

    /// <summary>New store notifications from the app backend: Apple fetches the purchases they name, Google rebuilds</summary>
    private async Task QueueFeedFollowUpsAsync(long orgId, CancellationToken ct, bool googleOnly = false)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Set(orgId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stores = await db.Connections.AsNoTracking()
            .Where(c => ((c.Provider == Provider.Apple && !googleOnly) || c.Provider == Provider.Google) && c.BackfillCompleted != null)
            .Select(c => new { c.Id, c.Provider }).ToListAsync(ct);
        foreach (var c in stores)
        {
            Enqueue(new SyncRequest(orgId, c.Id, SyncKind.Feed, RebuildOnly: c.Provider == Provider.Google));
        }
    }

    private async Task QueueDueAsync(bool resumeInterrupted, CancellationToken ct)
    {
        var defaultHour = config.GetValue("Sync:DailyHourLocal", 7);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var orgs = await db.Organizations.AsNoTracking().ToListAsync(ct);

        foreach (var org in orgs)
        {
            // A fresh scope per org, so the tenant filter is set for exactly that org
            await using var orgScope = scopes.CreateAsyncScope();
            orgScope.ServiceProvider.GetRequiredService<TenantContext>().Set(org.Id);
            var orgDb = orgScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var tz = TimeZoneInfo.FindSystemTimeZoneById(org.TimeZone);
            var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(clock.GetUtcNow().UtcDateTime, tz);
            var today = DateOnly.FromDateTime(nowLocal);
            var dailyHour = org.DailySyncHour ?? defaultHour;

            if (resumeInterrupted)
            {
                // Runs cut off by a restart: nothing is running yet, so any "running" row is stale
                await orgDb.SyncRuns.Where(r => r.Status == SyncStatus.Running)
                    .ExecuteUpdateAsync(u => u
                        .SetProperty(r => r.Status, SyncStatus.Failed)
                        .SetProperty(r => r.Error, "Interrupted by a restart")
                        .SetProperty(r => r.Finished, clock.GetUtcNow().UtcDateTime), ct);
            }

            var connections = await orgDb.Connections.AsNoTracking().ToListAsync(ct);

            // One automatic attempt per day: a failure isn't retried every minute. Manual syncs and rebuilds
            // don't count, so they never stand in for the daily sync.
            var lastRuns = await orgDb.SyncRuns.AsNoTracking()
                .Where(r => r.ConnectionId != null && (r.Kind == SyncKind.Daily || r.Kind == SyncKind.Backfill))
                .GroupBy(r => r.ConnectionId!.Value)
                .Select(g => new { ConnectionId = g.Key, Started = g.Max(r => r.Started) })
                .ToDictionaryAsync(r => r.ConnectionId, r => r.Started, ct);
            foreach (var c in connections)
            {
                var lastRunLocal = lastRuns.TryGetValue(c.Id, out var started) ? MetricsEngine.LocalDate(started, tz) : (DateOnly?)null;
                switch (Due(org.AutoSync, c, lastRunLocal, today, nowLocal.Hour, dailyHour, resumeInterrupted))
                {
                    case SyncKind.Feed:
                        // Read every few minutes
                        var now = clock.GetUtcNow().UtcDateTime;
                        var every = TimeSpan.FromMinutes(Math.Max(1, config.GetValue("Sync:FeedMinutes", 5)));
                        if (!lastFeedPoll.TryGetValue(c.Id, out var polled) || now - polled >= every)
                        {
                            lastFeedPoll[c.Id] = now;
                            Enqueue(new SyncRequest(org.Id, c.Id, SyncKind.Feed));
                        }

                        break;
                    case { } kind:
                        Enqueue(new SyncRequest(org.Id, c.Id, kind));
                        break;
                }
            }
        }
    }

    /// <summary>
    /// What the scheduler should run for a connection now, if anything: its first import (or one interrupted by a
    /// restart, or a failed one once a day), a read of the app backend feed (every few minutes; the caller times it),
    /// or the daily sync. An app set to manual sync only gets nothing but first imports.
    /// </summary>
    /// <param name="lastRunLocal">The day of the connection's last daily sync or backfill, in the app's time zone</param>
    public static SyncKind? Due(bool autoSync, Connection c, DateOnly? lastRunLocal, DateOnly today, int hour, int dailyHour,
        bool resumeInterrupted)
    {
        if (c.SyncStopped != null)
        {
            return null;
        }

        if (c.BackfillCompleted == null)
        {
            // New, interrupted by a restart, or failed: a failed backfill is retried once a day (only when the app
            // syncs on its own; a new connection's first import runs either way)
            return c.Status == ConnectionStatus.New ||
                   (resumeInterrupted && c.Status == ConnectionStatus.Backfilling) ||
                   (autoSync && c.Status == ConnectionStatus.Error && lastRunLocal != today && hour >= dailyHour)
                ? SyncKind.Backfill
                : null;
        }

        // Manual sync only: nothing else runs until someone clicks Sync now
        if (!autoSync)
        {
            return null;
        }

        if (c.Provider == Provider.Backend)
        {
            return SyncKind.Feed;
        }

        return hour >= dailyHour && lastRunLocal != today ? SyncKind.Daily : null;
    }
}
