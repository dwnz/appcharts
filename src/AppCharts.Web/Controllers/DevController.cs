using System.Text.Json;
using AppCharts.Model;
using AppCharts.Model.Entities;
using AppCharts.Services.Connectors.Stripe;
using AppCharts.Services.Security;
using AppCharts.Services.Sync;
using AppCharts.Web.Jobs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AppCharts.Web.Controllers;

/// <summary>
/// Development only: makes a "Demo data" connection with synthetic raw Stripe objects, so the whole pipeline
/// (normaliser, ledger, metrics, UI) can be tried without a Stripe account. Returns 404 outside Development.
/// </summary>
[ApiController]
[Route("api/dev")]
[Authorize]
public class DevController(AppDbContext db, ITenantContext tenant, RawStore raw, CredentialProtector protector,
    ISyncQueue queue, IWebHostEnvironment env) : ControllerBase
{
    [HttpPost("demo")]
    public async Task<IActionResult> Demo(CancellationToken ct)
    {
        if (!env.IsDevelopment())
        {
            return NotFound();
        }

        var connection = new Connection
        {
            Provider = Provider.Stripe,
            Name = "Demo data (synthetic)",
            EncryptedCredentials = protector.Protect(new StripeCredentials("demo")),
            Status = ConnectionStatus.Ready,
            Created = DateTime.UtcNow,
            BackfillCompleted = DateTime.UtcNow
        };
        db.Connections.Add(connection);
        await db.SaveChangesAsync(ct);

        var rng = new Random(42);
        var start = DateTimeOffset.UtcNow.AddYears(-3);
        var now = DateTimeOffset.UtcNow;
        var n = 0;
        for (var i = 0; i < 900; i++)
        {
            // Sign-ups speed up over the three years (the square root skews them late), so the demo shows growth.
            var created = start.AddDays(Math.Sqrt(rng.NextDouble()) * (now - start).TotalDays);

            var annual = rng.NextDouble() < 0.45;
            var price = annual ? 7999 : 999;
            var cus = $"cus_demo{i}";
            var sub = $"sub_demo{i}";
            await raw.SaveAsync(connection.Id, StripeNormalizer.Customer, cus,
                JsonSerializer.Serialize(new { id = cus, @object = "customer", email = $"demo{i}@example.com", name = $"Demo {i}",
                    created = created.ToUnixTimeSeconds(), metadata = new { user_id = (10000 + i).ToString() } }), ct);

            var trialEnd = created.AddDays(7);
            var converts = rng.NextDouble() < 0.6;
            var periodStart = trialEnd;
            var monthlyChurn = annual ? 0.02 : 0.06;
            DateTimeOffset? ended = converts ? null : trialEnd;
            var periods = 0;
            while (converts && periodStart < now)
            {
                var periodEnd = annual ? periodStart.AddYears(1) : periodStart.AddMonths(1);
                var inv = $"in_demo{i}_{periods}";
                var ch = $"ch_demo{i}_{periods}";
                var tax = (long)Math.Round(price * 0.10);
                var fee = (long)Math.Round((price + tax) * 0.029) + 30;
                await raw.SaveAsync(connection.Id, StripeNormalizer.Invoice, inv, JsonSerializer.Serialize(new
                {
                    id = inv, @object = "invoice", customer = cus, status = "paid", currency = "usd",
                    created = periodStart.ToUnixTimeSeconds(), amount_paid = price + tax,
                    status_transitions = new { paid_at = periodStart.ToUnixTimeSeconds() },
                    parent = new { type = "subscription_details", subscription_details = new { subscription = sub } },
                    lines = new
                    {
                        has_more = false,
                        data = new[]
                        {
                            new
                            {
                                id = $"il_demo{i}_{periods}", amount = price,
                                period = new { start = periodStart.ToUnixTimeSeconds(), end = periodEnd.ToUnixTimeSeconds() },
                                parent = new { type = "subscription_item_details", subscription_item_details = new { subscription = sub } },
                                pretax_credit_amounts = Array.Empty<object>(),
                                taxes = new[] { new { amount = tax, tax_behavior = "exclusive" } }
                            }
                        }
                    }
                }), ct);
                await raw.SaveAsync(connection.Id, StripeNormalizer.Charge, ch, JsonSerializer.Serialize(new
                {
                    id = ch, @object = "charge", customer = cus, payment_intent = $"pi_demo{i}_{periods}", paid = true,
                    status = "succeeded", amount = price + tax, amount_refunded = 0, currency = "usd",
                    created = periodStart.ToUnixTimeSeconds(),
                    balance_transaction = new { id = $"txn_demo{i}_{periods}", amount = price + tax, fee, net = price + tax - fee, currency = "usd" }
                }), ct);
                await raw.SaveAsync(connection.Id, StripeNormalizer.InvoicePayment, $"inpay_demo{i}_{periods}", JsonSerializer.Serialize(new
                {
                    id = $"inpay_demo{i}_{periods}", @object = "invoice_payment", invoice = inv, status = "paid",
                    payment = new { type = "payment_intent", payment_intent = $"pi_demo{i}_{periods}" }
                }), ct);
                n++;
                periods++;
                periodStart = periodEnd;
                var months = annual ? 12 : 1;
                if (rng.NextDouble() < 1 - Math.Pow(1 - monthlyChurn, months))
                {
                    ended = periodEnd;
                    break;
                }
            }

            var isEnded = ended != null && ended <= now;
            await raw.SaveAsync(connection.Id, StripeNormalizer.Subscription, sub, JsonSerializer.Serialize(new
            {
                id = sub, @object = "subscription", customer = cus,
                status = isEnded ? "canceled" : periodStart > now && periods == 0 ? "trialing" : "active",
                start_date = created.ToUnixTimeSeconds(), created = created.ToUnixTimeSeconds(),
                trial_start = created.ToUnixTimeSeconds(), trial_end = trialEnd.ToUnixTimeSeconds(),
                canceled_at = ended?.ToUnixTimeSeconds(), ended_at = isEnded ? ended?.ToUnixTimeSeconds() : null,
                cancel_at_period_end = ended != null && !isEnded,
                items = new { data = new[] { new { id = $"si_demo{i}", price = new
                {
                    id = annual ? "price_annual" : "price_monthly", product = "prod_pro",
                    recurring = new { interval = annual ? "year" : "month", interval_count = 1 }
                } } } }
            }), ct);
        }

        await db.SaveChangesAsync(ct);
        queue.Enqueue(new SyncRequest(tenant.OrgId!.Value, connection.Id, SyncKind.Manual, RebuildOnly: true));
        return Ok(new { connection.Id, payments = n });
    }
}
