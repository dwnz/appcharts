using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Services.Fx;

namespace AppCharts.Web.Controllers;

/// <summary>Checks an org's reporting currency and time zone, at setup and when changed</summary>
public static class OrgSettings
{
    public const string DefaultCurrency = "USD";
    public const string DefaultTimeZone = "UTC";

    public static string? CurrencyError(string currency) =>
        FxService.ReportingCurrencies.Contains(currency)
            ? null
            : $"Reporting currency must be one ECB publishes rates for: {string.Join(", ", FxService.ReportingCurrencies)}";

    /// <summary>A link to a user's page in your app's admin: http(s), with {id} where the user id goes</summary>
    public static string? UserUrlError(string url) =>
        Uri.TryCreate(url.Replace("{id}", "1"), UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && url.Contains("{id}")
            ? null
            : "The user page link must be an http or https address with {id} where the user id goes";

    public static string? TimeZoneError(string timeZone) =>
        TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out _) ? null : $"{timeZone} isn't a time zone (use an IANA name such as Europe/London)";

    public const int MaxRenewalGraceDays = 14;

    /// <summary>
    /// Copies the choices a request makes onto the app, after checking them all. Anything left out stays as it is.
    /// Returns an error, or null with <paramref name="countingChanged"/> set when the metrics need rebuilding.
    /// </summary>
    public static string? Apply(Organization o, IOrgChoices r, int defaultSyncHour, out bool countingChanged)
    {
        countingChanged = false;
        if (r.PaymentRetryChurn is { } churn && !Enum.IsDefined(churn))
        {
            return "Payment retry churn must be periodEnd or storeGivesUp";
        }

        if (r.RenewalGraceDays is < 0 or > MaxRenewalGraceDays)
        {
            return $"Late renewal grace must be 0 to {MaxRenewalGraceDays} days";
        }

        if (r.DefaultMode is { } mode && !Enum.IsDefined(mode))
        {
            return "The default view must be linked or chartMogul";
        }

        if (r.DefaultBasis is { } basis && !Enum.IsDefined(basis))
        {
            return "The default basis must be gross or net";
        }

        if (r.DailySyncHour is < 0 or > 23)
        {
            return "The daily sync hour must be 0 to 23";
        }

        if (r.WeekStart is { } week && week is not (DayOfWeek.Monday or DayOfWeek.Sunday))
        {
            return "Weeks start on monday or sunday";
        }

        countingChanged = (r.PaymentRetryChurn != null && r.PaymentRetryChurn != o.PaymentRetryChurn) ||
                          (r.CountPendingSales != null && r.CountPendingSales != o.CountPendingSales) ||
                          (r.RefundRemovesMrr != null && r.RefundRemovesMrr != o.RefundRemovesMrr) ||
                          (r.RenewalGraceDays != null && r.RenewalGraceDays != o.RenewalGraceDays);
        o.PaymentRetryChurn = r.PaymentRetryChurn ?? o.PaymentRetryChurn;
        o.CountPendingSales = r.CountPendingSales ?? o.CountPendingSales;
        o.RefundRemovesMrr = r.RefundRemovesMrr ?? o.RefundRemovesMrr;
        o.RenewalGraceDays = r.RenewalGraceDays ?? o.RenewalGraceDays;
        o.DefaultMode = r.DefaultMode ?? o.DefaultMode;
        o.DefaultBasis = r.DefaultBasis ?? o.DefaultBasis;
        o.WeekStart = r.WeekStart ?? o.WeekStart;
        o.AutoSync = r.AutoSync ?? o.AutoSync;

        // The hour is only stored once it differs from what applies, so an app keeps following the server's
        // Sync:DailyHourLocal until someone picks another hour
        if (r.DailySyncHour != null && r.DailySyncHour != (o.DailySyncHour ?? defaultSyncHour))
        {
            o.DailySyncHour = r.DailySyncHour;
        }

        return null;
    }

    /// <summary>The server's daily sync hour, for apps that haven't picked their own</summary>
    public static int DefaultSyncHour(IConfiguration config) => config.GetValue("Sync:DailyHourLocal", 7);
}

/// <summary>How an app counts its numbers, and its sync and calendar choices. Each is optional: left out, it stays as it is
/// (a new app gets the defaults, which are how appcharts has always counted).</summary>
public interface IOrgChoices
{
    PaymentRetryChurn? PaymentRetryChurn { get; }
    bool? CountPendingSales { get; }
    bool? RefundRemovesMrr { get; }
    int? RenewalGraceDays { get; }
    MetricsMode? DefaultMode { get; }
    MoneyBasis? DefaultBasis { get; }
    int? DailySyncHour { get; }
    DayOfWeek? WeekStart { get; }
    bool? AutoSync { get; }
}
