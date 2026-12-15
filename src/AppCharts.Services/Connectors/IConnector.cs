using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Services.Ledger;

namespace AppCharts.Services.Connectors;

public class FetchContext
{
    public required Connection Connection { get; init; }
    public required bool Backfill { get; init; }

    /// <summary>Why the sync runs. Feed: The app backend reported new store notifications, so fetch only what they touch.</summary>
    public SyncKind Kind { get; init; } = SyncKind.Daily;

    /// <summary>Provider-specific checkpoints, saved back to the connection as the fetch goes</summary>
    public required Dictionary<string, string> Cursors { get; init; }

    public required Func<Task> SaveCheckpointAsync { get; init; }
    public int Fetched { get; set; }
    public int Changed { get; set; }

    /// <summary>A line for the run's log (and the console)</summary>
    public required Action<string> Note { get; init; }

    /// <summary>Progress for the console only, too chatty for the run's log</summary>
    public Action<string> Progress { get; init; } = _ => { };
}

/// <summary>
/// A data source. Fetch writes raw objects to <c>rawimports</c>; Normalize rebuilds customers, subscriptions and
/// transactions from the latest raw versions, so fixing a normaliser bug only needs a rebuild, not a re-download.
/// </summary>
public interface IConnector
{
    Provider Provider { get; }

    /// <summary>False for a source that only feeds the others (the app backend): no normalising, ledger or metrics rebuild</summary>
    bool WritesLedger => true;

    /// <summary>Checks the credentials work, without fetching data. Returns an error message, or null.</summary>
    Task<string?> TestAsync(string encryptedCredentials, CancellationToken ct);

    Task FetchAsync(FetchContext context, CancellationToken ct);

    Task<NormalizedBatch> NormalizeAsync(Connection connection, CancellationToken ct);
}
