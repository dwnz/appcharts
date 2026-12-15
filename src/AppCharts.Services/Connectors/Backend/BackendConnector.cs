using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Services.Ledger;
using AppCharts.Services.Security;
using Microsoft.EntityFrameworkCore;

namespace AppCharts.Services.Connectors.Backend;

/// <param name="FeedUrl">Your app backend's store events feed, e.g. https://api.example.com/appcharts/events</param>
/// <param name="Key">The feed's key, sent as a bearer token</param>
public record BackendCredentials(string FeedUrl, string Key)
{
    public BackendCredentials Trimmed() => new(FeedUrl.Trim(), Key.Trim());

    public string? Validate()
    {
        if (!Uri.TryCreate(FeedUrl, UriKind.Absolute, out var uri) ||
            !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
        {
            return "Enter the feed's full https:// address";
        }

        return string.IsNullOrWhiteSpace(Key) ? "Enter the feed's key" : null;
    }
}

/// <summary>
/// Reads the store notifications your app's backend received (Apple's App Store Server Notifications and Google's real-time
/// developer notifications) from its feed, so a sale can be counted as soon as it happens. Nothing here is confirmed:
/// the Apple and Google connections use these events to count pending payments until the store's own data has them,
/// and Apple's to fetch a purchase's history straight away.
///
/// The feed returns events oldest first after a position (<c>after</c>); the position is saved after every page.
/// </summary>
public class BackendConnector(CredentialProtector protector, IHttpClientFactory httpFactory, AppDbContext db) : IConnector
{
    public const string AfterCursor = "after";
    private const int PageSize = 500;

    public Provider Provider => Provider.Backend;

    /// <summary>The events feed the store connections; this connection has no ledger of its own</summary>
    public bool WritesLedger => false;

    public async Task<string?> TestAsync(string encryptedCredentials, CancellationToken ct)
    {
        try
        {
            await PageAsync(protector.Unprotect<BackendCredentials>(encryptedCredentials), null, 1, ct);
            return null;
        }
        catch (FeedException e)
        {
            return e.Message;
        }
    }

    public async Task FetchAsync(FetchContext context, CancellationToken ct)
    {
        var credentials = protector.Unprotect<BackendCredentials>(context.Connection.EncryptedCredentials);
        var after = context.Backfill ? null : context.Cursors.GetValueOrDefault(AfterCursor);
        if (after == null)
        {
            context.Note("Reading all of the app backend's store notifications");
        }

        int apple = 0, google = 0, unreadable = 0, usersAdded = 0;
        while (true)
        {
            var page = await PageAsync(credentials, after, PageSize, ct);
            if (page.Events.Count == 0)
            {
                break;
            }

            var ids = page.Events.Select(e => e.Id).ToList();
            var stored = await db.StoreEvents
                .Where(e => e.ConnectionId == context.Connection.Id && ids.Contains(e.ExternalId))
                .ToDictionaryAsync(e => e.ExternalId, ct);
            var existing = stored.Keys.ToHashSet();
            foreach (var e in page.Events)
            {
                context.Fetched++;
                if (existing.Contains(e.Id))
                {
                    // A backfill fills in user ids for events stored before the feed sent them
                    if (context.Backfill && stored.TryGetValue(e.Id, out var old) && Parse(e) is { UserId: { } user } && old.UserId != user)
                    {
                        old.UserId = user;
                        usersAdded++;
                        context.Changed++;
                    }

                    continue;
                }

                var parsed = Parse(e);
                if (parsed == null)
                {
                    unreadable++;
                    continue;
                }

                parsed.ConnectionId = context.Connection.Id;
                db.StoreEvents.Add(parsed);
                existing.Add(e.Id);
                context.Changed++;
                if (parsed.Store == Provider.Apple)
                {
                    apple++;
                }
                else
                {
                    google++;
                }
            }

            after = page.Events[^1].Id;
            context.Cursors[AfterCursor] = after;
            await context.SaveCheckpointAsync();
            if (context.Fetched % 5000 < page.Events.Count)
            {
                context.Progress($"App backend: {context.Fetched} notifications read");
            }

            if (!page.HasMore)
            {
                break;
            }
        }

        if (usersAdded > 0)
        {
            context.Note($"App backend: user ids added to {usersAdded} notifications stored before the feed sent them");
        }

        if (context.Changed > 0 || unreadable > 0)
        {
            context.Note($"App backend: {apple} new Apple and {google} new Google notifications" +
                         (unreadable > 0 ? $", {unreadable} skipped (not a subscription notification, or unreadable)" : ""));
        }
    }

