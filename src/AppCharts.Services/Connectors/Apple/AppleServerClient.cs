using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AppCharts.Services.Connectors.Apple;

public enum HistoryResult
{
    Found,

    /// <summary>Apple doesn't know the id: a sandbox (TestFlight) purchase, or not an original transaction id</summary>
    NotFound,

    /// <summary>Apple says it isn't a transaction id at all</summary>
    Invalid
}

/// <summary>
/// The App Store Server API's transaction history (v2), with an In-App Purchase key. The history for any of a
/// customer's transactions is their whole purchase history in the app, back to the first purchase.
///
/// Each transaction comes as a JWS signed by Apple. They're read over TLS straight from Apple's API in answer to our own
/// authenticated request, so the payloads are decoded without checking Apple's signature chain.
/// </summary>
public class AppleServerClient(HttpClient http, AppleCredentials credentials, TimeProvider clock)
{
    public const string BaseUrl = "https://api.storekit.itunes.apple.com/inApps/";
    private string? token;
    private DateTime tokenExpires;

    /// <summary>ES256, signed with the In-App Purchase key, with the bundle id as "bid"; at most an hour long</summary>
    public string Token()
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (token != null && now < tokenExpires.AddMinutes(-2))
        {
            return token;
        }

        var key = AppleReportsClient.LoadKey(credentials.InAppPrivateKey!);
        var signing = new SigningCredentials(new ECDsaSecurityKey(key) { KeyId = credentials.InAppKeyId }, SecurityAlgorithms.EcdsaSha256);
        tokenExpires = now.AddMinutes(30);
        token = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = credentials.IssuerId,
            Audience = "appstoreconnect-v1",
            IssuedAt = now,
            Expires = tokenExpires,
            SigningCredentials = signing,
            Claims = new Dictionary<string, object> { ["bid"] = credentials.BundleId! },
            AdditionalHeaderClaims = new Dictionary<string, object> { ["typ"] = "JWT" }
        });
        return token;
    }

    /// <summary>Every transaction in the customer's history, as decoded JSON payloads</summary>
    public async Task<(HistoryResult Result, List<JsonElement> Transactions)> HistoryAsync(string transactionId, CancellationToken ct)
    {
        var all = new List<JsonElement>();
        string? revision = null;
        while (true)
        {
            var url = $"{BaseUrl}v2/history/{Uri.EscapeDataString(transactionId)}?sort=ASCENDING" +
                      (revision != null ? $"&revision={Uri.EscapeDataString(revision)}" : "");
            using var response = await SendAsync(url, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return (HistoryResult.NotFound, []);
            }

            if (!response.IsSuccessStatusCode)
            {
                var error = ServerError(body);
                // 4000006 InvalidTransactionIdError: the request and key are fine, the id isn't one
                if (response.StatusCode == HttpStatusCode.BadRequest && error.Code == "4000006")
                {
                    return (HistoryResult.Invalid, []);
                }

                throw new AppleApiException(response.StatusCode, error);
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("signedTransactions", out var signed))
            {
                all.AddRange(signed.EnumerateArray().Select(s => DecodeJws(s.GetString()!)));
            }

            var hasMore = root.TryGetProperty("hasMore", out var more) && more.GetBoolean();
            revision = root.TryGetProperty("revision", out var rev) ? rev.GetString() : null;
            if (!hasMore || revision == null)
            {
                return (HistoryResult.Found, all);
            }
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string url, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new("Bearer", Token());
            var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 8)
            {
                // Apple's rate limit is per hour for some endpoints: back off, up to about ten minutes in all
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(Math.Min(300, 10 * Math.Pow(2, attempt - 1)));
                response.Dispose();
                await Task.Delay(wait, ct);
                continue;
            }

            if ((int)response.StatusCode >= 500 && attempt < 3)
            {
                response.Dispose();
                await Task.Delay(TimeSpan.FromSeconds(10 * attempt), ct);
                continue;
            }

            return response;
        }
    }

    /// <summary>The payload of a JWS (header.payload.signature)</summary>
    public static JsonElement DecodeJws(string jws)
    {
        var parts = jws.Split('.');
        if (parts.Length != 3)
        {
            throw new FormatException("Not a JWS");
        }

        using var doc = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(parts[1]));
        return doc.RootElement.Clone();
    }

    private static AppleError ServerError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            return new AppleError(root.TryGetProperty("errorCode", out var c) ? c.ToString() : null, null,
                root.TryGetProperty("errorMessage", out var m) ? m.GetString() : body);
        }
        catch (JsonException)
        {
            return new AppleError(null, null, body.Length > 300 ? body[..300] : body);
        }
    }
}
