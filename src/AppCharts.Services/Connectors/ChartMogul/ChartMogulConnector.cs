using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Services.Ledger;
using AppCharts.Services.Security;
using AppCharts.Services.Sync;

namespace AppCharts.Services.Connectors.ChartMogul;

/// <param name="ApiKey">A ChartMogul API key with read access</param>
public record ChartMogulCredentials(string ApiKey);

/// <summary>
/// Reads who's who from ChartMogul, nothing else: each Google Play order id ChartMogul has an invoice for, and its
/// customer's external id, which is the app user (if your app sends each Google purchase to ChartMogul with
/// the user's id). Google's own reports have no customer at all, and the app backend's notifications only go back so far, so
/// this links older Google orders to their users. Amounts still come only from Google's reports.
///
/// Saved as one raw object (order id → user id). The Google connection reads it when it rebuilds.
/// </summary>
public class ChartMogulConnector(CredentialProtector protector, IHttpClientFactory httpFactory, RawStore raw) : IConnector
{
    public const string GoogleLinks = "chartmogul_google_links";
    private const string BaseUrl = "https://api.chartmogul.com/v1/";

    public Provider Provider => Provider.ChartMogul;

    public bool WritesLedger => false;

    public async Task<string?> TestAsync(string encryptedCredentials, CancellationToken ct)
    {
        try
        {
            await GetAsync(protector.Unprotect<ChartMogulCredentials>(encryptedCredentials), "ping", ct);
            return null;
        }
        catch (ChartMogulException e)
        {
            return e.Message;
        }
    }

    public async Task FetchAsync(FetchContext context, CancellationToken ct)
    {
        var credentials = protector.Unprotect<ChartMogulCredentials>(context.Connection.EncryptedCredentials);
        context.Note("Reading ChartMogul's customers");
        var customers = new Dictionary<string, string>(); // customer uuid → external id
        await foreach (var c in ListAsync(credentials, "customers", "entries", ct))
        {
            if (Text(c["uuid"]) is { } uuid && Text(c["external_id"]) is { } external)
            {
                customers[uuid] = external;
            }

            if (++context.Fetched % 2000 == 0)
            {
                context.Progress($"ChartMogul: {context.Fetched} customers");
            }
        }

        context.Note($"ChartMogul: {customers.Count} customers. Reading invoices");
        var links = new SortedDictionary<string, string>(StringComparer.Ordinal);
        int invoices = 0, google = 0, unknownCustomer = 0;
        await foreach (var invoice in ListAsync(credentials, "invoices", "invoices", ct))
        {
            invoices++;
            if (invoices % 5000 == 0)
            {
                context.Progress($"ChartMogul: {invoices} invoices");
            }

            var orders = OrderIds(invoice).ToList();
            if (orders.Count == 0)
            {
                continue;
            }

            google++;
            if (Text(invoice["customer_uuid"]) is not { } customer || !customers.TryGetValue(customer, out var user))
            {
                unknownCustomer++;
                continue;
            }

            foreach (var order in orders)
            {
                links[order] = user;
            }
        }

        context.Fetched += invoices;
        if (await raw.SaveAsync(context.Connection.Id, GoogleLinks, "links", JsonSerializer.Serialize(links), ct))
        {
            context.Changed++;
        }

        context.Note($"ChartMogul: {invoices} invoices, {google} of them Google Play orders; {links.Count} order ids linked to " +
                     $"{links.Values.Distinct().Count()} customers" + (unknownCustomer > 0 ? $" ({unknownCustomer} invoices' customer wasn't listed)" : ""));
        if (google == 0 && invoices > 0)
        {
            context.Note("ChartMogul: no invoice or subscription id looks like a Google order id (GPA.…), so nothing could be linked");
        }
    }

    public Task<NormalizedBatch> NormalizeAsync(Connection connection, CancellationToken ct) => Task.FromResult(new NormalizedBatch());

    /// <summary>The Google order ids an invoice names: its own id, or its lines' subscription ids</summary>
    public static IEnumerable<string> OrderIds(JsonNode invoice)
    {
        var ids = new List<string?> { Text(invoice["external_id"]) };
        foreach (var line in invoice["line_items"] as JsonArray ?? [])
        {
            ids.Add(Text(line?["subscription_external_id"]));
            ids.Add(Text(line?["external_id"]));
        }

        return ids.Where(i => i != null && i.StartsWith("GPA.", StringComparison.Ordinal)).Select(i => i!).Distinct();
    }

    /// <summary>Every entry of a list endpoint, following its cursor (or, on older endpoints, its pages)</summary>
    private async IAsyncEnumerable<JsonNode> ListAsync(ChartMogulCredentials credentials, string path, string key,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        string? cursor = null;
        var page = 1;
        while (true)
        {
            var query = $"{path}?per_page=200" + (cursor != null ? "&cursor=" + Uri.EscapeDataString(cursor) : $"&page={page}");
            var json = await GetAsync(credentials, query, ct);
            foreach (var entry in json[key] as JsonArray ?? [])
            {
                if (entry != null)
                {
                    yield return entry;
                }
            }

            if (Text(json["cursor"]) is { } next && json["has_more"]?.GetValue<bool>() == true)
            {
                cursor = next;
            }
            else if (cursor == null && json["total_pages"] is JsonValue tp && tp.TryGetValue<int>(out var pages) && page < pages)
            {
                page++;
            }
            else
            {
                yield break;
            }
        }
    }

    private async Task<JsonNode> GetAsync(ChartMogulCredentials credentials, string path, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials.ApiKey + ":")));
            HttpResponseMessage response;
            try
            {
                response = await httpFactory.CreateClient("chartmogul").SendAsync(request, ct);
            }
            catch (HttpRequestException e)
            {
                throw new ChartMogulException($"Couldn't reach ChartMogul: {e.Message}");
            }

            using (response)
            {
                // ChartMogul limits requests per second: wait and try again
                if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 6)
                {
                    await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct);
                    continue;
                }

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    throw new ChartMogulException("ChartMogul refused the API key");
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new ChartMogulException($"ChartMogul returned {(int)response.StatusCode} for {path.Split('?')[0]}");
                }

                return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) ?? new JsonObject();
            }
        }
    }

    public class ChartMogulException(string message) : Exception(message);

    private static string? Text(JsonNode? node) => node switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => string.IsNullOrWhiteSpace(s) ? null : s,
        JsonValue v when v.TryGetValue<long>(out var l) => l.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => null
    };
}
