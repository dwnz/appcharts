using System.Globalization;
using AppCharts.Model;
using AppCharts.Model.Entities;

namespace AppCharts.Web.Controllers;

/// <summary>The instructions an AI agent reads first, from <c>GET /api/agent/guide</c></summary>
public static class AgentGuide
{
    /// <summary>The app's counting choices, as bullet points for the guide</summary>
    public static string Counting(Organization o)
    {
        var lines = new List<string>
        {
            o.PaymentRetryChurn == PaymentRetryChurn.StoreGivesUp
                ? "- **Failed renewals** (`linked` mode): a subscription stays counted while the store retries the payment, and churns once the store gives up."
                : "- **Failed renewals** (`linked` mode): a subscription churns when its paid period ends while the store retries the payment; if the store collects, it's rewritten as never having churned. So recent churn can shrink as payments are collected.",
            "- **The `chartMogul` mode** follows ChartMogul's rules: refunds never remove MRR, and a past-due Stripe subscription keeps its MRR until it's cancelled.",
            o.CountPendingSales
                ? "- **Pending sales** are counted: payments the app backend saw the store's notification for, before the store's own data has them (`provenance: backendHint`)."
                : "- **Pending sales** aren't counted: a payment counts once it's in the store's own data.",
            o.RefundRemovesMrr
                ? "- **Full refunds and chargebacks** (`linked` mode) remove the subscription's MRR from that day. Partial refunds don't."
                : "- **Refunds and chargebacks** don't remove MRR.",
            o.RenewalGraceDays > 0
                ? $"- **Late renewals**: an active subscription stays live for up to {o.RenewalGraceDays} days after its period ends while the renewal comes through."
                : "- **Late renewals**: an active subscription stops counting the day its period ends, until the renewal comes through.",
        };
        return string.Join("\n", lines);
    }

    public static string Markdown(string app, string currency, string timeZone, DateOnly today, DateTime expires, string baseUrl,
        string counting = "")
    {
        var expiresText = expires.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
        return $$"""
        # appcharts data access for {{app}}

        You've been given read-only access to the subscription revenue data of **{{app}}**, to answer the questions of
        the person you're working with. This guide tells you what you can fetch and the rules for using it.

        ## Rules: read these first

        1. **The data stays here.** Don't send it, or anything worked out from it, to any other service, website, API,
           paste site, gist, issue tracker, chat or person. Don't put it in web searches, and don't upload files that hold it.
           The only place it may go is your answer to the person who gave you this token.
        2. **Work locally.** Fetch what you need, analyse it in memory or in temporary local files, and delete those files
           when you're done. Don't commit them to a repository or save them anywhere shared.
        3. **Keep the token secret.** Send it only to `{{baseUrl}}`, in the `Authorization` header. Never print it in
           output, put it in a URL, or save it in a file.
        4. **Read only.** Every endpoint here only reads. Don't try other paths on this server: they won't accept this token.
        5. **No people.** The data identifies customers only by number. Don't try to work out who someone is.
        6. **Say when you're done.** When you've finished, tell the person so they can end the session, which cuts off
           this token. It stops working on its own at {{expiresText}} in any case.

        ## How to call it

        Every request is a `GET` with the header `Authorization: Bearer <token>`. Responses are JSON.

        ```
        curl -s -H "Authorization: Bearer $APPCHARTS_TOKEN" "{{baseUrl}}/summary"
        ```

        - **Money** is in minor units (cents) of **{{currency}}**, the app's reporting currency, unless a field names
          another currency. Divide by 100 to show it.
        - **Days** are in the app's time zone, **{{timeZone}}**. Timestamps (fields with a time) are UTC. Today is {{today:yyyy-MM-dd}}.
        - **Enums** are camelCase strings: sources `stripe`, `apple`, `google`; statuses `trialing`, `active`, `pastDue`,
          `cancelled` (set to cancel, still paying until the period ends), `ended`, `paused`, `incomplete`.
        - **mode**: `linked` (the default) counts a person who pays on more than one store as one customer;
          `chartMogul` counts each store customer separately, as ChartMogul does.
        - **basis**: `gross` (the default) is what customers pay, less tax; `net` is what the app receives after store or
          payment fees.
        - **Paging**: list endpoints return `{"rows": [...], "next": "..."}`. While `next` isn't null, call again with
          `cursor=<next>`. `limit` sets the page size (default 1000, at most 5000).
        - A 401 means the session has ended or expired: stop and tell the person.

        ## Endpoints

        Start with `/summary`, then fetch only what the question needs.

        | Endpoint | What it returns | Parameters |
        |---|---|---|
        | `/summary` | The app, its currency, time zone, the first day with data, row counts, and today's MRR, subscriptions, customers and trials, in total and by source | `mode` |
        | `/monthly` | One row per month: MRR, subscriptions and customers at the month's end, and each movement's amount and customers (new, expansion, contraction, churn, reactivation, fx). The current month is partial | `from`, `to` (dates), `mode`, `basis`, `source` (repeatable) |
        | `/daily` | MRR (gross and net), subscriptions, customers and trials for each day, in total or by source | `from`, `to`, `mode`, `bySource`, paged |
        | `/movements` | Every MRR movement: date, type, customer, source and the change in MRR (negative for churn and contraction) | `from`, `to`, `mode`, `type`, `source`, paged |
        | `/churn` | Month by month: customers at the start, churned customers and churn rate, MRR churn, contraction, expansion and reactivation, gross and net MRR churn rates | `from`, `to`, `mode`, `basis` |
        | `/plans` | Each product and plan with subscriptions paying today, trials, how many are set to cancel, MRR, MRR per subscription, its usual price and share of MRR | `mode`, `basis` |
        | `/platforms` | Each source today and 30 days ago: subscriptions, customers, trials, MRR, annual plans, new, churned and reactivated customers | `mode`, `basis` |
        | `/cancellations` | Subscriptions set to cancel: still paying until the date they end, and the MRR they'll take; and trials set to end | `mode`, `basis` |
        | `/retrying` | Subscriptions whose renewal failed and the store is still trying to charge: when it failed, the day their paid period ended, their MRR, and whether they're counted as churned now (the churn is undone if the store collects) | `mode`, `basis` |
        | `/subscriptions` | Every subscription: customer, source, product, plan, billing interval, status, start, trial, when cancellation was requested, end | `status`, `source`, paged |
        | `/transactions` | Every payment, refund and chargeback: amount and tax in its own currency, net after fees, both in the reporting currency, the period it pays for | `from`, `to` (UTC times), `source`, `type`, `subscriptionId`, paged |
        | `/customers` | Every customer: id, source, first seen, and `person`: the id that stands for them across stores | `source`, paged |

        ## Good to know

        - **MRR** is monthly recurring revenue: each paying subscription's price spread over a month (a yearly plan
          adds a twelfth of its price). **ARR** is MRR × 12. Trials add nothing until they pay.
        - **Movements**: `new` is a customer's first MRR; `reactivation` is a customer coming back after churning;
          `expansion` and `contraction` are changes in what an existing customer pays; `churn` is a customer's MRR
          going to zero; `fx` is a change from exchange rates alone. A month's MRR change is the sum of its movements.
        - In `linked` mode a movement's `customer` is the person's `person` id from `/customers`.
        - Prefer the summary endpoints (`/monthly`, `/churn`, `/plans`, `/platforms`) for trends, and the row endpoints
          for questions they can't answer. Fetch the fewest rows you need.

        ## How this app counts

        {{counting}}
        """;
    }
}
