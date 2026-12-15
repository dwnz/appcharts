using System.Text.Json;
using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Services.Connectors;
using AppCharts.Services.Ledger;
using AppCharts.Services.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AppCharts.Services.Sync;

public record SyncRequest(long OrgId, long ConnectionId, SyncKind Kind, bool RebuildOnly = false);

/// <summary>What a run did, for the scheduler: App backend runs that found new notifications start store syncs</summary>
public record SyncOutcome(Provider Provider, bool Succeeded, int Changed);

/// <summary>Runs one sync: fetch raw, normalise, write the ledger, rebuild metrics. Each run gets its own scope and org.</summary>
public class SyncRunner(IServiceScopeFactory scopes, ILogger<SyncRunner> logger)
{
    public async Task<SyncOutcome?> RunAsync(SyncRequest request, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        sp.GetRequiredService<TenantContext>().Set(request.OrgId);
        var db = sp.GetRequiredService<AppDbContext>();

        var connection = await db.Connections.SingleOrDefaultAsync(c => c.Id == request.ConnectionId, ct);
        if (connection == null)
        {
            return null;
        }

        if (connection.SyncStopped != null && !request.RebuildOnly)
        {
            // Stopped for good: nothing to fetch with, and nothing should be
            return null;
        }

        var org = await db.Organizations.SingleAsync(o => o.Id == request.OrgId, ct);
        var connector = sp.GetServices<IConnector>().Single(c => c.Provider == connection.Provider);
        var backfill = request.Kind == SyncKind.Backfill || connection.BackfillCompleted == null;
        var run = new SyncRun
        {
            ConnectionId = connection.Id,
            Kind = backfill && !request.RebuildOnly ? SyncKind.Backfill : request.Kind,
            Status = SyncStatus.Running,
            Started = DateTime.UtcNow
        };
        db.SyncRuns.Add(run);
        if (backfill && !request.RebuildOnly)
        {
            connection.Status = ConnectionStatus.Backfilling;
        }

        await db.SaveChangesAsync(ct);

        // Each line goes to the console and to the run, which is saved at every checkpoint, so the sync log shows
        // a long backfill's progress while it runs
        var name = connection.Name;
        void Note(string message)
        {
            logger.LogInformation("{Connection}: {Message}", name, message);
            run.Log = run.Log.Length == 0 ? message : run.Log + "\n" + message;
        }

        var started = DateTime.UtcNow;
        Note(request.RebuildOnly ? "Rebuild started (no fetch)" : $"{run.Kind} sync started");
        try
        {
            if (!request.RebuildOnly)
            {
                var cursors = JsonSerializer.Deserialize<Dictionary<string, string>>(connection.Cursors) ?? [];
                FetchContext context = null!;
                context = new FetchContext
                {
                    Connection = connection,
                    Backfill = backfill,
                    Kind = request.Kind,
                    Cursors = cursors,
                    Note = Note,
                    Progress = m => logger.LogInformation("{Connection}: {Message}", name, m),
                    SaveCheckpointAsync = async () =>
                    {
                        // Saves the run too, so the sync log shows counts and lines while a backfill runs
                        connection.Cursors = JsonSerializer.Serialize(cursors);
                        run.Fetched = context.Fetched;
                        run.Changed = context.Changed;
                        await db.SaveChangesAsync(ct);
                    }
                };
                await connector.FetchAsync(context, ct);
                run.Fetched = context.Fetched;
                run.Changed = context.Changed;
                Note($"Fetched {context.Fetched} objects, {context.Changed} new or changed");
            }

            if (!connector.WritesLedger)
            {
                Finish();
                run.Finished = DateTime.UtcNow;
                if (run.Kind == SyncKind.Feed && run.Changed == 0)
                {
                    // Polled every few minutes: only runs that found something are kept in the sync log
                    db.SyncRuns.Remove(run);
                }

                await db.SaveChangesAsync(CancellationToken.None);
                return new SyncOutcome(connection.Provider, true, run.Changed);
            }

            Note("Normalising");
            await db.SaveChangesAsync(ct);
            var batch = await connector.NormalizeAsync(connection, ct);
            foreach (var warning in batch.Warnings.Take(50))
            {
                Note(warning);
            }

            if (batch.Warnings.Count > 50)
            {
                Note($"…and {batch.Warnings.Count - 50} more warnings");
            }

            var written = await sp.GetRequiredService<LedgerWriter>().WriteAsync(connection, org, batch, ct);
            Note($"Ledger: {written.Customers} customers, {written.Subscriptions} subscriptions, {written.Transactions} transactions, {written.Removed} removed");
            if (written.MissingFx > 0)
            {
                Note($"{written.MissingFx} transactions have no exchange rate yet and are left out of MRR" +
                     (written.MissingFxCurrencies is { Count: > 0 } c ? $" ({string.Join(", ", c)})" : ""));
            }

            Note("Rebuilding metrics");
            await db.SaveChangesAsync(ct);
            await sp.GetRequiredService<MetricsRebuilder>().RebuildAsync(ct);
            Finish();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "{Connection}: sync failed", name);
            var soFar = run.Log;
            db.ChangeTracker.Clear();
            db.Attach(run);
            db.Attach(connection);
            run.Log = soFar + "\nFailed: " + e.Message;
            run.Status = SyncStatus.Failed;
            run.Error = e.Message;
            if (!request.RebuildOnly || connection.BackfillCompleted == null)
            {
                connection.Status = ConnectionStatus.Error;
            }

            connection.LastError = e.Message;
        }

        run.Finished = DateTime.UtcNow;
        await db.SaveChangesAsync(CancellationToken.None);
        return new SyncOutcome(connection.Provider, run.Status == SyncStatus.Succeeded, run.Changed);

        void Finish()
        {
            Note($"Done in {DateTime.UtcNow - started:hh\\:mm\\:ss}");
            run.Status = SyncStatus.Succeeded;
            if (!request.RebuildOnly)
            {
                // A rebuild fetches nothing, so it doesn't change whether the data is complete or current
                if (backfill)
                {
                    connection.BackfillCompleted = DateTime.UtcNow;
                }

                connection.Status = ConnectionStatus.Ready;
                connection.LastSync = DateTime.UtcNow;
                connection.LastError = null;
            }
        }
    }
}
