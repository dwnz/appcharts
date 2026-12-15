using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Google.Apis.Auth.OAuth2;

namespace AppCharts.Services.Connectors.Google;

/// <summary>
/// A Google Cloud service account (its JSON key) invited to Play Console with "View financial data", and the Play
/// reports bucket (Play Console → Download reports → Financial → Copy Cloud Storage URI: gs://pubsite_prod_…/).
/// </summary>
public record GoogleCredentials(string ServiceAccountJson, string Bucket)
{
    public string BucketName => NormalizeBucket(Bucket);

    /// <summary>Accepts gs://bucket/sales/, a console URL fragment or the bare name</summary>
    public static string NormalizeBucket(string value)
    {
        var s = value.Trim();
        if (s.StartsWith("gs://", StringComparison.OrdinalIgnoreCase))
        {
            s = s[5..];
        }

        return s.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
    }

    public string? ClientEmail()
    {
        try
        {
            using var doc = JsonDocument.Parse(ServiceAccountJson);
            return doc.RootElement.TryGetProperty("client_email", out var e) ? e.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Returns an error message if the fields can't work, without calling Google</summary>
    public string? Validate()
    {
        try
        {
            using var doc = JsonDocument.Parse(ServiceAccountJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var type) || type.GetString() != "service_account" ||
                !root.TryGetProperty("private_key", out _) || !root.TryGetProperty("client_email", out _))
            {
                return "That isn't a service account key: download a JSON key for the service account from Google Cloud → IAM → Service accounts → Keys";
            }

            GooglePlayClient.Credential(ServiceAccountJson);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            return "The service account key isn't valid JSON: paste the whole downloaded file";
        }

        var bucket = BucketName;
        if (bucket.Length == 0 || !bucket.StartsWith("pubsite_prod", StringComparison.Ordinal))
        {
            return "Enter the reports bucket: in Play Console → Download reports → Financial, copy the Cloud Storage URI (gs://pubsite_prod_…)";
        }

        return null;
    }

    public GoogleCredentials Trimmed() => new(ServiceAccountJson.Trim(), BucketName);
}

public record GcsObject(string Name, string Generation, DateTime Updated);

public class GoogleApiException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>Reads the Play reports bucket (Cloud Storage JSON API) and the Play Developer API, as the service account</summary>
public class GooglePlayClient(HttpClient http, GoogleCredentials credentials)
{
    public const string StorageUrl = "https://storage.googleapis.com/storage/v1/";
    public const string PublisherUrl = "https://androidpublisher.googleapis.com/androidpublisher/v3/";

    private static readonly string[] Scopes =
    [
        "https://www.googleapis.com/auth/devstorage.read_only",
        "https://www.googleapis.com/auth/androidpublisher"
    ];

    private readonly GoogleCredential credential = Credential(credentials.ServiceAccountJson).CreateScoped(Scopes);

    /// <summary>Only a service account key is accepted, never other credential types a JSON file could name</summary>
    public static GoogleCredential Credential(string json) =>
        CredentialFactory.FromJson<ServiceAccountCredential>(json).ToGoogleCredential();

    private async Task<HttpResponseMessage> SendAsync(string url, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var token = await ((ITokenAccess)credential).GetAccessTokenForRequestAsync(cancellationToken: ct);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await http.SendAsync(request, ct);
            if ((response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500) && attempt < 4)
            {
                response.Dispose();
                await Task.Delay(TimeSpan.FromSeconds(5 * attempt), ct);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                response.Dispose();
                throw new GoogleApiException(response.StatusCode, $"Google returned {(int)response.StatusCode}: {ErrorMessage(body)}");
            }

            return response;
        }
    }

    private static string ErrorMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var e))
            {
                return e.ValueKind == JsonValueKind.Object && e.TryGetProperty("message", out var m) ? m.GetString() ?? body : e.ToString();
            }
        }
        catch (JsonException)
        {
        }

        return body.Length > 300 ? body[..300] : body;
    }

    public async Task<List<GcsObject>> ListAsync(string prefix, CancellationToken ct, int? max = null)
    {
        var result = new List<GcsObject>();
        string? page = null;
        do
        {
            var url = $"{StorageUrl}b/{Uri.EscapeDataString(credentials.BucketName)}/o?prefix={Uri.EscapeDataString(prefix)}" +
                      "&fields=items(name,generation,updated),nextPageToken" +
                      (max != null ? $"&maxResults={max}" : "") + (page != null ? $"&pageToken={Uri.EscapeDataString(page)}" : "");
            using var response = await SendAsync(url, ct);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("items", out var items))
            {
                foreach (var item in items.EnumerateArray())
                {
                    result.Add(new GcsObject(item.GetProperty("name").GetString()!, item.GetProperty("generation").GetString()!,
                        item.TryGetProperty("updated", out var u) ? u.GetDateTime().ToUniversalTime() : DateTime.MinValue));
                }
            }

            page = doc.RootElement.TryGetProperty("nextPageToken", out var next) ? next.GetString() : null;
        } while (page != null && max == null);

        return result;
    }

    /// <summary>Downloads an object and returns the text of each CSV in it (reports are zipped CSVs)</summary>
    public async Task<List<string>> DownloadCsvAsync(string name, CancellationToken ct)
    {
        var url = $"{StorageUrl}b/{Uri.EscapeDataString(credentials.BucketName)}/o/{Uri.EscapeDataString(name)}?alt=media";
        using var response = await SendAsync(url, ct);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        return ReadCsvs(bytes);
    }

    public static List<string> ReadCsvs(byte[] bytes)
    {
        if (bytes is not [0x50, 0x4b, ..])
        {
            return [Decode(bytes)];
        }

        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var result = new List<string>();
        foreach (var entry in zip.Entries.Where(e => e.Name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)))
        {
            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            result.Add(Decode(buffer.ToArray()));
        }

        return result;
    }

    /// <summary>Play reports are UTF-8; some Play exports are UTF-16 with a byte order mark</summary>
    public static string Decode(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    /// <summary>The app's subscription products, with each base plan's billing period</summary>
    public async Task<string> SubscriptionProductsAsync(string packageName, CancellationToken ct)
    {
        var all = new List<JsonElement>();
        string? page = null;
        do
        {
            var url = $"{PublisherUrl}applications/{Uri.EscapeDataString(packageName)}/subscriptions?pageSize=100" +
                      (page != null ? $"&pageToken={Uri.EscapeDataString(page)}" : "");
            using var response = await SendAsync(url, ct);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("subscriptions", out var subs))
            {
                all.AddRange(subs.EnumerateArray().Select(s => s.Clone()));
            }

            page = doc.RootElement.TryGetProperty("nextPageToken", out var next) ? next.GetString() : null;
        } while (page != null);

        return JsonSerializer.Serialize(new { subscriptions = all });
    }
}
