using System.Globalization;
using System.Net;
using System.Text.Json;
using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Services.Connectors.Backend;
using AppCharts.Services.Ledger;
using AppCharts.Services.Security;
using AppCharts.Services.Sync;

namespace AppCharts.Services.Connectors.Apple;

/// <summary>
/// Pulls Apple's daily detailed Subscriber reports, one request per Pacific Time day.
///
/// Apple keeps daily reports for 365 days (older days answer 410 Gone), so the backfill asks for the last 366 days and
/// records the earliest report it got (<see cref="EarliestCursor"/>). Daily runs fetch again the last week, since a day's report can land
/// late, and fill any gap since the last run.
/// </summary>
public class AppleConnector(CredentialProtector protector, RawStore raw, IHttpClientFactory httpFactory, TimeProvider clock,
    BackendFeed feed) : IConnector
{
    public const string EarliestCursor = "earliestReport";
    public const string LatestCursor = "latestReport";
    public const string HistoryCursor = "historyFetched";

    /// <summary>The newest app backend notification whose purchase has been fetched (UTC, round-trip format)</summary>
    public const string FeedCursor = "feedFetchedThrough";
    private const int HistoryParallel = 4;
    private const int HistoryRefreshDays = 60;

    /// <summary>A well-formed id no purchase has, so Apple answers "not found" once it accepts the key</summary>
    private const string TestTransactionId = "100000000000000";
    private const int BackfillDays = 366;
    private const int RefetchDays = 7;

    public Provider Provider => Provider.Apple;

    private AppleReportsClient Client(string encrypted) =>
        new(httpFactory.CreateClient("apple"), protector.Unprotect<AppleCredentials>(encrypted), clock);

    public async Task<string?> TestAsync(string encryptedCredentials, CancellationToken ct)
    {
        try
        {
            // Any recent day: a report or "no report for that day" both prove the key and vendor number work
            var day = AppleNormalizer.PacificToday(clock.GetUtcNow().UtcDateTime).AddDays(-3);
            await Client(encryptedCredentials).SubscriberReportAsync(day, ct);
            return null;
        }
        catch (AppleApiException e) when (e.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return $"Apple refused the key ({e.Error}). Check the issuer ID and key ID, and that the key has the Sales or Finance role.";
        }
        catch (AppleApiException e)
        {
            return $"Apple refused the request: {e.Error}. Check the vendor number.";
        }
        catch (HttpRequestException e)
        {
            return $"Couldn't reach App Store Connect: {e.Message}";
        }
    }

    /// <summary>
    /// Checks the In-App Purchase key by asking for the history of an id Apple won't know: 404 (or 400 for the id) means Apple accepted the key; 401 means it didn't
    /// </summary>
    public async Task<string?> TestHistoryKeyAsync(string encryptedCredentials, CancellationToken ct)
    {
        var credentials = protector.Unprotect<AppleCredentials>(encryptedCredentials);
        try
        {
            await new AppleServerClient(httpFactory.CreateClient("apple"), credentials, clock).HistoryAsync(TestTransactionId, ct);
            return null;
        }
        catch (AppleApiException e) when (e.Status == HttpStatusCode.BadRequest)
        {
            // Apple checks the token before the id, so "invalid transaction id" also means the key was accepted
            return null;
        }
        catch (AppleApiException e) when (e.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return "Apple refused the In-App Purchase key. Check the key ID, the .p8 file and the bundle ID (the issuer ID is the same as for the reports key).";
        }
        catch (AppleApiException e)
        {
            return $"Apple refused the request: {e.Error}";
        }
        catch (HttpRequestException e)
        {
            return $"Couldn't reach the App Store Server API: {e.Message}";
        }
    }

    /// <summary>Stores the user links CSV (store, token, user_id) for the history fetch and linking</summary>
    public async Task<int> ImportUserLinksAsync(long connectionId, string csv, CancellationToken ct)
    {
        var ids = AppleHistoryNormalizer.ParseUserLinks(csv);
        if (ids.Count == 0)
        {
            throw new InvalidDataException("No rows with store, token and user_id columns");
        }

        await raw.SaveAsync(connectionId, AppleHistoryNormalizer.UserLinks, "csv", JsonSerializer.Serialize(csv), ct);
        return ids.Count(i => i.Store == "apple");
    }

    public async Task FetchAsync(FetchContext context, CancellationToken ct)
    {
        var credentials = protector.Unprotect<AppleCredentials>(context.Connection.EncryptedCredentials);
        if (context.Kind == SyncKind.Feed && !context.Backfill)
        {
            // The app backend reported new notifications: fetch just those purchases, so they're confirmed in minutes
            if (credentials.HasHistoryKey)
            {
                await FetchFeedHistoriesAsync(context, credentials, ct);
            }

            return;
        }

        await FetchReportsAsync(context, ct);
        if (credentials.HasHistoryKey)
        {
            await FetchHistoriesAsync(context, credentials, ct);
        }
    }

    /// <summary>
    /// The histories of the purchases named in app backend notifications since the last time, and of any in the pending
    /// window whose transaction still isn't in its stored history (Apple can take a moment to list it).
    /// </summary>
    private async Task FetchFeedHistoriesAsync(FetchContext context, AppleCredentials credentials, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var through = context.Cursors.TryGetValue(FeedCursor, out var c) &&
                      DateTime.TryParse(c, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t)
            ? t.ToUniversalTime()
            : now - BackendFeed.PendingWindow;
        var events = (await feed.SinceAsync(Provider.Apple, now - BackendFeed.PendingWindow, ct))
            .Where(e => e.Token != null && IsTransactionId(e.Token) && !IsSandbox(e)).ToList();
        if (events.Count == 0)
        {
            return;
        }

        var stored = (await raw.LatestWithIdsAsync(context.Connection.Id, AppleHistoryNormalizer.TransactionHistory, ct))
            .ToDictionary(r => r.ExternalId, r => r.Payload);
        var due = events
            .Where(e => e.Received > through ||
                        (e.TransactionId != null && !(stored.TryGetValue(e.Token!, out var h) && h.Contains($"\"{e.TransactionId}\"", StringComparison.Ordinal))))
            .Select(e => e.Token!).Distinct().ToList();
        if (due.Count > 0)
        {
            context.Note($"Fetching Apple transaction histories for {due.Count} purchases in new app backend notifications");
            await FetchTokensAsync(context, credentials, due, ct);
        }

        context.Cursors[FeedCursor] = events.Max(e => e.Received).ToString("O", CultureInfo.InvariantCulture);
        await context.SaveCheckpointAsync();
    }

    private async Task<List<UserLink>> UserLinksAsync(long connectionId, CancellationToken ct)
    {
        var stored = await raw.LatestWithIdsAsync(connectionId, AppleHistoryNormalizer.UserLinks, ct);
        return stored.Count == 0
            ? []
            : AppleHistoryNormalizer.ParseUserLinks(JsonSerializer.Deserialize<string>(stored[0].Payload) ?? "");
    }

    /// <summary>
    /// The transaction history of every Apple subscription your app knows. The first time (and on a backfill) all of
    /// them; after that only those that were active in the last <see cref="HistoryRefreshDays"/> days, or are new.
    /// </summary>
    private async Task FetchHistoriesAsync(FetchContext context, AppleCredentials credentials, CancellationToken ct)
    {
        // Purchases the app backend has had notifications for too: a new subscriber isn't in an older ids export
        var all = (await UserLinksAsync(context.Connection.Id, ct)).Where(i => i.Store == "apple")
            .Select(i => i.Token)
            .Concat(await feed.TokensAsync(Provider.Apple, ct))
            .Distinct().ToList();
        // Apple transaction ids are digits; an app may also have placeholders such as PENDING. Retired rows ("-DELETED-…")
        // come without the suffix, so their purchase's history is fetched too.
        var tokens = all.Where(IsTransactionId).ToList();
        if (all.Count > tokens.Count)
        {
            var examples = string.Join(", ", all.Where(t => !IsTransactionId(t)).Take(3).Select(t => t.Length > 20 ? t[..20] + "…" : t));
            context.Note($"Apple: skipping {all.Count - tokens.Count} app tokens that aren't transaction ids (such as {examples})");
        }

        if (tokens.Count == 0)
        {
            context.Note("Apple: In-App Purchase key set, but no user links uploaded yet, so using the Subscriber reports only");
            return;
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var full = context.Backfill || !context.Cursors.ContainsKey(HistoryCursor);
        var stored = (await raw.LatestWithIdsAsync(context.Connection.Id, AppleHistoryNormalizer.TransactionHistory, ct))
            .ToDictionary(r => r.ExternalId, r => r.Payload);
        var due = full
            ? tokens
            : tokens.Where(t => !stored.TryGetValue(t, out var h) ||
                                AppleHistoryNormalizer.LatestExpiry(h) is { } e && e >= now.AddDays(-HistoryRefreshDays)).ToList();
        context.Note($"Fetching Apple transaction histories for {due.Count} of {tokens.Count} app subscriptions" +
                     (full ? "" : $" (new, or active in the last {HistoryRefreshDays} days)"));

        await FetchTokensAsync(context, credentials, due, ct);
        context.Cursors[HistoryCursor] = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await context.SaveCheckpointAsync();
    }

    /// <summary>Fetches and stores the transaction history of each purchase</summary>
    private async Task FetchTokensAsync(FetchContext context, AppleCredentials credentials, List<string> due, CancellationToken ct)
    {
        var client = new AppleServerClient(httpFactory.CreateClient("apple"), credentials, clock);
        int done = 0, notFound = 0, invalid = 0;
        foreach (var chunk in due.Chunk(HistoryParallel * 5))
        {
            using var gate = new SemaphoreSlim(HistoryParallel);
            var results = await Task.WhenAll(chunk.Select(async token =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    return (token, await client.HistoryAsync(token, ct));
                }
                finally
                {
                    gate.Release();
                }
            }));

            foreach (var (token, (result, transactions)) in results)
            {
                // Stored empty, so daily runs don't ask again
                if (result == HistoryResult.NotFound)
                {
                    notFound++; // a sandbox purchase, most likely
                }
                else if (result == HistoryResult.Invalid)
                {
                    invalid++;
                }

                if (await raw.SaveAsync(context.Connection.Id, AppleHistoryNormalizer.TransactionHistory, token,
                        JsonSerializer.Serialize(transactions), ct))
                {
                    context.Changed++;
                }

                context.Fetched++;
            }

            done += chunk.Length;
            if (done % 100 < chunk.Length)
            {
                context.Progress($"Apple: {done} of {due.Count} histories");
                await context.SaveCheckpointAsync();
            }
        }

        context.Note($"Apple: {done - notFound - invalid} transaction histories" +
                     (notFound > 0 ? $", {notFound} ids Apple doesn't know (sandbox or TestFlight purchases)" : "") +
                     (invalid > 0 ? $", {invalid} Apple says aren't transaction ids" : ""));
    }

    private static bool IsSandbox(StoreEvent e) =>
        e.Detail.Contains("\"environment\":\"Sandbox\"", StringComparison.Ordinal);

    public static bool IsTransactionId(string token) => token.Length is > 0 and <= 30 && token.All(char.IsAsciiDigit);

    private async Task FetchReportsAsync(FetchContext context, CancellationToken ct)
    {
        var client = Client(context.Connection.EncryptedCredentials);
        var yesterday = AppleNormalizer.PacificToday(clock.GetUtcNow().UtcDateTime).AddDays(-1);
        var latest = Cursor(context.Cursors, LatestCursor);
        var earliest = Cursor(context.Cursors, EarliestCursor);

        var recent = yesterday.AddDays(-RefetchDays);
        var from = context.Backfill || latest == null
            ? yesterday.AddDays(-BackfillDays)
            : latest.Value.AddDays(-RefetchDays) is var gap && gap < recent ? gap : recent;
        context.Note($"Fetching Apple Subscriber reports {from:yyyy-MM-dd} to {yesterday:yyyy-MM-dd} (Pacific Time)");

        int found = 0, none = 0, tooOld = 0;
        for (var day = from; day <= yesterday; day = day.AddDays(1))
        {
            ReportResult result;
            string? text;
            try
            {
                (result, text) = await client.SubscriberReportAsync(day, ct);
            }
            catch (AppleApiException e) when (e.Status == HttpStatusCode.BadRequest && day < yesterday.AddDays(-300))
            {
                // In case Apple answers an old date with a validation error rather than 410
                tooOld++;
                continue;
            }

            if (result == ReportResult.Expired)
            {
                tooOld++;
            }
            else if (result == ReportResult.Found)
            {
                found++;
                if (await raw.SaveAsync(context.Connection.Id, AppleNormalizer.SubscriberReport, day.ToString("yyyy-MM-dd"),
                        JsonSerializer.Serialize(text), ct))
                {
                    context.Changed++;
                }

                context.Fetched++;
                if (earliest == null || day < earliest)
                {
                    earliest = day;
                }

                if (latest == null || day > latest)
                {
                    latest = day;
                }
            }
            else
            {
                none++;
            }

            if ((found + none + tooOld) % 30 == 0)
            {
                context.Progress($"Apple: up to {day:yyyy-MM-dd}, {found} reports so far");
                Save(context.Cursors, earliest, latest);
                await context.SaveCheckpointAsync();
            }
        }

        context.Note($"Apple: {found} daily reports, {none} days with none" + (tooOld > 0 ? $", {tooOld} days older than Apple keeps" : ""));
        if (earliest != null)
        {
            context.Note($"Apple reports start {earliest:yyyy-MM-dd}");
        }

        Save(context.Cursors, earliest, latest);
        await context.SaveCheckpointAsync();
    }

    /// <summary>
    /// From the transaction histories when there are any (full history, linked to app users), with the Subscriber
    /// reports only for net payout ratios. Otherwise from the Subscriber reports alone.
    /// </summary>
    public async Task<NormalizedBatch> NormalizeAsync(Connection connection, CancellationToken ct)
    {
        var stored = await raw.LatestWithIdsAsync(connection.Id, AppleNormalizer.SubscriberReport, ct);
        var reports = stored.Select(r => (DateOnly.ParseExact(r.ExternalId, "yyyy-MM-dd", CultureInfo.InvariantCulture),
            JsonSerializer.Deserialize<string>(r.Payload) ?? "")).ToList();
        var cursors = JsonSerializer.Deserialize<Dictionary<string, string>>(connection.Cursors) ?? [];
        var latest = Cursor(cursors, LatestCursor) ?? (reports.Count > 0 ? reports.Max(r => r.Item1) : DateOnly.MinValue);
        var fromReports = AppleNormalizer.Normalize(reports, latest);

        var histories = (await raw.LatestWithIdsAsync(connection.Id, AppleHistoryNormalizer.TransactionHistory, ct))
            .Where(h => h.Payload.Length > 2).ToList();
        if (histories.Count == 0)
        {
            return fromReports;
        }

        // Transactions in the app backend's recent notifications that the histories don't have yet count as pending
        var now = clock.GetUtcNow().UtcDateTime;
        var recent = await feed.SinceAsync(Provider.Apple, now - BackendFeed.PendingWindow, ct);
        var (pendingHistory, pendingIds) = AppleHistoryNormalizer.PendingHistory(histories.Select(h => h.Payload), recent.Select(e => e.Detail));
        if (pendingHistory != null)
        {
            histories.Add((AppleHistoryNormalizer.PendingToken, pendingHistory));
        }

        var links = BackendFeed.WithEventUsers(await UserLinksAsync(connection.Id, ct), await feed.EventUserLinksAsync(ct));
        var users = AppleHistoryNormalizer.UserByToken(links.Where(i => i.Store == "apple"));
        var linked = AppleHistoryNormalizer.LinkUsers(histories, users);
        foreach (var e in recent.Where(e => e.Token != null && !linked.ContainsKey(e.Token)))
        {
            // A purchase in the ids export with no history yet: link it by its own id
            if (users.TryGetValue(e.Token!, out var user))
            {
                linked[e.Token!] = user;
            }
        }
        var batch = AppleHistoryNormalizer.Normalize(histories.Select(h => h.Payload), linked, AppleNormalizer.NetRatios(reports), now);
        AppleHistoryNormalizer.MarkPending(batch, pendingIds);
        RenewalSettings.Apply(batch, await feed.RenewalOffAsync(Provider.Apple, ct));

        // Subscribers who never signed in to your app have no id there, so they're only in the reports
        var activeHistory = batch.Subscriptions.Count(s => s.Status == SubscriptionStatus.Active);
        var activeReports = fromReports.Subscriptions.Count(s => s.Status == SubscriptionStatus.Active);
        if (reports.Count > 0 && activeHistory < activeReports * 0.98)
        {
            batch.Warnings.Add($"Apple: the histories show {activeHistory} active subscriptions and the Subscriber reports {activeReports}. " +
                               "The difference is likely subscribers missing from the user links: upload a newer export.");
        }

        return batch;
    }

    public static DateOnly? Cursor(Dictionary<string, string> cursors, string name) =>
        cursors.TryGetValue(name, out var s) && DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d
            : null;

    private static void Save(Dictionary<string, string> cursors, DateOnly? earliest, DateOnly? latest)
    {
        if (earliest != null)
        {
            cursors[EarliestCursor] = earliest.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        if (latest != null)
        {
            cursors[LatestCursor] = latest.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
    }
}