    public Task<NormalizedBatch> NormalizeAsync(Connection connection, CancellationToken ct) => Task.FromResult(new NormalizedBatch());

    public record FeedEvent(string Id, string Store, DateTime Received, string Body, JsonNode? Purchase, JsonObject Raw);

    public record FeedPage(List<FeedEvent> Events, bool HasMore);

    public class FeedException(string message) : Exception(message);

    private async Task<FeedPage> PageAsync(BackendCredentials credentials, string? after, int limit, CancellationToken ct)
    {
        var url = credentials.FeedUrl + (credentials.FeedUrl.Contains('?') ? "&" : "?") +
                  $"limit={limit}" + (after == null ? "" : "&after=" + Uri.EscapeDataString(after));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.Key);
        HttpResponseMessage response;
        try
        {
            response = await httpFactory.CreateClient("backend").SendAsync(request, ct);
        }
        catch (HttpRequestException e)
        {
            throw new FeedException($"Couldn't reach the app backend's feed: {e.Message}");
        }

        using (response)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new FeedException("The app backend refused the feed key");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new FeedException($"the app backend's feed returned {(int)response.StatusCode}");
            }

            var text = await response.Content.ReadAsStringAsync(ct);
            try
            {
                return ParsePage(text);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
            {
                throw new FeedException($"the app backend's feed returned something unexpected: {e.Message}");
            }
        }
    }

    public static FeedPage ParsePage(string json)
    {
        var root = JsonNode.Parse(json)!.AsObject();
        var events = new List<FeedEvent>();
        foreach (var node in root["events"]?.AsArray() ?? [])
        {
            if (node is not JsonObject e)
            {
                continue;
            }

            var id = Text(e["id"]) ?? throw new FormatException("an event has no id");
            var store = Text(e["store"])?.ToLowerInvariant() switch
            {
                "apple" or "applestore" or "1" => "apple",
                "google" or "googleplay" or "0" => "google",
                var other => other ?? ""
            };
            var received = Time(Text(e["created"])) ?? DateTime.UtcNow;
            var purchase = e["purchase"] switch
            {
                JsonValue v when v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) => JsonNode.Parse(s),
                JsonObject o => o.DeepClone(),
                _ => null
            };
            var body = e["body"] is JsonObject bodyObject ? bodyObject.ToJsonString() : Text(e["body"]) ?? "";
            events.Add(new FeedEvent(id, store, received, body, purchase, e));
        }

        var hasMore = root["hasMore"] is JsonValue h && h.TryGetValue<bool>(out var b) && b;
        return new FeedPage(events, hasMore);
    }

    /// <summary>Reads one event. Null for one that isn't a subscription notification or can't be read.</summary>
    public static StoreEvent? Parse(FeedEvent e)
    {
        try
        {
            var parsed = e.Store switch
            {
                "apple" => ParseApple(e),
                "google" => ParseGoogle(e),
                _ => null
            };
            if (parsed != null && (Text(e.Raw["userId"]) ?? Text(e.Raw["user_id"])) is { Length: > 0 and <= 200 } user)
            {
                parsed.UserId = user;
            }

            return parsed;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    private static StoreEvent? ParseApple(FeedEvent e)
    {
        var body = JsonNode.Parse(e.Body)!.AsObject();
        var type = Text(body["notificationType"]);
        var subtype = Text(body["subtype"]);
        var signed = Text(body["data"]?["signedTransactionInfo"]);
        if (type == null || signed == null)
        {
            return null; // a TEST notification, or a summary with no transaction
        }

        // The backend verified the notification's signature, and the transaction is part of what was signed
        var transaction = JsonNode.Parse(JwsPayload(signed))!.AsObject();
        if (Text(body["data"]?["environment"]) is { } environment && transaction["environment"] == null)
        {
            transaction["environment"] = environment;
        }

        return new StoreEvent
        {
            ExternalId = e.Id,
            Store = Provider.Apple,
            Received = e.Received,
            Type = subtype == null ? type : $"{type}/{subtype}",
            Token = Text(transaction["originalTransactionId"]),
            TransactionId = Text(transaction["transactionId"]),
            Detail = transaction.ToJsonString()
        };
    }

    private static StoreEvent? ParseGoogle(FeedEvent e)
    {
        var body = JsonNode.Parse(e.Body)!.AsObject();
        string? type, token, order = null;
        if (body["subscriptionNotification"] is JsonObject sn)
        {
            type = Text(sn["notificationType"]);
            token = Text(sn["purchaseToken"]);
        }
        else if (body["voidedPurchaseNotification"] is JsonObject vn)
        {
            type = "voided";
            token = Text(vn["purchaseToken"]);
            order = Text(vn["orderId"]);
        }
        else
        {
            return null; // a test notification, or a one-off product
        }

        // The purchase the backend looked up: as Google returned it, or the fields it kept, sent flat on the event
        var purchase = e.Purchase as JsonObject;
        if (purchase == null && Text(e.Raw["latestOrderId"]) != null)
        {
            var lineItem = new JsonObject
            {
                ["productId"] = Text(e.Raw["productId"]),
                ["expiryTime"] = Text(e.Raw["expiryTime"]),
                ["offerDetails"] = new JsonObject { ["basePlanId"] = Text(e.Raw["basePlanId"]) }
            };
            purchase = new JsonObject
            {
                ["latestOrderId"] = Text(e.Raw["latestOrderId"]),
                ["linkedPurchaseToken"] = Text(e.Raw["linkedPurchaseToken"]),
                ["lineItems"] = new JsonArray(lineItem)
            };
        }

        return new StoreEvent
        {
            ExternalId = e.Id,
            Store = Provider.Google,
            Received = e.Received,
            Type = type,
            Token = token,
            TransactionId = order ?? LatestOrder(purchase),
            Detail = new JsonObject { ["notification"] = body, ["purchase"] = purchase?.DeepClone() }.ToJsonString()
        };
    }

    /// <summary>
    /// The purchase's latest order: <c>latestOrderId</c>, or the line item's <c>latestSuccessfulOrderId</c>, which
    /// Google is replacing it with
    /// </summary>
    private static string? LatestOrder(JsonObject? purchase) =>
        Text(purchase?["latestOrderId"]) ??
        (purchase?["lineItems"] as JsonArray)?.Select(i => Text(i?["latestSuccessfulOrderId"])).FirstOrDefault(o => o != null);

    /// <summary>The payload of a JWS (header.payload.signature), base64url-decoded. Doesn't check the signature.</summary>
    public static string JwsPayload(string jws)
    {
        var parts = jws.Split('.');
        if (parts.Length != 3)
        {
            throw new FormatException("not a JWS");
        }

        var s = parts[1].Replace('-', '+').Replace('_', '/');
        s = s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
        return Encoding.UTF8.GetString(Convert.FromBase64String(s));
    }

    private static string? Text(JsonNode? node) => node switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => string.IsNullOrWhiteSpace(s) ? null : s,
        JsonValue v when v.TryGetValue<long>(out var l) => l.ToString(CultureInfo.InvariantCulture),
        JsonValue v when v.TryGetValue<double>(out var d) => d.ToString(CultureInfo.InvariantCulture),
        _ => null
    };

    /// <summary>A time without an offset is UTC (some backends drop offsets)</summary>
    public static DateTime? Time(string? s) =>
        DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d)
            ? d
            : null;
}
