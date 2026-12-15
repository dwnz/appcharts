using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AppCharts.Services.Connectors.Apple;

/// <summary>
/// An App Store Connect API key (Users and Access → Integrations → App Store Connect API, with the Sales or Finance
/// role) and the vendor number from Payments and Financial Reports.
/// </summary>
/// <param name="InAppKeyId">Optional: an In-App Purchase key (Users and Access → Integrations → In-App Purchase) for the
/// App Store Server API, which gives each subscriber's whole transaction history</param>
public record AppleCredentials(string IssuerId, string KeyId, string PrivateKey, string VendorNumber, string? ReportVersion = null,
    string? InAppKeyId = null, string? InAppPrivateKey = null, string? BundleId = null)
{
    public bool HasHistoryKey => !string.IsNullOrWhiteSpace(InAppKeyId) && !string.IsNullOrWhiteSpace(InAppPrivateKey) &&
                                 !string.IsNullOrWhiteSpace(BundleId);

    /// <summary>Checks the In-App Purchase key fields, without calling Apple</summary>
    public string? ValidateHistoryKey()
    {
        if (!HasHistoryKey)
        {
            return "Enter the In-App Purchase key ID, its .p8 file and the app's bundle ID";
        }

        try
        {
            using var key = AppleReportsClient.LoadKey(InAppPrivateKey!);
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException or FormatException)
        {
            return "The In-App Purchase key isn't a valid .p8 file: paste the whole file, including the BEGIN and END lines";
        }

        return null;
    }

    public const string DefaultReportVersion = "1_3";

    /// <summary>Returns an error message if the fields can't work, without calling Apple</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(IssuerId) || string.IsNullOrWhiteSpace(KeyId))
        {
            return "Enter the issuer ID and key ID from App Store Connect → Users and Access → Integrations";
        }

        if (string.IsNullOrWhiteSpace(VendorNumber) || !VendorNumber.Trim().All(char.IsAsciiDigit))
        {
            return "Enter the vendor number (digits only) from Payments and Financial Reports";
        }

        try
        {
            using var key = AppleReportsClient.LoadKey(PrivateKey);
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException or FormatException)
        {
            return "The private key isn't a valid .p8 file: paste the whole file, including the BEGIN and END lines";
        }

        return null;
    }

    public AppleCredentials Trimmed() =>
        new(IssuerId.Trim(), KeyId.Trim(), PrivateKey.Trim(), VendorNumber.Trim(),
            string.IsNullOrWhiteSpace(ReportVersion) ? null : ReportVersion.Trim(),
            InAppKeyId?.Trim(), InAppPrivateKey?.Trim(), BundleId?.Trim());
}

public enum ReportResult
{
    Found,

    /// <summary>Apple has no report for the day: no sales, or not published yet</summary>
    None,

    /// <summary>Older than Apple keeps (365 days for daily reports): Apple answers 410 Gone</summary>
    Expired
}

/// <summary>Downloads Sales and Trends reports from the App Store Connect API</summary>
public class AppleReportsClient(HttpClient http, AppleCredentials credentials, TimeProvider clock)
{
    public const string BaseUrl = "https://api.appstoreconnect.apple.com/";
    private string? token;
    private DateTime tokenExpires;

    public static ECDsa LoadKey(string pem)
    {
        var key = ECDsa.Create();
        var text = pem.Trim();
        if (!text.Contains("-----BEGIN", StringComparison.Ordinal))
        {
            // Pasted without the header lines: the body is base64 PKCS#8
            key.ImportPkcs8PrivateKey(Convert.FromBase64String(string.Concat(text.Where(c => !char.IsWhiteSpace(c)))), out _);
        }
        else
        {
            key.ImportFromPem(text);
        }

        return key;
    }

    /// <summary>
    /// A token for the App Store Connect API: ES256, signed with the .p8 key, at most 20 minutes long. Signed with
    /// Microsoft.IdentityModel, as ASP.NET's own JWT handling is.
    /// </summary>
    public string Token()
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (token != null && now < tokenExpires.AddMinutes(-2))
        {
            return token;
        }

        var key = LoadKey(credentials.PrivateKey);
        var signing = new SigningCredentials(new ECDsaSecurityKey(key) { KeyId = credentials.KeyId }, SecurityAlgorithms.EcdsaSha256);
        tokenExpires = now.AddMinutes(19);
        token = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = credentials.IssuerId,
            Audience = "appstoreconnect-v1",
            IssuedAt = now,
            Expires = tokenExpires,
            SigningCredentials = signing,
            AdditionalHeaderClaims = new Dictionary<string, object> { ["typ"] = "JWT" }
        });
        return token;
    }

    /// <summary>The daily detailed Subscriber report for one day (a Pacific Time date), as TSV text</summary>
    public async Task<(ReportResult Result, string? Text)> SubscriberReportAsync(DateOnly day, CancellationToken ct)
    {
        var version = credentials.ReportVersion ?? AppleCredentials.DefaultReportVersion;
        var url = BaseUrl + "v1/salesReports" +
                  "?filter[frequency]=DAILY&filter[reportType]=SUBSCRIBER&filter[reportSubType]=DETAILED" +
                  $"&filter[vendorNumber]={Uri.EscapeDataString(credentials.VendorNumber)}" +
                  $"&filter[reportDate]={day:yyyy-MM-dd}&filter[version]={Uri.EscapeDataString(version)}";

        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new("Bearer", Token());
            request.Headers.Accept.ParseAdd("application/a-gzip");
            using var response = await http.SendAsync(request, ct);

            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 5)
            {
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(30 * attempt);
                await Task.Delay(wait, ct);
                continue;
            }

            if ((int)response.StatusCode >= 500 && attempt < 3)
            {
                await Task.Delay(TimeSpan.FromSeconds(10 * attempt), ct);
                continue;
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (response.IsSuccessStatusCode)
            {
                return (ReportResult.Found, Decode(bytes));
            }

            var error = AppleError.Parse(bytes);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return (ReportResult.None, null);
            }

            if (response.StatusCode == HttpStatusCode.Gone)
            {
                return (ReportResult.Expired, null);
            }

            throw new AppleApiException(response.StatusCode, error);
        }
    }

    private static string Decode(byte[] bytes)
    {
        if (bytes is [0x1f, 0x8b, ..])
        {
            using var gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
            using var reader = new StreamReader(gzip, Encoding.UTF8);
            return reader.ReadToEnd();
        }

        return Encoding.UTF8.GetString(bytes);
    }
}

public record AppleError(string? Code, string? Title, string? Detail)
{
    public static AppleError Parse(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("errors", out var errors) && errors.GetArrayLength() > 0)
            {
                var e = errors[0];
                string? Get(string name) => e.TryGetProperty(name, out var v) ? v.GetString() : null;
                return new AppleError(Get("code"), Get("title"), Get("detail"));
            }
        }
        catch (JsonException)
        {
        }

        return new AppleError(null, null, Encoding.UTF8.GetString(body.AsSpan(0, Math.Min(body.Length, 300))));
    }

    public override string ToString() => string.Join(": ", new[] { Title, Detail }.Where(s => !string.IsNullOrWhiteSpace(s)));
}

public class AppleApiException(HttpStatusCode status, AppleError error)
    : Exception($"App Store Connect returned {(int)status}: {error}")
{
    public HttpStatusCode Status { get; } = status;
    public AppleError Error { get; } = error;
}
