using System.Globalization;
using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Services.Ledger;
using AppCharts.Services.Security;
using AppCharts.Services.Sync;
using Stripe;

namespace AppCharts.Services.Connectors.Stripe;

public record StripeCredentials(string ApiKey);

/// <summary>
/// Pulls everything needed for MRR from Stripe with a restricted read-only key.
///
/// Backfill lists every object since the account began. Daily runs re-list in full what changes in place and is
/// small (customers, subscriptions, prices, disputes, which resolve months later), list payment objects created in
/// the last 35 days, and fetch again every stored invoice that isn't final yet (an open invoice can be paid much
/// later). This doesn't rely on the Events API (kept only 30 days), so a long gap between runs heals itself.
/// </summary>
public class StripeConnector(CredentialProtector protector, RawStore raw) : IConnector
{
    private const int OverlapDays = 35;
    private const string PaymentsSinceCursor = "paymentsSince";

    public Provider Provider => Provider.Stripe;

    private static StripeClient Client(StripeCredentials creds) => new(creds.ApiKey);

    public async Task<string?> TestAsync(string encryptedCredentials, CancellationToken ct)
    {
        try
        {
            var client = Client(protector.Unprotect<StripeCredentials>(encryptedCredentials));
            await new InvoiceService(client).ListAsync(new InvoiceListOptions { Limit = 1 }, cancellationToken: ct);
            await new SubscriptionService(client).ListAsync(new SubscriptionListOptions { Limit = 1, Status = "all" }, cancellationToken: ct);
            await new ChargeService(client).ListAsync(new ChargeListOptions { Limit = 1 }, cancellationToken: ct);
            return null;
        }
        catch (StripeException e)
        {
            return $"Stripe refused the key: {e.StripeError?.Message ?? e.Message}. The key needs read access to customers, subscriptions, invoices, charges, refunds, disputes and balance transactions.";
        }
    }

    public async Task FetchAsync(FetchContext context, CancellationToken ct)
    {
        var connection = context.Connection;
        var client = Client(protector.Unprotect<StripeCredentials>(connection.EncryptedCredentials));
        var startedAt = DateTime.UtcNow;

        DateTime? since = null;
        if (!context.Backfill && context.Cursors.TryGetValue(PaymentsSinceCursor, out var s))
        {
            since = DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).AddDays(-OverlapDays);
        }

        var created = since == null ? null : new DateRangeOptions { GreaterThanOrEqual = since };
        context.Note(since == null ? "Fetching all Stripe history" : $"Fetching Stripe payments since {since:yyyy-MM-dd}");

        await SaveAll(context, StripeNormalizer.Customer,
            new CustomerService(client).ListAutoPagingAsync(new CustomerListOptions { Limit = 100 }, cancellationToken: ct), ct);
        await SaveAll(context, StripeNormalizer.Subscription,
            new SubscriptionService(client).ListAutoPagingAsync(new SubscriptionListOptions { Limit = 100, Status = "all" }, cancellationToken: ct), ct);
        await SaveAll(context, StripeNormalizer.Price,
            new PriceService(client).ListAutoPagingAsync(new PriceListOptions { Limit = 100 }, cancellationToken: ct), ct);
        await SaveAll(context, StripeNormalizer.Invoice,
            new InvoiceService(client).ListAutoPagingAsync(new InvoiceListOptions { Limit = 100, Created = created }, cancellationToken: ct), ct);
        if (since != null)
        {
            await RefreshUnfinishedInvoices(context, client, ct);
        }
        await SaveAll(context, StripeNormalizer.InvoicePayment,
            new InvoicePaymentService(client).ListAutoPagingAsync(new InvoicePaymentListOptions { Limit = 100, Created = created }, cancellationToken: ct), ct);
        await SaveAll(context, StripeNormalizer.Charge,
            new ChargeService(client).ListAutoPagingAsync(new ChargeListOptions
            {
                Limit = 100, Created = created, Expand = ["data.balance_transaction"]
            }, cancellationToken: ct), ct);
        await SaveAll(context, StripeNormalizer.Refund,
            new RefundService(client).ListAutoPagingAsync(new RefundListOptions
            {
                Limit = 100, Created = created, Expand = ["data.balance_transaction"]
            }, cancellationToken: ct), ct);
        await SaveAll(context, StripeNormalizer.Dispute,
            new DisputeService(client).ListAutoPagingAsync(new DisputeListOptions { Limit = 100 }, cancellationToken: ct), ct);

        context.Cursors[PaymentsSinceCursor] = startedAt.ToString("O", CultureInfo.InvariantCulture);
        await context.SaveCheckpointAsync();
    }

    /// <summary>Fetches again each stored invoice that was still draft, open or uncollectible</summary>
    private async Task RefreshUnfinishedInvoices(FetchContext context, StripeClient client, CancellationToken ct)
    {
        var stored = await raw.LatestAsync(context.Connection.Id, [StripeNormalizer.Invoice], ct);
        var unfinished = stored
            .Select(s => System.Text.Json.JsonDocument.Parse(s.Payload).RootElement)
            .Where(e => e.TryGetProperty("status", out var st) && st.GetString() is "draft" or "open" or "uncollectible")
            .Select(e => e.GetProperty("id").GetString()!)
            .ToList();
        var service = new InvoiceService(client);
        foreach (var id in unfinished)
        {
            var invoice = await service.GetAsync(id, cancellationToken: ct);
            await Save(context, StripeNormalizer.Invoice, invoice, ct);
        }

        context.Note($"unfinished invoices re-checked: {unfinished.Count}");
    }

    private async Task Save<T>(FetchContext context, string type, T item, CancellationToken ct) where T : StripeEntity, IHasId
    {
        var rawJson = item.RawJsonElement;
        var json = rawJson is { ValueKind: not System.Text.Json.JsonValueKind.Undefined } element ? element.GetRawText() : item.ToJson();
        if (await raw.SaveAsync(context.Connection.Id, type, item.Id, json, ct))
        {
            context.Changed++;
        }

        context.Fetched++;
    }

    private async Task SaveAll<T>(FetchContext context, string type, IAsyncEnumerable<T> items, CancellationToken ct)
        where T : StripeEntity, IHasId
    {
        var count = 0;
        await foreach (var item in items.WithCancellation(ct))
        {
            await Save(context, type, item, ct);
            if (++count % 500 == 0)
            {
                context.Progress($"{type}: {count} so far");
                await context.SaveCheckpointAsync();
            }
        }

        context.Note($"{type}: {count}");
        await context.SaveCheckpointAsync();
    }

    public async Task<NormalizedBatch> NormalizeAsync(Connection connection, CancellationToken ct)
    {
        var latest = await raw.LatestAsync(connection.Id, StripeNormalizer.ObjectTypes, ct);
        return StripeNormalizer.Normalize(latest);
    }
}
