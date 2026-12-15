using AppCharts.Model;
using AppCharts.Services.Connectors;
using AppCharts.Services.Connectors.Apple;
using AppCharts.Services.Connectors.ChartMogul;
using AppCharts.Services.Connectors.Google;
using AppCharts.Services.Connectors.Backend;
using AppCharts.Services.Connectors.Stripe;
using AppCharts.Services.Fx;
using AppCharts.Services.Ledger;
using AppCharts.Services.Metrics;
using AppCharts.Services.Security;
using AppCharts.Services.Sync;
using Microsoft.Extensions.DependencyInjection;

namespace AppCharts.Services;

public static class ServiceCollectionHelper
{
    public static IServiceCollection AddAppChartsServices(this IServiceCollection services)
    {
        services.AddScoped<TenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<CredentialProtector>();
        services.AddHttpClient<IFxService, FxService>();
        services.AddScoped<RawStore>();
        services.AddScoped<LedgerWriter>();
        services.AddScoped<MetricsRebuilder>();
        services.AddScoped<IConnector, StripeConnector>();
        services.AddHttpClient("apple", c => c.Timeout = TimeSpan.FromMinutes(2));
        services.AddScoped<IConnector, AppleConnector>();
        services.AddHttpClient("google", c => c.Timeout = TimeSpan.FromMinutes(5));
        services.AddScoped<IConnector, GoogleConnector>();
        services.AddHttpClient("backend", c => c.Timeout = TimeSpan.FromMinutes(1));
        services.AddScoped<IConnector, BackendConnector>();
        services.AddScoped<BackendFeed>();
        services.AddHttpClient("chartmogul", c => c.Timeout = TimeSpan.FromMinutes(1));
        services.AddScoped<IConnector, ChartMogulConnector>();
        services.AddSingleton<SyncRunner>();
        return services;
    }
}
