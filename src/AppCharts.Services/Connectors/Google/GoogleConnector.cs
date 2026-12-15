using System.Globalization;
using System.Net;
using System.Text.Json;
using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Services.Connectors.Backend;
using AppCharts.Services.Ledger;
using AppCharts.Services.Security;
using AppCharts.Services.Sync;

namespace AppCharts.Services.Connectors.Google;

/// <summary>
/// Pulls Google Play's monthly financial reports from the Play reports bucket: estimated sales
/// (<c>sales/salesreport_YYYYMM.zip</c>, updated daily) and earnings (<c>earnings/earnings_YYYYMM_….zip</c>, after each
/// month ends). They go back to the account's start, so the backfill gets all history. Each run downloads only the
/// files whose Cloud Storage generation changed. Base plans (billing periods) come from the Play Developer API.
/// </summary>
public class GoogleConnector(CredentialProtector protector, RawStore raw, IHttpClientFactory httpFactory, TimeProvider clock,
    BackendFeed feed) : IConnector
{
    public const string AsOfCursor = "salesUpdated";
    private const string GenerationPrefix = "gen:";

    public Provider Provider => Provider.Google;

    private GooglePlayClient Client(string encrypted) =>
        new(httpFactory.CreateClient("google"), protector.Unprotect<GoogleCredentials>(encrypted));

    public async Task<string?> TestAsync(string encryptedCredentials, CancellationToken ct)
    {
        var creds = protector.Unprotect<GoogleCredentials>(encryptedCredentials);
        try
        {
            var found = await Client(encryptedCredentials).ListAsync("sales/", ct, max: 1);
            return found.Count == 0
                ? "The bucket has no sales reports yet. Check it's the bucket from Download reports → Financial."
                : null;
        }
        catch (GoogleApiException e) when (e.Status is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.NotFound)
        {
            return $"Google refused access to the reports bucket ({e.Message}). In Play Console → Users and permissions, invite " +
                   $"{creds.ClientEmail()} with \"View financial data\" (it can take up to a day to apply).";
        }
        catch (Exception e) when (e is HttpRequestException or global::Google.Apis.Auth.OAuth2.Responses.TokenResponseException)
        {
            return $"Couldn't sign in to Google with the service account: {e.Message}";
        }
    }

    public async Task FetchAsync(FetchContext context, CancellationToken ct)
    {
        var client = Client(context.Connection.EncryptedCredentials);
        var connectionId = context.Connection.Id;
        context.Note("Listing Google Play reports");

        var objects = new List<(string Type, GcsObject Object)>();
        try
        {
            objects.AddRange((await client.ListAsync("sales/", ct)).Select(o => (GoogleNormalizer.SalesReport, o)));
            objects.AddRange((await client.ListAsync("earnings/", ct)).Select(o => (GoogleNormalizer.EarningsReport, o)));
        }
        catch (GoogleApiException e) when (e.Status is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.NotFound)
        {
            var email = protector.Unprotect<GoogleCredentials>(context.Connection.EncryptedCredentials).ClientEmail();
            var help = $"In Play Console → Users and permissions, invite {email} with account permissions \"View app information " +
                       "and download bulk reports\" and \"View financial data\". It can take up to a day to apply.";
            if ((await raw.LatestWithIdsAsync(connectionId, GoogleNormalizer.SalesReport, ct)).Count == 0)
            {
                throw new InvalidOperationException($"Google refused access to the reports bucket: {e.Message} {help} " +
                                                    "Until then, you can upload the report files on the connection.");
            }

            context.Note($"Google: no access to the reports bucket yet ({e.Message}). Using the uploaded reports. {help}");
        }

        objects = objects.Where(o => o.Object.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                                     o.Object.Name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)).ToList();

        int downloaded = 0, skipped = 0;
        string? header = null;
        foreach (var (type, obj) in objects.OrderBy(o => o.Object.Name))
        {
            var key = GenerationPrefix + obj.Name;
            if (!context.Backfill && context.Cursors.TryGetValue(key, out var seen) && seen == obj.Generation)
            {
                skipped++;
                continue;
            }

            var csvs = await client.DownloadCsvAsync(obj.Name, ct);
            for (var i = 0; i < csvs.Count; i++)
            {
                var id = csvs.Count == 1 ? obj.Name : $"{obj.Name}#{i}";
                if (await raw.SaveAsync(connectionId, type, id, JsonSerializer.Serialize(csvs[i]), ct))
                {
                    context.Changed++;
                }

                context.Fetched++;
                if (type == GoogleNormalizer.SalesReport && header == null)
                {
                    header = csvs[i].Split('\n', 2)[0].Trim();
                }
            }

            context.Cursors[key] = obj.Generation;
            if (++downloaded % 10 == 0)
            {
                context.Progress($"Google: {downloaded} report files downloaded");
                await context.SaveCheckpointAsync();
            }
        }

        var sales = objects.Where(o => o.Type == GoogleNormalizer.SalesReport).ToList();
        if (sales.Count > 0)
        {
            context.Cursors[AsOfCursor] = sales.Max(o => o.Object.Updated).ToString("O", CultureInfo.InvariantCulture);
        }

        context.Note($"Google: {objects.Count(o => o.Type == GoogleNormalizer.SalesReport)} sales and " +
                     $"{objects.Count(o => o.Type == GoogleNormalizer.EarningsReport)} earnings files; {downloaded} downloaded, {skipped} unchanged");
        if (header != null)
        {
            context.Note($"Google sales report columns: {header}");
        }

        await context.SaveCheckpointAsync();

        // Base plans, for billing periods. Optional: without it, periods come from the gaps between renewals.
        var stored = await raw.LatestWithIdsAsync(connectionId, GoogleNormalizer.SalesReport, ct);
        var package = GoogleNormalizer.PackageName(stored.OrderByDescending(s => s.ExternalId)
            .Select(s => JsonSerializer.Deserialize<string>(s.Payload) ?? ""));
        if (package == null)
        {
            return;
        }

        try
        {
            var products = await client.SubscriptionProductsAsync(package, ct);
            await raw.SaveAsync(connectionId, GoogleNormalizer.Products, package, products, ct);
            context.Note($"Google: read base plans for {package}");
        }
        catch (GoogleApiException e)
        {
            context.Note($"Google: couldn't read base plans for {package} ({e.Message}); billing periods come from renewal gaps. " +
                         "Give the service account \"View app information\" in Play Console to fix.");
        }

        await context.SaveCheckpointAsync();
    }

    private static readonly System.Text.RegularExpressions.Regex ReportName = new(
        @"^(?<name>(?<kind>salesreport|earnings)_\d{6}[A-Za-z0-9_\-]*?)(?:\s*\(\d+\))?\.(?:zip|csv)$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// The bucket object an uploaded report file stands for (salesreport_202601.zip → sales/salesreport_202601.zip), so
    /// when the bucket sync starts working it replaces the upload rather than counting it twice. Null if it isn't one.
    /// </summary>
    public static (string Type, string ObjectName)? UploadTarget(string fileName)
    {
        var m = ReportName.Match(fileName.Split('/', '\\')[^1].Trim());
        if (!m.Success)
        {
            return null;
        }

        var name = m.Groups["name"].Value;
        return m.Groups["kind"].Value.Equals("salesreport", StringComparison.OrdinalIgnoreCase)
            ? (GoogleNormalizer.SalesReport, $"sales/{name}.zip")
            : (GoogleNormalizer.EarningsReport, $"earnings/{name}.zip");
    }

    /// <summary>Stores an uploaded report (zip or CSV) as if it came from the bucket. The caller saves the changes.</summary>
    public async Task<int> ImportUploadAsync(long connectionId, string fileName, byte[] bytes, CancellationToken ct)
    {
        var target = UploadTarget(fileName) ?? throw new ArgumentException($"{fileName} isn't a Play sales or earnings report");
        var csvs = GooglePlayClient.ReadCsvs(bytes);
        for (var i = 0; i < csvs.Count; i++)
        {
            var id = csvs.Count == 1 ? target.ObjectName : $"{target.ObjectName}#{i}";
            await raw.SaveAsync(connectionId, target.Type, id, JsonSerializer.Serialize(csvs[i]), ct);
        }

        return csvs.Count;
    }

    public async Task<NormalizedBatch> NormalizeAsync(Connection connection, CancellationToken ct)
    {
        static IEnumerable<string> Texts(List<(string ExternalId, string Payload)> rows) =>
            rows.OrderBy(r => r.ExternalId).Select(r => JsonSerializer.Deserialize<string>(r.Payload) ?? "").Distinct();

        var sales = await raw.LatestWithIdsAsync(connection.Id, GoogleNormalizer.SalesReport, ct);
        var earnings = await raw.LatestWithIdsAsync(connection.Id, GoogleNormalizer.EarningsReport, ct);
        var products = await raw.LatestWithIdsAsync(connection.Id, GoogleNormalizer.Products, ct);

        var cursors = JsonSerializer.Deserialize<Dictionary<string, string>>(connection.Cursors) ?? [];
        var asOf = cursors.TryGetValue(AsOfCursor, out var s) &&
                   DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d)
            ? d.ToUniversalTime()
            : DateTime.UtcNow;
        var productsJson = products.Select(p => p.Payload).FirstOrDefault();
        var batch = GoogleNormalizer.Normalize(Texts(sales), Texts(earnings), productsJson, asOf);

        // the app backend's notifications: user links, free trials, and sales the reports don't have yet as pending
        var now = clock.GetUtcNow().UtcDateTime;
        GooglePending.Apply(batch, await feed.SinceAsync(Provider.Google, now - BackendFeed.PendingWindow, ct),
            await feed.GoogleOrdersAsync(ct), await feed.UserLinksAsync(ct), productsJson, now,
            await feed.ChartMogulGoogleLinksAsync(ct), await feed.GoogleTrialsAsync(ct));
        RenewalSettings.Apply(batch, await feed.RenewalOffAsync(Provider.Google, ct));
        return batch;
    }
}
