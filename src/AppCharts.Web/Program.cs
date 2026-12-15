using System.Text.Json.Serialization;
using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Services;
using AppCharts.Web.Auth;
using AppCharts.Web.Jobs;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

// Docker health check: `dotnet AppCharts.Web.dll --healthcheck` asks the running app and exits 0 or 1
if (args.Contains("--healthcheck"))
{
    try
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
        var response = await http.GetAsync("http://localhost:8080/api/health");
        return response.IsSuccessStatusCode ? 0 : 1;
    }
    catch
    {
        return 1;
    }
}

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

builder.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(
    config.GetConnectionString("Default") ?? throw new InvalidOperationException("ConnectionStrings:Default is not set")));

builder.Services.AddAppChartsServices();

var keysPath = config["DataProtection:KeysPath"] ?? Path.Combine(AppContext.BaseDirectory, "keys");
builder.Services.AddDataProtection()
    .SetApplicationName("AppCharts")
    .PersistKeysToFileSystem(new DirectoryInfo(keysPath));

builder.Services.AddIdentityCore<AppUser>(o =>
    {
        o.User.RequireUniqueEmail = true;
        o.Password.RequiredLength = 12;
        o.Password.RequireNonAlphanumeric = false;
        o.Password.RequireUppercase = false;
        o.Password.RequireDigit = false;
        o.Lockout.MaxFailedAccessAttempts = 5;
        o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        o.Lockout.AllowedForNewUsers = true;
    })
    .AddEntityFrameworkStores<AppDbContext>();

builder.Services.AddSingleton<SigningKeyStore>();
builder.Services.AddScoped<TokenService>();
builder.Services.AddSingleton<AgentTokens>();

// Sign-in tokens work everywhere but /api/agent; AI agent tokens work only there (each is checked against its own
// audience, so neither passes for the other)
const string pickScheme = "PickScheme";
builder.Services.AddAuthentication(pickScheme)
    .AddPolicyScheme(pickScheme, null, o => o.ForwardDefaultSelector = context =>
        context.Request.Path.StartsWithSegments(AgentTokens.PathPrefix) ? AgentTokens.Scheme : JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer()
    .AddJwtBearer(AgentTokens.Scheme, _ => { });
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<SigningKeyStore>((o, keys) =>
    {
        o.MapInboundClaims = false;
        o.TokenValidationParameters = Validation(keys, TokenService.Audience);
    });
builder.Services.AddOptions<JwtBearerOptions>(AgentTokens.Scheme)
    .Configure<SigningKeyStore>((o, keys) =>
    {
        o.MapInboundClaims = false;
        o.TokenValidationParameters = Validation(keys, AgentTokens.Audience);
        o.Events = new JwtBearerEvents { OnTokenValidated = AgentTokens.CheckSessionAsync };
    });
builder.Services.AddAuthorization();

builder.Services.AddSingleton<SyncScheduler>();
builder.Services.AddSingleton<ISyncQueue>(sp => sp.GetRequiredService<SyncScheduler>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<SyncScheduler>());

builder.Services.AddControllers().AddJsonOptions(o =>
    o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase)));
builder.Services.AddProblemDetails();
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});

var app = builder.Build();

if (config.GetValue("Database:MigrateOnStartup", true))
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
}

app.UseForwardedHeaders();
app.UseExceptionHandler();
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();
app.UseMiddleware<TenantMiddleware>();
app.UseAuthorization();
app.MapControllers();
app.MapGet("/api/health", () => Results.Ok(new { ok = true })).AllowAnonymous();

// Unknown /api routes are 404s; everything else is the Vue app
app.MapFallback("/api/{**path}", () => Results.NotFound());
app.MapFallbackToFile("index.html");

await app.RunAsync();
return 0;

static TokenValidationParameters Validation(SigningKeyStore keys, string audience) => new()
{
    ValidIssuer = TokenService.Issuer,
    ValidAudience = audience,
    IssuerSigningKey = keys.Key,
    ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
    ClockSkew = TimeSpan.FromSeconds(30),
    NameClaimType = "name"
};

public partial class Program;
