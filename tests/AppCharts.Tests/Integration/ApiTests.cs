using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Services.Connectors.Apple;
using AppCharts.Services.Connectors;
using AppCharts.Services.Connectors.Google;
using AppCharts.Services.Connectors.Backend;
using AppCharts.Services.Connectors.ChartMogul;
using AppCharts.Services.Connectors.Stripe;
using AppCharts.Services.Metrics;
using AppCharts.Services.Security;
using AppCharts.Services.Sync;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AppCharts.Tests.Integration;

/// <summary>
/// Runs the real app against Postgres. Set APPCHARTS_TEST_DB to a connection string for a throwaway database
/// (it's dropped and recreated); skipped when it isn't set and the default local one isn't reachable.
/// </summary>
[TestFixture]
[NonParallelizable]
public class ApiTests
{
    private const string DefaultDb = "Host=localhost;Database=appcharts_test;Username=appcharts;Password=appcharts";
    private WebApplicationFactory<Program> factory = null!;
    private string keysDir = null!;

    [OneTimeSetUp]
    public async Task Start()
    {
        var cs = Environment.GetEnvironmentVariable("APPCHARTS_TEST_DB") ?? DefaultDb;
        try
        {
            await using var conn = new NpgsqlConnection(cs);
            await conn.OpenAsync();
        }
        catch (Exception e)
        {
            Assert.Ignore($"No test database ({e.Message})");
        }

        keysDir = Path.Combine(Path.GetTempPath(), "appcharts-test-keys-" + Guid.NewGuid());
        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.UseSetting("ConnectionStrings:Default", cs);
            b.UseSetting("DataProtection:KeysPath", keysDir);
            b.UseSetting("Database:MigrateOnStartup", "false");
        });

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.EnsureDeletedAsync();
        await db.Database.MigrateAsync();
    }

    [OneTimeTearDown]
    public void Stop()
    {
        factory?.Dispose();
        if (keysDir != null && Directory.Exists(keysDir))
        {
            Directory.Delete(keysDir, true);
        }
    }

    private HttpClient Client() => factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

    private static async Task<string> Token(HttpResponseMessage response)
    {
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return json.GetProperty("accessToken").GetString()!;
    }

    private async Task<long> OrgIdFor(string email)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await db.Users.SingleAsync(u => u.Email == email);
        return (await db.OrgMembers.SingleAsync(m => m.UserId == user.Id)).OrgId;
    }

    [Test, Order(1)]
    public async Task Setup_once_then_login_refresh_and_logout()
    {
        var client = Client();
        var status = await client.GetFromJsonAsync<JsonElement>("/api/setup");
        Assert.That(status.GetProperty("needsSetup").GetBoolean(), Is.True);
        Assert.That(status.GetProperty("currencies").EnumerateArray().Select(c => c.GetString()), Does.Contain("NZD").And.Contain("USD"));

        var setup = await client.PostAsJsonAsync("/api/setup", new
        {
            orgName = "Org A", name = "Owner A", email = "a@example.com", password = "a long enough password",
            reportingCurrency = "NZD", timeZone = "Pacific/Auckland"
        });
        await Token(setup);

        var again = await Client().PostAsJsonAsync("/api/setup", new
        {
            orgName = "Evil", name = "x", email = "evil@example.com", password = "a long enough password"
        });
        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "setup closes after the first user");

        var bad = await Client().PostAsJsonAsync("/api/auth/login", new { email = "a@example.com", password = "wrong password!!" });
        Assert.That(bad.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        var loginClient = Client();
        var token = await Token(await loginClient.PostAsJsonAsync("/api/auth/login", new { email = "a@example.com", password = "a long enough password" }));
        Assert.That(token, Is.Not.Empty);

        var refreshed = await Token(await loginClient.PostAsync("/api/auth/refresh", null));
        Assert.That(refreshed, Is.Not.Empty);

        await loginClient.PostAsync("/api/auth/logout", null);
        var afterLogout = await loginClient.PostAsync("/api/auth/refresh", null);
        Assert.That(afterLogout.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test, Order(2)]
    public async Task Reusing_a_rotated_refresh_token_revokes_the_session()
    {
        var client = Client();
        await Token(await client.PostAsJsonAsync("/api/auth/login", new { email = "a@example.com", password = "a long enough password" }));
        var first = await client.PostAsync("/api/auth/refresh", null);
        var oldCookie = first.RequestMessage!.Headers.GetValues("Cookie").Single();
        await Token(first);

        // Replay the token that was just rotated away
        var thief = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var replay = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        replay.Headers.Add("Cookie", oldCookie);
        Assert.That((await thief.SendAsync(replay)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        // ...and the legitimate session is revoked too
        Assert.That((await client.PostAsync("/api/auth/refresh", null)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test, Order(3)]
    public async Task Api_needs_a_token()
    {
        var response = await Client().GetAsync("/api/metrics/overview");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test, Order(4)]
    public async Task Orgs_never_see_each_others_data()
    {
        // A second org made directly (there's no sign-up), with its own connection and customer
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<AppUser>>();
            var org = new Organization { Name = "Org B", Created = DateTime.UtcNow };
            db.Organizations.Add(org);
            await db.SaveChangesAsync();
            var user = new AppUser { UserName = "b@example.com", Email = "b@example.com", Created = DateTime.UtcNow };
            await users.CreateAsync(user, "a long enough password");
            db.OrgMembers.Add(new OrgMember { OrgId = org.Id, UserId = user.Id, Role = OrgRole.Owner, Created = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        var orgB = await OrgIdFor("b@example.com");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().Set(orgB);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var protector = scope.ServiceProvider.GetRequiredService<CredentialProtector>();
            var c = new Connection { Provider = Provider.Stripe, Name = "B's Stripe", EncryptedCredentials = protector.Protect(new StripeCredentials("rk_x")), Created = DateTime.UtcNow, Status = ConnectionStatus.Error };
            db.Connections.Add(c);
            await db.SaveChangesAsync();
            db.Customers.Add(new Customer { ConnectionId = c.Id, Source = Provider.Stripe, ExternalId = "cus_b", Email = "secret@b.example", FirstSeen = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        var clientA = Client();
        var tokenA = await Token(await clientA.PostAsJsonAsync("/api/auth/login", new { email = "a@example.com", password = "a long enough password" }));
        clientA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);

        var connections = await clientA.GetFromJsonAsync<JsonElement>("/api/connections");
        Assert.That(connections.EnumerateArray().Any(c => c.GetProperty("name").GetString() == "B's Stripe"), Is.False);
        var customers = await clientA.GetStringAsync("/api/customers?search=secret");
        Assert.That(customers, Does.Not.Contain("secret@b.example"));

        // Writing another org's row is refused at SaveChanges
        await using var writeScope = factory.Services.CreateAsyncScope();
        writeScope.ServiceProvider.GetRequiredService<TenantContext>().Set(await OrgIdFor("a@example.com"));
        var writeDb = writeScope.ServiceProvider.GetRequiredService<AppDbContext>();
        writeDb.Customers.Add(new Customer { OrgId = orgB, ConnectionId = 1, ExternalId = "x", FirstSeen = DateTime.UtcNow });
        Assert.ThrowsAsync<InvalidOperationException>(() => writeDb.SaveChangesAsync());

        // And with no org at all, tenant tables read as empty
        await using var noOrg = factory.Services.CreateAsyncScope();
        Assert.That(await noOrg.ServiceProvider.GetRequiredService<AppDbContext>().Customers.CountAsync(), Is.Zero);
    }

    [Test, Order(5)]
    public async Task Raw_stripe_data_flows_through_to_metrics()
    {
        var orgA = await OrgIdFor("a@example.com");
        long connectionId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().Set(orgA);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var protector = scope.ServiceProvider.GetRequiredService<CredentialProtector>();
            var raw = scope.ServiceProvider.GetRequiredService<RawStore>();
            var c = new Connection { Provider = Provider.Stripe, Name = "A's Stripe", EncryptedCredentials = protector.Protect(new StripeCredentials("rk_x")), Created = DateTime.UtcNow, Status = ConnectionStatus.Ready, BackfillCompleted = DateTime.UtcNow };
            db.Connections.Add(c);
            await db.SaveChangesAsync();
            connectionId = c.Id;

            var start = DateTimeOffset.UtcNow.AddDays(-45);
            var mid = start.AddMonths(1);
            var end = mid.AddMonths(1);
            await raw.SaveAsync(c.Id, "customer", "cus_1", $$$$"""{"id":"cus_1","email":"one@example.com","created":{{{{start.ToUnixTimeSeconds()}}}},"metadata":{"UserId":"7"}}""", default);
            await raw.SaveAsync(c.Id, "subscription", "sub_1", $$$$"""
                {"id":"sub_1","customer":"cus_1","status":"active","start_date":{{{{start.ToUnixTimeSeconds()}}}},
                 "items":{"data":[{"price":{"id":"price_m","product":"prod","recurring":{"interval":"month","interval_count":1}}}]}}
                """, default);
            foreach (var (id, a, b) in new[] { ("1", start, mid), ("2", mid, end) })
            {
                await raw.SaveAsync(c.Id, "invoice", "in_" + id, $$$$"""
                    {"id":"in_{{{{id}}}}","customer":"cus_1","status":"paid","currency":"nzd","created":{{{{a.ToUnixTimeSeconds()}}}},"amount_paid":999,
                     "lines":{"data":[{"id":"il_{{{{id}}}}","amount":999,"period":{"start":{{{{a.ToUnixTimeSeconds()}}}},"end":{{{{b.ToUnixTimeSeconds()}}}}},
                       "parent":{"subscription_item_details":{"subscription":"sub_1"}}}]}}
                    """, default);
            }

            await db.SaveChangesAsync();
        }

        await factory.Services.GetRequiredService<SyncRunner>()
            .RunAsync(new SyncRequest(orgA, connectionId, SyncKind.Manual, RebuildOnly: true), default);

        var client = Client();
        var token = await Token(await client.PostAsJsonAsync("/api/auth/login", new { email = "a@example.com", password = "a long enough password" }));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var runs = await client.GetFromJsonAsync<JsonElement>("/api/syncruns");
        Assert.That(runs[0].GetProperty("status").GetString(), Is.EqualTo("succeeded"), runs[0].GetProperty("log").GetString());

        var overview = await client.GetFromJsonAsync<JsonElement>("/api/metrics/overview?mode=linked&basis=gross");
        var kpis = overview.GetProperty("kpis").EnumerateArray().ToDictionary(k => k.GetProperty("key").GetString()!, k => k.GetProperty("value").GetDecimal());
        Assert.That(kpis["mrr"], Is.EqualTo(999));
        Assert.That(kpis["customers"], Is.EqualTo(1));
        Assert.That(kpis["arr"], Is.EqualTo(999 * 12));

        var detail = await client.GetFromJsonAsync<JsonElement>("/api/customers?search=one@");
        Assert.That(detail.GetProperty("total").GetInt32(), Is.EqualTo(1));
        Assert.That(detail.GetProperty("items")[0].GetProperty("appUserId").GetString(), Is.EqualTo("7"));
    }

    [Test, Order(6)]
    public async Task Apple_reports_flow_through_to_metrics()
    {
        var orgA = await OrgIdFor("a@example.com");
        long connectionId;
        var today = AppleNormalizer.PacificToday(DateTime.UtcNow);
        var first = today.AddDays(-40);
        var second = first.AddMonths(1);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().Set(orgA);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var protector = scope.ServiceProvider.GetRequiredService<CredentialProtector>();
            var raw = scope.ServiceProvider.GetRequiredService<RawStore>();
            var c = new Connection
            {
                Provider = Provider.Apple, Name = "A's Apple", Created = DateTime.UtcNow, Status = ConnectionStatus.Ready,
                BackfillCompleted = DateTime.UtcNow,
                EncryptedCredentials = protector.Protect(new AppleCredentials("i", "k", "x", "1")),
                Cursors = JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    [AppleConnector.EarliestCursor] = first.ToString("yyyy-MM-dd"),
                    [AppleConnector.LatestCursor] = today.AddDays(-1).ToString("yyyy-MM-dd")
                })
            };
            db.Connections.Add(c);
            await db.SaveChangesAsync();
            connectionId = c.Id;

            const string header = "Event Date\tSubscription Name\tSubscription Apple ID\tSubscription Group ID\tStandard Subscription Duration\t" +
                                  "Customer Price\tCustomer Currency\tDeveloper Proceeds\tProceeds Currency\tSubscriber ID\tUnits";
            foreach (var day in new[] { first, second })
            {
                var tsv = header + "\n" + $"{day:yyyy-MM-dd}\tPro\t111\t2000\t1 Month\t12.99\tNZD\t9.09\tNZD\t77001\t1\n";
                await raw.SaveAsync(c.Id, AppleNormalizer.SubscriberReport, day.ToString("yyyy-MM-dd"), JsonSerializer.Serialize(tsv), default);
            }

            await db.SaveChangesAsync();
        }

        await factory.Services.GetRequiredService<SyncRunner>()
            .RunAsync(new SyncRequest(orgA, connectionId, SyncKind.Manual, RebuildOnly: true), default);

        var client = Client();
        var token = await Token(await client.PostAsJsonAsync("/api/auth/login", new { email = "a@example.com", password = "a long enough password" }));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var runs = await client.GetFromJsonAsync<JsonElement>("/api/syncruns");
        Assert.That(runs[0].GetProperty("status").GetString(), Is.EqualTo("succeeded"), runs[0].GetProperty("log").GetString());

        var overview = await client.GetFromJsonAsync<JsonElement>("/api/metrics/overview?mode=chartMogul&basis=net");
        var kpis = overview.GetProperty("kpis").EnumerateArray().ToDictionary(k => k.GetProperty("key").GetString()!, k => k.GetProperty("value").GetDecimal());
        // Stripe's 999 gross has no net amount in that test's data, so only count what's certain: Apple's 909 is in
        Assert.That(kpis["mrr"], Is.GreaterThanOrEqualTo(909));
        Assert.That(kpis["customers"], Is.EqualTo(2));

        var connections = await client.GetFromJsonAsync<JsonElement>("/api/connections");
        var apple = connections.EnumerateArray().Single(x => x.GetProperty("provider").GetString() == "apple");
        Assert.That(apple.GetProperty("dataFrom").GetString(), Is.EqualTo(first.ToString("yyyy-MM-dd")));
    }

    [Test, Order(7)]
    public async Task Google_reports_flow_through_to_metrics()
    {
        var orgA = await OrgIdFor("a@example.com");
        long connectionId;
        var first = DateTimeOffset.UtcNow.AddDays(-40);
        var second = first.AddMonths(1);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().Set(orgA);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var protector = scope.ServiceProvider.GetRequiredService<CredentialProtector>();
            var raw = scope.ServiceProvider.GetRequiredService<RawStore>();
            var c = new Connection
            {
                Provider = Provider.Google, Name = "A's Google", Created = DateTime.UtcNow, Status = ConnectionStatus.Ready,
                BackfillCompleted = DateTime.UtcNow,
                EncryptedCredentials = protector.Protect(new GoogleCredentials("{}", "pubsite_prod_rev_1")),
                Cursors = JsonSerializer.Serialize(new Dictionary<string, string> { [GoogleConnector.AsOfCursor] = DateTime.UtcNow.ToString("O") })
            };
            db.Connections.Add(c);
            await db.SaveChangesAsync();
            connectionId = c.Id;

            var sales = "Order Number,Order Charged Date,Order Charged Timestamp,Financial Status,Product ID,Product Type,SKU ID,Currency of Sale,Item Price,Taxes Collected,Base Plan ID\n" +
                        $"GPA.9000-0000-0000-00001,{first:yyyy-MM-dd},{first.ToUnixTimeSeconds()},Charged,com.example.app,subscription,pro_monthly,NZD,8.69,1.30,monthly\n" +
                        $"GPA.9000-0000-0000-00001..0,{second:yyyy-MM-dd},{second.ToUnixTimeSeconds()},Charged,com.example.app,subscription,pro_monthly,NZD,8.69,1.30,monthly\n";
            await raw.SaveAsync(c.Id, GoogleNormalizer.SalesReport, "sales/salesreport_x.zip", JsonSerializer.Serialize(sales), default);
            await db.SaveChangesAsync();
        }

        await factory.Services.GetRequiredService<SyncRunner>()
            .RunAsync(new SyncRequest(orgA, connectionId, SyncKind.Manual, RebuildOnly: true), default);

        var client = Client();
        var token = await Token(await client.PostAsJsonAsync("/api/auth/login", new { email = "a@example.com", password = "a long enough password" }));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var runs = await client.GetFromJsonAsync<JsonElement>("/api/syncruns");
        Assert.That(runs[0].GetProperty("status").GetString(), Is.EqualTo("succeeded"), runs[0].GetProperty("log").GetString());
        Assert.That(runs[0].GetProperty("log").GetString(), Does.Contain("estimated"));

        var series = await client.GetFromJsonAsync<JsonElement>("/api/metrics/overview?mode=chartMogul&basis=gross");
        var kpis = series.GetProperty("kpis").EnumerateArray().ToDictionary(k => k.GetProperty("key").GetString()!, k => k.GetProperty("value").GetDecimal());
        Assert.That(kpis["customers"], Is.EqualTo(3), "Stripe, Apple and Google customers");
    }

    [Test, Order(8)]
    public async Task Uploaded_google_reports_are_stored_as_bucket_files_and_processed()
    {
        var client = Client();
        var token = await Token(await client.PostAsJsonAsync("/api/auth/login", new { email = "a@example.com", password = "a long enough password" }));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var connections = await client.GetFromJsonAsync<JsonElement>("/api/connections");
        var google = connections.EnumerateArray().Single(x => x.GetProperty("provider").GetString() == "google").GetProperty("id").GetInt64();
        var before = (await client.GetFromJsonAsync<JsonElement>("/api/syncruns")).GetArrayLength();

        var charged = DateTimeOffset.UtcNow.AddDays(-5);
        var csv = "Order Number,Order Charged Date,Order Charged Timestamp,Financial Status,Product ID,Product Type,SKU ID,Currency of Sale,Item Price,Taxes Collected,Base Plan ID\n" +
                  $"GPA.9000-0000-0000-00002,{charged:yyyy-MM-dd},{charged.ToUnixTimeSeconds()},Charged,com.example.app,subscription,pro_monthly,NZD,8.69,1.30,monthly\n";
        var zip = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(zip, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            await using var w = new StreamWriter(archive.CreateEntry("salesreport_202512.csv").Open());
            await w.WriteAsync(csv);
        }

        var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(zip.ToArray()), "files", "salesreport_202512 (1).zip" },
            { new StringContent("hello"), "files", "notes.txt" }
        };
        var response = await client.PostAsync($"/api/connections/{google}/upload", form);
        Assert.That(response.IsSuccessStatusCode, Is.True, await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.That(result.GetProperty("imported").GetArrayLength(), Is.EqualTo(1));
        Assert.That(result.GetProperty("skipped")[0].GetString(), Is.EqualTo("notes.txt"));
        Assert.That(result.GetProperty("queued").GetBoolean(), Is.True);

        // The rebuild runs in the background
        JsonElement runs = default;
        for (var i = 0; i < 100; i++)
        {
            runs = await client.GetFromJsonAsync<JsonElement>("/api/syncruns");
            if (runs.GetArrayLength() > before && runs[0].GetProperty("status").GetString() != "running")
            {
                break;
            }

            await Task.Delay(100);
        }

        Assert.That(runs[0].GetProperty("status").GetString(), Is.EqualTo("succeeded"), runs[0].GetProperty("log").GetString());

        await using var scope = factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Set(await OrgIdFor("a@example.com"));
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.That(await db.RawImports.AnyAsync(r => r.ConnectionId == google && r.ExternalId == "sales/salesreport_202512.zip"), Is.True);
        Assert.That(await db.Customers.AnyAsync(c => c.ExternalId == "GPA.9000-0000-0000-00002"), Is.True);
    }

    [Test, Order(9)]
    public async Task Apple_histories_replace_the_reports_and_link_backend_users()
    {
        var client = Client();
        var token = await Token(await client.PostAsJsonAsync("/api/auth/login", new { email = "a@example.com", password = "a long enough password" }));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var connections = await client.GetFromJsonAsync<JsonElement>("/api/connections");
        long Id(string provider) => connections.EnumerateArray().Single(x => x.GetProperty("provider").GetString() == provider).GetProperty("id").GetInt64();
        var apple = Id("apple");

        // Checked before anything is stored or Apple is called
        var wrongStore = await client.PostAsync($"/api/connections/{Id("google")}/user-links",
            new MultipartFormDataContent { { new StringContent("store,token,user_id\napple,1,2\n"), "file", "ids.csv" } });
        Assert.That(wrongStore.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var noRows = await client.PostAsync($"/api/connections/{apple}/user-links",
            new MultipartFormDataContent { { new StringContent("id,name\n1,x\n"), "file", "ids.csv" } });
        Assert.That(noRows.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var badKey = await client.PostAsJsonAsync($"/api/connections/{apple}/apple-history-key",
            new { inAppKeyId = "K", inAppPrivateKey = "not a key", bundleId = "com.example" });
        Assert.That(badKey.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var orgA = await OrgIdFor("a@example.com");
        var started = DateTimeOffset.UtcNow.AddYears(-3);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().Set(orgA);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var raw = scope.ServiceProvider.GetRequiredService<RawStore>();
            var history = JsonSerializer.Serialize(Enumerable.Range(0, 4).Select(i => new Dictionary<string, object>
            {
                ["transactionId"] = $"{9100 + i}", ["originalTransactionId"] = "9100", ["productId"] = "pro.year",
                ["type"] = "Auto-Renewable Subscription", ["environment"] = "Production", ["inAppOwnershipType"] = "PURCHASED",
                ["purchaseDate"] = started.AddYears(i).ToUnixTimeMilliseconds(), ["originalPurchaseDate"] = started.ToUnixTimeMilliseconds(),
                ["expiresDate"] = started.AddYears(i + 1).ToUnixTimeMilliseconds(), ["price"] = 79990, ["currency"] = "NZD"
            }));
            await raw.SaveAsync(apple, AppleHistoryNormalizer.TransactionHistory, "9100", history, default);
            await raw.SaveAsync(apple, AppleHistoryNormalizer.UserLinks, "csv",
                JsonSerializer.Serialize("store,token,user_id\napple,9100,4242\n"), default);
            var c = await db.Connections.SingleAsync(x => x.Id == apple);
            var cursors = JsonSerializer.Deserialize<Dictionary<string, string>>(c.Cursors)!;
            cursors[AppleConnector.HistoryCursor] = DateTime.UtcNow.ToString("yyyy-MM-dd");
            c.Cursors = JsonSerializer.Serialize(cursors);
            await db.SaveChangesAsync();
        }

        await factory.Services.GetRequiredService<SyncRunner>()
            .RunAsync(new SyncRequest(orgA, apple, SyncKind.Manual, RebuildOnly: true), default);

        var runs = await client.GetFromJsonAsync<JsonElement>("/api/syncruns");
        Assert.That(runs[0].GetProperty("status").GetString(), Is.EqualTo("succeeded"), runs[0].GetProperty("log").GetString());
        var customer = await client.GetFromJsonAsync<JsonElement>("/api/customers?search=4242");
        Assert.That(customer.GetProperty("items")[0].GetProperty("appUserId").GetString(), Is.EqualTo("4242"));

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().Set(orgA);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            // The history replaced the reports' subscriber
            Assert.That(await db.Customers.AnyAsync(x => x.ConnectionId == apple && x.ExternalId == "77001"), Is.False);
            Assert.That(await db.Transactions.CountAsync(x => x.ConnectionId == apple), Is.EqualTo(4));
        }

        var dto = (await client.GetFromJsonAsync<JsonElement>("/api/connections")).EnumerateArray()
            .Single(x => x.GetProperty("id").GetInt64() == apple);
        Assert.That(dto.GetProperty("dataFrom").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(dto.GetProperty("historyFetched").ValueKind, Is.EqualTo(JsonValueKind.String));
        Assert.That(dto.GetProperty("hasHistoryKey").GetBoolean(), Is.False);

        // The breakdown adds up, and the history's annual renewals aren't new business
        var breakdown = await client.GetFromJsonAsync<JsonElement>("/api/metrics/breakdown?period=last30Days&mode=linked&basis=gross");
        var lines = breakdown.GetProperty("lines").EnumerateArray().ToList();
        Assert.That(lines.Select(l => l.GetProperty("type").GetString()),
            Is.EqualTo(new[] { "New", "Expansion", "Contraction", "Churn", "Reactivation", "Fx" }));
        Assert.That(breakdown.GetProperty("net").GetInt64(), Is.EqualTo(lines.Sum(l => l.GetProperty("amount").GetInt64())));
        Assert.That(breakdown.GetProperty("scheduledCount").GetInt32(), Is.GreaterThanOrEqualTo(0));

        // Each line's customers add up to it, and a linked customer opens to one of their store customers
        var year = await client.GetFromJsonAsync<JsonElement>("/api/metrics/breakdown?period=thisYear&mode=linked&basis=gross");
        foreach (var line in year.GetProperty("lines").EnumerateArray())
        {
            var type = line.GetProperty("type").GetString();
            var people = await client.GetFromJsonAsync<JsonElement>($"/api/metrics/breakdown/customers?type={type}&period=thisYear&mode=linked&basis=gross");
            Assert.That(people.EnumerateArray().Sum(p => p.GetProperty("amount").GetInt64()), Is.EqualTo(line.GetProperty("amount").GetInt64()), type);
            Assert.That(people.EnumerateArray().Select(p => p.GetProperty("customerKey").GetString()).Distinct().Count(),
                Is.EqualTo(line.GetProperty("customers").GetInt32()), type);
            Assert.That(people.EnumerateArray().All(p => p.GetProperty("customerId").ValueKind == JsonValueKind.Number), Is.True, type);
        }

        // Platforms: one row per platform with data, adding up to the whole
        var platforms = await client.GetFromJsonAsync<JsonElement>("/api/metrics/platforms?mode=chartMogul&basis=gross");
        var rows = platforms.GetProperty("platforms").EnumerateArray().ToList();
        Assert.That(rows.Select(r => r.GetProperty("source").GetString()), Does.Contain("apple"));
        var overview = await client.GetFromJsonAsync<JsonElement>("/api/metrics/overview?mode=chartMogul&basis=gross");
        var kpis = overview.GetProperty("kpis").EnumerateArray().ToDictionary(k => k.GetProperty("key").GetString()!, k => k.GetProperty("value").GetDecimal());
        Assert.That(rows.Sum(r => r.GetProperty("subscriptions").GetInt32()), Is.EqualTo((int)kpis["subscriptions"]));
        Assert.That(rows.Sum(r => r.GetProperty("mrr").GetInt64()), Is.EqualTo((long)kpis["mrr"]));
        var appleRow = rows.Single(r => r.GetProperty("source").GetString() == "apple");
        Assert.That(appleRow.GetProperty("annual").GetInt32(), Is.EqualTo(1), "the history's subscription is yearly");

        // Payouts: the history's renewals are paid in Apple fiscal months
        var payouts = await client.GetFromJsonAsync<JsonElement>("/api/payouts?months=36");
        var applePayouts = payouts.GetProperty("payouts").EnumerateArray().Where(p => p.GetProperty("source").GetString() == "apple").ToList();
        Assert.That(applePayouts, Is.Not.Empty);
        Assert.That(applePayouts.All(p => p.GetProperty("label").GetString()!.StartsWith("Fiscal ")), Is.True);
        Assert.That(applePayouts.All(p => p.GetProperty("total").GetInt64() == p.GetProperty("earned").GetInt64() + p.GetProperty("expected").GetInt64()), Is.True);

        // Monthly rows clip to the dates asked for, and the stores' MRR adds up to the whole
        var from = DateTime.UtcNow.AddMonths(-3).ToString("yyyy-MM-13");
        var monthly = await client.GetFromJsonAsync<JsonElement>($"/api/metrics/monthly?from={from}&mode=chartMogul");
        Assert.That(monthly[0].GetProperty("start").GetString(), Is.EqualTo(from));
        var bySource = await client.GetFromJsonAsync<JsonElement>(
            $"/api/metrics/monthly?from={from}&mode=chartMogul&source=apple&source=stripe&source=google");
        Assert.That(bySource.EnumerateArray().Select(r => r.GetProperty("mrr").GetInt64()),
            Is.EqualTo(monthly.EnumerateArray().Select(r => r.GetProperty("mrr").GetInt64())));
        var appleMonthly = await client.GetFromJsonAsync<JsonElement>($"/api/metrics/monthly?from={from}&mode=chartMogul&source=apple");
        Assert.That(appleMonthly.EnumerateArray().Last().GetProperty("mrr").GetInt64(), Is.GreaterThan(0));

        // Compared with the app: the plain id export has no status, so nothing is current there and the paying
        // subscription shows up on appcharts' side, with its app user
        var reconcile = await client.GetFromJsonAsync<JsonElement>("/api/reconcile");
        Assert.That(reconcile.GetProperty("uploaded").ValueKind, Is.EqualTo(JsonValueKind.String));
        Assert.That(reconcile.GetProperty("hasStatus").GetBoolean(), Is.False);
        Assert.That(reconcile.GetProperty("uploadConnectionId").GetInt64(), Is.EqualTo(apple));
        var appleSummary = reconcile.GetProperty("summary").EnumerateArray().Single(x => x.GetProperty("store").GetString() == "apple");
        Assert.That(appleSummary.GetProperty("appChartsPaying").GetInt32(), Is.EqualTo(1));
        var diff = reconcile.GetProperty("differences").EnumerateArray().Single(x => x.GetProperty("token").GetString() == "9100");
        Assert.That(diff.GetProperty("side").GetString(), Is.EqualTo("appChartsOnly"));
        Assert.That(diff.GetProperty("reason").GetString(), Is.EqualTo("backendNotCurrent"));
        Assert.That(diff.GetProperty("appUserId").GetString(), Is.EqualTo("4242"));
        Assert.That(diff.GetProperty("paidThrough").ValueKind, Is.EqualTo(JsonValueKind.String));

        var appleOnly = await client.GetFromJsonAsync<JsonElement>("/api/metrics/breakdown?period=thisYear&mode=linked&basis=gross&source=apple");
        Assert.That(appleOnly.GetProperty("lines")[0].GetProperty("customers").GetInt32(),
            Is.LessThanOrEqualTo(year.GetProperty("lines")[0].GetProperty("customers").GetInt32()));
    }

    [Test, Order(10)]
    public async Task Members_view_but_cannot_change_connections_and_removal_is_immediate()
    {
        var owner = Client();
        var ownerToken = await Token(await owner.PostAsJsonAsync("/api/auth/login", new { email = "a@example.com", password = "a long enough password" }));
        owner.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ownerToken);
        var added = await owner.PostAsJsonAsync("/api/org/members", new { email = "m@example.com", name = "Member", password = "a long enough password" });
        Assert.That(added.IsSuccessStatusCode, Is.True, await added.Content.ReadAsStringAsync());
        var memberId = (await added.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("userId").GetInt64();

        var member = Client();
        var memberToken = await Token(await member.PostAsJsonAsync("/api/auth/login", new { email = "m@example.com", password = "a long enough password" }));
        member.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", memberToken);

        Assert.That((await member.GetAsync("/api/connections")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var create = await member.PostAsJsonAsync("/api/connections", new { provider = "stripe", name = "x", credentials = new { apiKey = "rk_test_x" } });
        Assert.That(create.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

        Assert.That((await owner.DeleteAsync($"/api/org/members/{memberId}")).IsSuccessStatusCode, Is.True);
        Assert.That((await member.GetAsync("/api/connections")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized),
            "a still-valid access token stops working once the member is removed");
    }

    [Test, Order(11)]
    public async Task Changing_password_keeps_this_session_and_ends_others()
    {
        var other = Client();
        await Token(await other.PostAsJsonAsync("/api/auth/login", new { email = "a@example.com", password = "a long enough password" }));

        var me = Client();
        var token = await Token(await me.PostAsJsonAsync("/api/auth/login", new { email = "a@example.com", password = "a long enough password" }));
        me.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var changed = await me.PostAsJsonAsync("/api/auth/password", new { currentPassword = "a long enough password", newPassword = "another long password" });
        Assert.That(changed.IsSuccessStatusCode, Is.True, await changed.Content.ReadAsStringAsync());

        Assert.That((await me.PostAsync("/api/auth/refresh", null)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await other.PostAsync("/api/auth/refresh", null)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        // Put it back for any later test
        var restore = await me.PostAsJsonAsync("/api/auth/password", new { currentPassword = "another long password", newPassword = "a long enough password" });
        Assert.That(restore.IsSuccessStatusCode, Is.True);
    }

    [Test, Order(12)]
    public async Task A_google_sale_from_the_app_backend_feed_counts_as_pending_until_the_report_has_it()
    {
        var orgA = await OrgIdFor("a@example.com");
        var at = DateTime.UtcNow.AddHours(-1);
        long googleId;
        string? authorization = null;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().Set(orgA);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var protector = scope.ServiceProvider.GetRequiredService<CredentialProtector>();
            var backend = new Connection { Provider = Provider.Backend, Name = "App backend", EncryptedCredentials = protector.Protect(new BackendCredentials("https://backend.test/appcharts/events", "feed-key")), Created = DateTime.UtcNow, Status = ConnectionStatus.Ready, BackfillCompleted = DateTime.UtcNow };
            var google = new Connection { Provider = Provider.Google, Name = "Google", EncryptedCredentials = protector.Protect(new GoogleCredentials("{}", "gs://b")), Created = DateTime.UtcNow, Status = ConnectionStatus.Ready, BackfillCompleted = DateTime.UtcNow };
            db.Connections.AddRange(backend, google);
            await db.SaveChangesAsync();
            googleId = google.Id;

            var body = JsonSerializer.Serialize(new { subscriptionNotification = new { notificationType = 4, purchaseToken = "tok-1", subscriptionId = "pro" } });
            var purchase = JsonSerializer.Serialize(new
            {
                latestOrderId = "GPA.5555-0000-0000-00001",
                lineItems = new[] { new { productId = "pro", expiryTime = at.AddMonths(1).ToString("O"), offerDetails = new { basePlanId = "monthly" },
                    autoRenewingPlan = new { recurringPrice = new { currencyCode = "NZD", units = "14", nanos = 990000000 } } } }
            });
            var feed = JsonSerializer.Serialize(new { events = new[] { new { id = "e1", store = "google", created = at.ToString("yyyy-MM-ddTHH:mm:ss"), body, purchase } }, hasMore = false });
            var connector = new BackendConnector(protector, new FakeFactory(r =>
            {
                authorization = r.Headers.Authorization?.ToString();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(feed) };
            }), db);
            var cursors = new Dictionary<string, string>();
            var context = new FetchContext
            {
                Connection = backend, Backfill = false, Kind = SyncKind.Feed, Cursors = cursors, Note = _ => { },
                SaveCheckpointAsync = () => db.SaveChangesAsync()
            };
            await connector.FetchAsync(context, default);
            Assert.That((context.Fetched, context.Changed), Is.EqualTo((1, 1)));
            Assert.That(cursors[BackendConnector.AfterCursor], Is.EqualTo("e1"));
            await connector.FetchAsync(context, default);
            Assert.That(context.Changed, Is.EqualTo(1), "an event already read isn't stored twice");
        }

        Assert.That(authorization, Is.EqualTo("Bearer feed-key"));
        var runner = factory.Services.GetRequiredService<SyncRunner>();
        await runner.RunAsync(new SyncRequest(orgA, googleId, SyncKind.Feed, RebuildOnly: true), default);

        var client = Client();
        var token = await Token(await client.PostAsJsonAsync("/api/auth/login", new { email = "a@example.com", password = "a long enough password" }));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var overview = await client.GetFromJsonAsync<JsonElement>("/api/metrics/overview?mode=chartMogul&basis=gross");
        var pending = overview.GetProperty("pending");
        Assert.That(pending.GetProperty("payments").GetInt32(), Is.EqualTo(1));
        Assert.That(pending.GetProperty("mrr").GetInt64(), Is.EqualTo(1499));
        Assert.That(pending.GetProperty("sources")[0].GetProperty("source").GetString(), Is.EqualTo("google"));
        var googleMrr = await client.GetFromJsonAsync<JsonElement>("/api/metrics/platforms?mode=chartMogul&basis=gross");
        Assert.That(googleMrr.ToString(), Does.Contain("google"), "the pending sale counts toward Google's MRR");

        // The sales report arrives with the same order: it replaces the pending payment
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().Set(orgA);
            var raw = scope.ServiceProvider.GetRequiredService<RawStore>();
            const string header = "Order Number,Order Charged Date,Order Charged Timestamp,Financial Status,Device Model,Product Title,Product ID," +
                                  "Product Type,SKU ID,Currency of Sale,Item Price,Taxes Collected,Charged Amount,City of Buyer,State of Buyer," +
                                  "Postal Code of Buyer,Country of Buyer,Base Plan ID,Offer ID";
            var row = $"GPA.5555-0000-0000-00001,{at:yyyy-MM-dd},{new DateTimeOffset(at).ToUnixTimeSeconds()},Charged,pixel,Pro,com.example.app,subscription,pro,NZD,13.04,1.95,14.99,,,,NZ,monthly,";
            await raw.SaveAsync(googleId, GoogleNormalizer.SalesReport, "salesreport_test.csv", JsonSerializer.Serialize(header + "\n" + row + "\n"), default);
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().SaveChangesAsync();
        }

        await runner.RunAsync(new SyncRequest(orgA, googleId, SyncKind.Manual, RebuildOnly: true), default);
        overview = await client.GetFromJsonAsync<JsonElement>("/api/metrics/overview?mode=chartMogul&basis=gross");
        Assert.That(overview.TryGetProperty("pending", out var p) ? p.ValueKind : JsonValueKind.Null, Is.EqualTo(JsonValueKind.Null));
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().Set(orgA);
            var t = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Transactions.SingleAsync(x => x.ConnectionId == googleId);
            Assert.That((t.ExternalId, t.Verified, t.Provenance), Is.EqualTo(("GPA.5555-0000-0000-00001", true, Provenance.Report)));
        }
    }

    [Test, Order(13)]
    public async Task The_owner_sets_the_reporting_currency_and_time_zone()
    {
        var owner = Client();
        var token = await Token(await owner.PostAsJsonAsync("/api/auth/login", new { email = "a@example.com", password = "a long enough password" }));
        owner.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        var org = await owner.GetFromJsonAsync<JsonElement>("/api/org");
        Assert.That((org.GetProperty("reportingCurrency").GetString(), org.GetProperty("timeZone").GetString()),
            Is.EqualTo(("NZD", "Pacific/Auckland")), "as chosen at setup");

        var unknown = await owner.PutAsJsonAsync("/api/org", new { name = "Org A", reportingCurrency = "XYZ" });
        Assert.That(unknown.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var badZone = await owner.PutAsJsonAsync("/api/org", new { name = "Org A", timeZone = "Middle/Earth" });
        Assert.That(badZone.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var nameOnly = await owner.PutAsJsonAsync("/api/org", new { name = "Org A" });
        Assert.That((await nameOnly.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reportingCurrency").GetString(), Is.EqualTo("NZD"),
            "an older client that sends only the name leaves the currency alone");

        var changed = await owner.PutAsJsonAsync("/api/org", new { name = "Org A", reportingCurrency = "usd", timeZone = "Europe/London" });
        Assert.That(changed.IsSuccessStatusCode, Is.True, await changed.Content.ReadAsStringAsync());
        var dto = await changed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.That((dto.GetProperty("reportingCurrency").GetString(), dto.GetProperty("timeZone").GetString()), Is.EqualTo(("USD", "Europe/London")));

        var restore = await owner.PutAsJsonAsync("/api/org", new { name = "Org A", reportingCurrency = "NZD", timeZone = "Pacific/Auckland" });
        Assert.That(restore.IsSuccessStatusCode, Is.True);

        var noId = await owner.PutAsJsonAsync("/api/org", new { name = "Org A", userUrl = "https://admin.example.com/users" });
        Assert.That(noId.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "the link needs {id}");
        var link = await owner.PutAsJsonAsync("/api/org", new { name = "Org A", userUrl = "https://admin.example.com/users/{id}" });
        Assert.That((await link.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("userUrl").GetString(), Is.EqualTo("https://admin.example.com/users/{id}"));
        var cleared = await owner.PutAsJsonAsync("/api/org", new { name = "Org A", userUrl = "" });
        Assert.That((await cleared.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("userUrl").ValueKind, Is.EqualTo(JsonValueKind.Null));
    }

    [Test, Order(14)]
    public async Task A_user_adds_a_second_app_and_switches_between_them()
    {
        var owner = Client();
        var first = await Token(await owner.PostAsJsonAsync("/api/auth/login", new { email = "a@example.com", password = "a long enough password" }));
        owner.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", first);
        var firstAppId = await OrgIdFor("a@example.com");

        var noName = await owner.PostAsJsonAsync("/api/apps", new { name = "  " });
        Assert.That(noName.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var badCurrency = await owner.PostAsJsonAsync("/api/apps", new { name = "Second app", reportingCurrency = "XYZ" });
        Assert.That(badCurrency.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        // Adding an app signs in to it
        var second = await Token(await owner.PostAsJsonAsync("/api/apps", new { name = "Second app", reportingCurrency = "AUD", timeZone = "Australia/Sydney" }));
        owner.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", second);
        var org = await owner.GetFromJsonAsync<JsonElement>("/api/org");
        Assert.That((org.GetProperty("name").GetString(), org.GetProperty("reportingCurrency").GetString()), Is.EqualTo(("Second app", "AUD")));
        Assert.That((await owner.GetFromJsonAsync<JsonElement>("/api/connections")).GetArrayLength(), Is.Zero, "a new app starts empty");

        var apps = await owner.GetFromJsonAsync<JsonElement>("/api/apps");
        Assert.That(apps.EnumerateArray().Select(a => (a.GetProperty("name").GetString(), a.GetProperty("role").GetString(), a.GetProperty("current").GetBoolean())),
            Is.EquivalentTo(new[] { ("Org A", "Owner", false), ("Second app", "Owner", true) }));
        var secondAppId = apps.EnumerateArray().Single(a => a.GetProperty("current").GetBoolean()).GetProperty("id").GetInt64();

        // The refresh cookie follows the app
        var refreshed = await Token(await owner.PostAsync("/api/auth/refresh", null));
        owner.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", refreshed);
        Assert.That((await owner.GetFromJsonAsync<JsonElement>("/api/org")).GetProperty("name").GetString(), Is.EqualTo("Second app"));

        // Only to apps you're in
        var orgB = await OrgIdFor("b@example.com");
        var notMine = await owner.PostAsJsonAsync("/api/auth/switch", new { appId = orgB });
        Assert.That(notMine.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        var back = await Token(await owner.PostAsJsonAsync("/api/auth/switch", new { appId = firstAppId }));
        owner.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", back);
        Assert.That((await owner.GetFromJsonAsync<JsonElement>("/api/org")).GetProperty("name").GetString(), Is.EqualTo("Org A"));
        var afterSwitch = await Token(await owner.PostAsync("/api/auth/refresh", null));
        owner.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", afterSwitch);
        Assert.That((await owner.GetFromJsonAsync<JsonElement>("/api/org")).GetProperty("name").GetString(), Is.EqualTo("Org A"), "switching replaced the refresh cookie");

        // Someone who already uses another app is added by email alone
        await Token(await owner.PostAsJsonAsync("/api/auth/switch", new { appId = secondAppId }));
        var noPassword = await owner.PostAsJsonAsync("/api/org/members", new { email = "new@example.com" });
        Assert.That(noPassword.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a new user needs a name and password");
        owner.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await Token(await owner.PostAsync("/api/auth/refresh", null)));
        var added = await owner.PostAsJsonAsync("/api/org/members", new { email = "b@example.com" });
        Assert.That(added.IsSuccessStatusCode, Is.True, await added.Content.ReadAsStringAsync());
        var again = await owner.PostAsJsonAsync("/api/org/members", new { email = "b@example.com" });
        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var b = Client();
        b.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            await Token(await b.PostAsJsonAsync("/api/auth/login", new { email = "b@example.com", password = "a long enough password" })));
        var bApps = await b.GetFromJsonAsync<JsonElement>("/api/apps");
        Assert.That(bApps.EnumerateArray().Select(a => (a.GetProperty("name").GetString(), a.GetProperty("role").GetString())),
            Is.EquivalentTo(new[] { ("Org B", "Owner"), ("Second app", "Member") }));
        b.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            await Token(await b.PostAsJsonAsync("/api/auth/switch", new { appId = secondAppId })));
        Assert.That((await b.GetFromJsonAsync<JsonElement>("/api/org")).GetProperty("name").GetString(), Is.EqualTo("Second app"));
        Assert.That((await b.GetStringAsync("/api/customers?search=secret")), Does.Not.Contain("secret@b.example"), "Org B's data stays in Org B");

        // Removing them from the second app leaves their own app and login alone
        Assert.That((await owner.DeleteAsync($"/api/org/members/{(await added.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("userId").GetInt64()}")).IsSuccessStatusCode, Is.True);
        var bAgain = await Client().PostAsJsonAsync("/api/auth/login", new { email = "b@example.com", password = "a long enough password" });
        Assert.That(bAgain.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test, Order(15)]
    public async Task Subscriptions_set_to_cancel_come_from_stripe_and_the_feeds_notifications()
    {
        var orgB = await OrgIdFor("b@example.com");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().Set(orgB);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var feedConnection = new Connection { Provider = Provider.Backend, Name = "Feed", EncryptedCredentials = "x", Created = DateTime.UtcNow };
            db.Connections.Add(feedConnection);
            await db.SaveChangesAsync();
            StoreEvent E(string id, Provider store, string token, string type, string? order, int daysAgo) => new()
            {
                ConnectionId = feedConnection.Id, ExternalId = id, Store = store, Token = token, Type = type, TransactionId = order,
                Received = DateTime.UtcNow.AddDays(-daysAgo)
            };
            db.StoreEvents.AddRange(
                E("1", Provider.Apple, "1000", "SUBSCRIBED/INITIAL_BUY", "1000", 40),
                E("2", Provider.Apple, "1000", "DID_CHANGE_RENEWAL_STATUS/AUTO_RENEW_DISABLED", "1000", 3),
                E("3", Provider.Google, "tok", "4", "GPA.1111-2222-3333-44444", 40),
                E("4", Provider.Google, "tok", "3", "GPA.1111-2222-3333-44444..0", 2));

            var customer = await db.Customers.SingleAsync(c => c.ExternalId == "cus_b");
            var paying = new Subscription
            {
                ConnectionId = customer.ConnectionId, CustomerId = customer.Id, Source = Provider.Stripe, ExternalId = "sub_cancel",
                Plan = "Pro", Interval = BillingInterval.Month, Status = SubscriptionStatus.Cancelled, Started = DateTime.UtcNow.AddMonths(-2),
                CancelRequested = DateTime.UtcNow.AddDays(-1)
            };
            var trial = new Subscription
            {
                ConnectionId = customer.ConnectionId, CustomerId = customer.Id, Source = Provider.Stripe, ExternalId = "sub_trial",
                Plan = "Pro", Interval = BillingInterval.Month, Status = SubscriptionStatus.Trialing, Started = DateTime.UtcNow.AddDays(-2),
                TrialEnd = DateTime.UtcNow.AddDays(5), CancelRequested = DateTime.UtcNow.AddDays(-1)
            };
            db.Subscriptions.AddRange(paying, trial);
            await db.SaveChangesAsync();
            db.MrrSegments.Add(new MrrSegment
            {
                Mode = MetricsMode.Linked, SubscriptionId = paying.Id, CustomerKey = "x", Source = Provider.Stripe,
                Start = today.AddDays(-20), End = today.AddDays(10), MrrGross = 1500, MrrNet = 1400, NativeKey = "x"
            });
            await db.SaveChangesAsync();

            var feed = scope.ServiceProvider.GetRequiredService<BackendFeed>();
            Assert.That((await feed.RenewalOffAsync(Provider.Apple, default)).Keys, Is.EquivalentTo(new[] { "1000" }));
            Assert.That((await feed.RenewalOffAsync(Provider.Google, default)).Keys, Is.EquivalentTo(new[] { "GPA.1111-2222-3333-44444" }),
                "Google is keyed by the purchase's base order id");
        }

        var b = Client();
        b.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            await Token(await b.PostAsJsonAsync("/api/auth/login", new { email = "b@example.com", password = "a long enough password" })));
        var result = await b.GetFromJsonAsync<JsonElement>("/api/metrics/cancellations");
        Assert.That((result.GetProperty("paying").GetInt32(), result.GetProperty("mrr").GetInt64(), result.GetProperty("trials").GetInt32()),
            Is.EqualTo((1, 1500L, 1)));
        Assert.That(result.GetProperty("storesCovered").GetBoolean(), Is.True);
        var rows = result.GetProperty("rows").EnumerateArray().ToList();
        Assert.That(rows.Select(r => r.GetProperty("trial").GetBoolean()), Is.EqualTo(new[] { true, false }), "soonest to end first");
        Assert.That(rows[1].GetProperty("ends").GetString(), Is.EqualTo(today.AddDays(10).ToString("yyyy-MM-dd")));
        var net = await b.GetFromJsonAsync<JsonElement>("/api/metrics/cancellations?basis=net");
        Assert.That(net.GetProperty("mrr").GetInt64(), Is.EqualTo(1400));
    }

    [Test, Order(16)]
    public async Task Ai_sessions_give_an_agent_read_only_data_until_ended()
    {
        var b = Client();
        var userToken = await Token(await b.PostAsJsonAsync("/api/auth/login", new { email = "b@example.com", password = "a long enough password" }));
        b.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", userToken);

        Assert.That((await b.PostAsJsonAsync("/api/ai-sessions", new { hours = 100 })).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var started = await b.PostAsJsonAsync("/api/ai-sessions", new { hours = 1, label = "Growth question" });
        Assert.That(started.StatusCode, Is.EqualTo(HttpStatusCode.OK), await started.Content.ReadAsStringAsync());
        var body = await started.Content.ReadFromJsonAsync<JsonElement>();
        var agentToken = body.GetProperty("token").GetString()!;
        var sessionId = body.GetProperty("session").GetProperty("id").GetInt64();
        Assert.That(body.GetProperty("guideUrl").GetString(), Does.EndWith("/api/agent/guide"));

        var agent = Client();
        agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", agentToken);
        var guide = await agent.GetAsync("/api/agent/guide");
        Assert.That(guide.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(guide.Content.Headers.ContentType?.MediaType, Is.EqualTo("text/markdown"));
        Assert.That(await guide.Content.ReadAsStringAsync(), Does.Contain("The data stays here").And.Contain("Org B"));

        var summary = await agent.GetFromJsonAsync<JsonElement>("/api/agent/summary");
        Assert.That(summary.GetProperty("app").GetString(), Is.EqualTo("Org B"));

        var plans = await agent.GetFromJsonAsync<JsonElement>("/api/agent/plans");
        var pro = plans.GetProperty("plans").EnumerateArray().Single(p => p.GetProperty("plan").GetString() == "Pro");
        Assert.That((pro.GetProperty("subscriptions").GetInt32(), pro.GetProperty("setToCancel").GetInt32(), pro.GetProperty("trialing").GetInt32(),
            pro.GetProperty("mrr").GetInt64()), Is.EqualTo((1, 1, 1, 1500L)));
        Assert.That((await b.GetFromJsonAsync<JsonElement>("/api/metrics/plans")).GetProperty("mrr").GetInt64(), Is.EqualTo(1500),
            "the Plans page reads the same");

        var customers = await agent.GetAsync("/api/agent/customers?limit=1");
        var customersText = await customers.Content.ReadAsStringAsync();
        Assert.That(customers.StatusCode, Is.EqualTo(HttpStatusCode.OK), customersText);
        Assert.That(customersText, Does.Not.Contain("secret@b.example").And.Not.Contain("cus_b"), "nothing that identifies a person");
        var cancellations = await agent.GetAsync("/api/agent/cancellations");
        Assert.That(await cancellations.Content.ReadAsStringAsync(), Does.Not.Contain("secret@b.example"));

        var subs = await agent.GetFromJsonAsync<JsonElement>("/api/agent/subscriptions?limit=1");
        Assert.That(subs.GetProperty("rows").GetArrayLength(), Is.EqualTo(1));
        var next = subs.GetProperty("next").GetString();
        Assert.That(next, Is.Not.Null, "more than one subscription, so there's a next page");
        var page2 = await agent.GetFromJsonAsync<JsonElement>($"/api/agent/subscriptions?limit=1&cursor={next}");
        Assert.That(page2.GetProperty("rows")[0].GetProperty("id").GetInt64(), Is.GreaterThan(subs.GetProperty("rows")[0].GetProperty("id").GetInt64()));
        Assert.That((await agent.GetAsync("/api/agent/transactions?from=2000-01-01")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await agent.GetAsync("/api/agent/movements")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await agent.GetAsync("/api/agent/daily?bySource=true")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await agent.GetAsync("/api/agent/monthly")).StatusCode, Is.EqualTo(HttpStatusCode.OK));

        // The agent token works nowhere else, and the sign-in token doesn't work for the agent endpoints
        Assert.That((await agent.GetAsync("/api/metrics/overview")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await agent.GetAsync("/api/connections")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await agent.PostAsJsonAsync("/api/ai-sessions", new { hours = 24 })).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await b.GetAsync("/api/agent/summary")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        var listed = (await b.GetFromJsonAsync<JsonElement>("/api/ai-sessions")).EnumerateArray().Single(s => s.GetProperty("id").GetInt64() == sessionId);
        Assert.That(listed.GetProperty("open").GetBoolean(), Is.True);
        Assert.That(listed.GetProperty("requests").GetInt32(), Is.GreaterThanOrEqualTo(10));

        var a = Client();
        a.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            await Token(await a.PostAsJsonAsync("/api/auth/login", new { email = "a@example.com", password = "a long enough password" })));
        Assert.That((await a.DeleteAsync($"/api/ai-sessions/{sessionId}")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "another app's session");

        Assert.That((await b.DeleteAsync($"/api/ai-sessions/{sessionId}")).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That((await agent.GetAsync("/api/agent/summary")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "ending it cuts the agent off");
        var ended = (await b.GetFromJsonAsync<JsonElement>("/api/ai-sessions")).EnumerateArray().Single(s => s.GetProperty("id").GetInt64() == sessionId);
        Assert.That(ended.GetProperty("open").GetBoolean(), Is.False);
    }

    [Test, Order(17)]
    public async Task Stopping_chartmogul_keeps_its_links_wipes_the_key_and_never_fetches_again()
    {
        var orgB = await OrgIdFor("b@example.com");
        long cmId, stripeId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().Set(orgB);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var protector = scope.ServiceProvider.GetRequiredService<CredentialProtector>();
            var cm = new Connection
            {
                Provider = Provider.ChartMogul, Name = "ChartMogul links", Status = ConnectionStatus.Ready, Created = DateTime.UtcNow,
                BackfillCompleted = DateTime.UtcNow, EncryptedCredentials = protector.Protect(new ChartMogulCredentials("cm_secret_key"))
            };
            db.Connections.Add(cm);
            await db.SaveChangesAsync();
            await scope.ServiceProvider.GetRequiredService<RawStore>().SaveAsync(cm.Id, ChartMogulConnector.GoogleLinks, "links",
                JsonSerializer.Serialize(new Dictionary<string, string> { ["GPA.1"] = "u1", ["GPA.2"] = "u2" }), default);
            await db.SaveChangesAsync();
            cmId = cm.Id;
            stripeId = (await db.Connections.FirstAsync(c => c.Provider == Provider.Stripe)).Id;
        }

        var b = Client();
        b.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            await Token(await b.PostAsJsonAsync("/api/auth/login", new { email = "b@example.com", password = "a long enough password" })));
        var before = (await b.GetFromJsonAsync<JsonElement>("/api/connections")).EnumerateArray().Single(c => c.GetProperty("id").GetInt64() == cmId);
        Assert.That(before.GetProperty("links").GetInt32(), Is.EqualTo(2));

        Assert.That((await b.PostAsync($"/api/connections/{stripeId}/stop-sync", null)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest),
            "only ChartMogul links can be stopped");
        var stopped = await b.PostAsync($"/api/connections/{cmId}/stop-sync", null);
        Assert.That(stopped.StatusCode, Is.EqualTo(HttpStatusCode.OK), await stopped.Content.ReadAsStringAsync());
        var dto = await stopped.Content.ReadFromJsonAsync<JsonElement>();
        Assert.That(dto.GetProperty("syncStopped").ValueKind, Is.EqualTo(JsonValueKind.String));
        Assert.That(dto.GetProperty("links").GetInt32(), Is.EqualTo(2));

        Assert.That((await b.PostAsync($"/api/connections/{cmId}/sync", null)).StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        Assert.That((await b.PostAsync($"/api/connections/{cmId}/backfill", null)).StatusCode, Is.EqualTo(HttpStatusCode.Conflict));

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().Set(orgB);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var cm = await db.Connections.AsNoTracking().SingleAsync(c => c.Id == cmId);
            Assert.That(scope.ServiceProvider.GetRequiredService<CredentialProtector>().Unprotect<ChartMogulCredentials>(cm.EncryptedCredentials).ApiKey,
                Is.Empty, "the key is wiped");
            Assert.That(await scope.ServiceProvider.GetRequiredService<BackendFeed>().ChartMogulGoogleLinksAsync(default),
                Is.EquivalentTo(new Dictionary<string, string> { ["GPA.1"] = "u1", ["GPA.2"] = "u2" }), "the links are still used");
            var runs = await db.SyncRuns.CountAsync(r => r.ConnectionId == cmId);
            Assert.That(await factory.Services.GetRequiredService<SyncRunner>().RunAsync(new SyncRequest(orgB, cmId, SyncKind.Daily), default),
                Is.Null, "a sync that was already queued does nothing");
            Assert.That(await db.SyncRuns.CountAsync(r => r.ConnectionId == cmId), Is.EqualTo(runs));
        }
    }

    [Test, Order(18)]
    public async Task Renewals_being_retried_are_listed_and_shown_as_in_churn_until_paid()
    {
        var orgB = await OrgIdFor("b@example.com");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContext>().Set(orgB);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var feed = await db.Connections.SingleAsync(c => c.Provider == Provider.Backend);
            var customer = await db.Customers.SingleAsync(c => c.ExternalId == "cus_b");
            StoreEvent E(string eid, string token, string type, int daysAgo) => new()
            {
                ConnectionId = feed.Id, ExternalId = eid, Store = Provider.Apple, Token = token, Type = type, Received = DateTime.UtcNow.AddDays(-daysAgo)
            };
            db.StoreEvents.AddRange(E("r1", "7000", "DID_FAIL_TO_RENEW", 6), E("r2", "7001", "DID_FAIL_TO_RENEW", 6),
                E("r3", "7001", "DID_RENEW/BILLING_RECOVERY", 1));
            Subscription Sub(string ext, Provider source, SubscriptionStatus status) => new()
            {
                ConnectionId = customer.ConnectionId, CustomerId = customer.Id, Source = source, ExternalId = ext, Plan = "Pro",
                Interval = BillingInterval.Month, Status = status, Started = DateTime.UtcNow.AddMonths(-3),
                Ended = status == SubscriptionStatus.Ended ? DateTime.UtcNow.AddDays(-5) : null
            };
            var failing = Sub("7000", Provider.Apple, SubscriptionStatus.Ended);
            var recovered = Sub("7001", Provider.Apple, SubscriptionStatus.Active);
            var pastDue = Sub("sub_pastdue", Provider.Stripe, SubscriptionStatus.PastDue);
            db.Subscriptions.AddRange(failing, recovered, pastDue);
            await db.SaveChangesAsync();
            MrrSegment Seg(long subId, int startDaysAgo, int endDaysAgo, long mrr) => new()
            {
                Mode = MetricsMode.Linked, SubscriptionId = subId, CustomerKey = "x", Source = Provider.Apple, Start = today.AddDays(-startDaysAgo),
                End = today.AddDays(-endDaysAgo), MrrGross = mrr, MrrNet = mrr, NativeKey = "x"
            };
            db.MrrSegments.AddRange(Seg(failing.Id, 35, 5, 799), Seg(recovered.Id, 35, -25, 899), Seg(pastDue.Id, 20, -10, 1299));
            await db.SaveChangesAsync();
        }

        var b = Client();
        b.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            await Token(await b.PostAsJsonAsync("/api/auth/login", new { email = "b@example.com", password = "a long enough password" })));
        var result = await b.GetFromJsonAsync<JsonElement>("/api/metrics/retrying");
        var rows = result.GetProperty("rows").EnumerateArray().ToList();
        Assert.That(rows, Has.Count.EqualTo(2),
            "the failing Apple renewal and the past-due Stripe one; not the one Apple recovered");
        var apple = rows.Single(r => r.GetProperty("source").GetString() == "apple");
        Assert.That((apple.GetProperty("inChurn").GetBoolean(), apple.GetProperty("mrr").GetInt64(), apple.GetProperty("paidThrough").GetString()),
            Is.EqualTo((true, 799L, today.AddDays(-5).ToString("yyyy-MM-dd"))));
        var stripe = rows.Single(r => r.GetProperty("source").GetString() == "stripe");
        Assert.That((stripe.GetProperty("inChurn").GetBoolean(), stripe.GetProperty("failedSince").ValueKind), Is.EqualTo((false, JsonValueKind.Null)));
        Assert.That((result.GetProperty("count").GetInt32(), result.GetProperty("inChurn").GetInt32(), result.GetProperty("inChurnMrr").GetInt64()),
            Is.EqualTo((2, 1, 799L)));

        var breakdown = await b.GetFromJsonAsync<JsonElement>("/api/metrics/breakdown?period=last30Days");
        Assert.That((breakdown.GetProperty("retryingCount").GetInt32(), breakdown.GetProperty("retryingInChurn").GetInt32()), Is.EqualTo((2, 1)));
    }

    [Test, Order(19)]
    public async Task The_owner_chooses_how_numbers_are_counted()
    {
        var owner = Client();
        owner.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            await Token(await owner.PostAsJsonAsync("/api/auth/login", new { email = "a@example.com", password = "a long enough password" })));

        var org = await owner.GetFromJsonAsync<JsonElement>("/api/org");
        Assert.That((org.GetProperty("paymentRetryChurn").GetString(), org.GetProperty("countPendingSales").GetBoolean(),
                org.GetProperty("refundRemovesMrr").GetBoolean(), org.GetProperty("renewalGraceDays").GetInt32(),
                org.GetProperty("defaultMode").GetString(), org.GetProperty("defaultBasis").GetString(),
                org.GetProperty("dailySyncHour").GetInt32(), org.GetProperty("weekStart").GetString(), org.GetProperty("autoSync").GetBoolean()),
            Is.EqualTo(("periodEnd", true, true, 3, "linked", "gross", 7, "monday", true)), "the defaults: how appcharts has always counted and synced");

        foreach (var bad in new object[]
                 {
                     new { name = "Org A", renewalGraceDays = 15 }, new { name = "Org A", dailySyncHour = 24 },
                     new { name = "Org A", weekStart = "tuesday" }
                 })
        {
            var rejected = await owner.PutAsJsonAsync("/api/org", bad);
            Assert.That(rejected.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), JsonSerializer.Serialize(bad));
        }

        var changed = await owner.PutAsJsonAsync("/api/org", new
        {
            name = "Org A", paymentRetryChurn = "storeGivesUp", countPendingSales = false, refundRemovesMrr = false, renewalGraceDays = 0,
            defaultMode = "chartMogul", defaultBasis = "net", dailySyncHour = 9, weekStart = "sunday", autoSync = false
        });
        Assert.That(changed.IsSuccessStatusCode, Is.True, await changed.Content.ReadAsStringAsync());

        var nameOnly = await (await owner.PutAsJsonAsync("/api/org", new { name = "Org A" })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.That((nameOnly.GetProperty("paymentRetryChurn").GetString(), nameOnly.GetProperty("countPendingSales").GetBoolean(),
                nameOnly.GetProperty("refundRemovesMrr").GetBoolean(), nameOnly.GetProperty("renewalGraceDays").GetInt32(),
                nameOnly.GetProperty("defaultMode").GetString(), nameOnly.GetProperty("defaultBasis").GetString(),
                nameOnly.GetProperty("dailySyncHour").GetInt32(), nameOnly.GetProperty("weekStart").GetString(), nameOnly.GetProperty("autoSync").GetBoolean()),
            Is.EqualTo(("storeGivesUp", false, false, 0, "chartMogul", "net", 9, "sunday", false)), "an older client that sends only the name changes none of them");

        var series = await owner.GetFromJsonAsync<JsonElement>("/api/metrics/series?interval=week&from=2026-01-01&to=2026-01-31");
        Assert.That(DateOnly.Parse(series[0].GetProperty("points")[0].GetProperty("date").GetString()!).DayOfWeek, Is.EqualTo(DayOfWeek.Sunday));

        var restore = await owner.PutAsJsonAsync("/api/org", new
        {
            name = "Org A", paymentRetryChurn = "periodEnd", countPendingSales = true, refundRemovesMrr = true, renewalGraceDays = 3,
            defaultMode = "linked", defaultBasis = "gross", dailySyncHour = 7, weekStart = "monday", autoSync = true
        });
        Assert.That(restore.IsSuccessStatusCode, Is.True);

        // A new app takes its choices up front
        var badApp = await owner.PostAsJsonAsync("/api/apps", new { name = "Choices", renewalGraceDays = -1 });
        Assert.That(badApp.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var app = Client();
        app.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            await Token(await owner.PostAsJsonAsync("/api/apps", new { name = "Choices", paymentRetryChurn = "storeGivesUp", weekStart = "sunday" })));
        var created = await app.GetFromJsonAsync<JsonElement>("/api/org");
        Assert.That((created.GetProperty("name").GetString(), created.GetProperty("paymentRetryChurn").GetString(),
                created.GetProperty("weekStart").GetString(), created.GetProperty("renewalGraceDays").GetInt32()),
            Is.EqualTo(("Choices", "storeGivesUp", "sunday", 3)));
    }

    private class FakeFactory(Func<HttpRequestMessage, HttpResponseMessage> respond) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(respond));

        private class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(respond(request));
        }
    }
}
