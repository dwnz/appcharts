# AppCharts

Self-hosted subscription metrics (MRR, ARR, churn, subscribers, customers, ARPA, trials, payouts) for apps that sell
through Apple, Google Play and Stripe. An alternative to ChartMogul and similar services that you run yourself, with
your data in your own Postgres.

![The AppCharts dashboard, showing made-up demo data](docs/dashboard.png)

- .NET 10 API + EF Core + Postgres, with its own login (ASP.NET Core Identity, JWT access tokens, rotating refresh tokens)
- Vue 3 single-page app with [shadcn-vue](https://www.shadcn-vue.com) components and Unovis charts
- Several apps in one install: each app has its own connections, numbers, settings and users, and a login can belong to
  more than one (switch at the top of the sidebar, or **Add app…** there). Underneath, each app is an organization and
  every row belongs to one.
- Runs locally with `docker compose`

## Status

| Source | State |
|---|---|
| Stripe | Full backfill, daily sync, gross and net |
| Apple | Subscriber reports (the last year). With an In-App Purchase key and user links, each subscriber's full history from the App Store Server API |
| Google Play | The financial reports in your Play Console bucket: all history, gross, tax and net |
| Your app's backend (optional) | A feed of the store notifications your backend receives: sales count within minutes, Google subscriptions are linked to your users, and Google trials are counted. See [docs/backend-feed.md](docs/backend-feed.md). |
| ChartMogul (optional) | For moving off ChartMogul: compare its exports with ours, and read which user each Google order belongs to |

## What's in it

| Menu | Pages |
|---|---|
| Dashboard | Today's MRR, ARR, customers, ARPA, subscriptions and trials against 30 days ago, last month's churn rates and an LTV estimate; the MRR breakdown for a period (new, expansion, contraction, churn, reactivation, exchange rate), each line opening the customers behind it; what's set to cancel, retrying payment and pending sales |
| Revenue | MRR, ARR, MRR movements, ARPA, [Payouts](#payouts) |
| Subscribers | Subscriptions, Platforms (each store side by side), [Plans](#plans), Customers, Trials, Churn, Cancellations (set to cancel, trials ending, and [retrying payment](#app-backend-feed-sales-as-they-happen)) |
| Data | Customer list (each customer's page shows their subscriptions, payments, MRR movements and the same user on other stores), Connections, [Export report](#export-report) |
| Insights | [AI prompts and AI sessions](#ai-prompts) |
| Checks | [Compare with your app](#compare-with-your-app), [Compare with ChartMogul](#compare-with-chartmogul), Sync log |
| Settings | Light or dark mode, the app's name, currency, time zone and user page link, [counting choices](#counting-choices), syncing, users, your password |

Charts take a range, an interval (day, week or month), the view (Linked or ChartMogul rules), gross or net, and total
or by store, with trend lines you can turn off. Tables sort by clicking a column header (ascending, descending, then
unsorted). Filters and sorting are kept in the browser between visits.

## Run it

```sh
cp .env.example .env          # set POSTGRES_PASSWORD
docker compose up -d --build
```

Open http://localhost:8080, name your app and create the first user, then add a connection under **Connections**.
Setup also asks for the reporting currency (USD by default), the time zone (your browser's by default) and, folded away, the
[counting choices](#counting-choices); all of them can be changed later in **Settings**. Changing the currency or
time zone rebuilds every connection from its stored data.

A new connection imports all history first (the backfill), then syncs every day after 7am in the app's time zone,
unless the app picks another hour or syncs only when someone clicks **Sync now**. **Sync now**, **Re-run backfill**
and **Rebuild** are on each connection, and **Checks → Sync log** shows every run.

The app listens on 127.0.0.1 only. Before opening it to your network, put it behind HTTPS.

### Configuration

In `.env` (see `.env.example`):

| Variable | Default | What |
|---|---|---|
| `POSTGRES_PASSWORD` | (required) | The database password |
| `APPCHARTS_PORT` | `8080` | The port on this machine |
| `APPCHARTS_DAILY_HOUR` | `7` | The hour the daily sync runs from, in each app's time zone, for apps that haven't picked their own in Settings |

The app backend feed is read every 5 minutes; set `Sync__FeedMinutes` on the `app` service to change it.

### Stripe

Create a **restricted key** (Stripe → Developers → API keys → Create restricted key) with **read** access to:
Customers, Subscriptions, Invoices, Charges, Refunds, Disputes, Balance transactions (and Invoice payments where
listed). Secret keys (`sk_…`) are refused.

### Google Play

1. In Google Cloud, create a service account (any project) and download a **JSON key** for it.
2. In Play Console → **Users and permissions**, invite the service account's email with **View financial data** and
   **View app information**. Google can take up to a day to apply it.
3. In Play Console → **Download reports** → **Financial**, click **Copy Cloud Storage URI** (`gs://pubsite_prod_…/`).

AppCharts reads the reports bucket: the monthly **estimated sales** reports (`sales/`, updated daily) and **earnings**
reports (`earnings/`, a few days after each month ends). They go back to the account's start, so the backfill imports
all history. What that means for the numbers:

- **A subscription, and its customer, is a base order id.** Google gives no customer id. Renewal orders are
  `GPA.…..0`, `..1`, sharing the first order's id. A resubscribe or a plan change starts a new base order, so it
  counts as churn and new until user links join them.
- **Gross is what the customer paid, tax included** (item price plus "Taxes Collected"), as Apple's is and as
  ChartMogul counts both stores. The tax is recorded alongside.
- **Net is exact once the earnings report is out** (the charge less Google's fee and any tax, in your payout
  currency). Until then it's estimated as gross less 15%, Google's subscription fee, and marked estimated.
- **Billing periods** come from each product's base plans (Play Developer API). Without View app information, they
  come from the gaps between renewals, and orders with no clue count as monthly (the sync log says how many).
- **A subscription that hasn't renewed yet takes its period from others on the same base plan** that have (at
  least 3, 80% agreeing), or failing that from others at the same price, so an annual plan's first order isn't a
  month's MRR. The sync log says how many.
- **A renewal charged late continues the period before**, within 60 days (Google's longest grace period plus
  account hold), rather than counting as churn and reactivation. The payment keeps its real date.
- **Cancellations aren't in the reports.** A subscription ends when its last paid period ends without a renewal.
- **Free trials aren't in the reports**, as they have no charge. A subscription whose first charge is its first
  renewal (`GPA.x..0`) began with one, taken as the 7 days before that charge. The app backend feed gives every trial's real
  dates, and trials that never paid (see [App backend feed](#app-backend-feed-sales-as-they-happen)).
- Each sync logs the sales report's columns, so if Google changes them the log shows what it found.

**While Google sets up access** (it can take up to a day after inviting the service account): when the access check
fails, **Save anyway** keeps the connection, and **Upload reports** on it takes the `salesreport_*.zip` and
`earnings_*.zip` files from Play Console → Download reports → Financial (or `gcloud storage cp -r gs://pubsite_prod_…/sales
gs://pubsite_prod_…/earnings .` with your own login). They're stored as the bucket's own files, so once the sync
works it replaces them rather than counting them twice. Until then, a sync that's refused the bucket uses the uploaded
reports and says so in the log; it only fails when nothing has been uploaded.

**If the bucket still refuses access** (`does not have storage.objects.list access`) after a day:

- The permissions must be **account permissions** (Users and permissions → the service account → Account
  permissions), not only app permissions. Financial reports belong to the developer account, not to an app.
- In the current Play Console the bulk-report permission is called **View app information and download bulk reports
  (read-only)**, next to **View financial data, orders, and cancellation survey responses**.
- The bucket must be the one this developer account's Download reports page shows.
- A commonly reported fix for access that never arrives: edit and save any in-app product or subscription
  description in Play Console (a trivial change), which seems to make Google apply pending permissions.

### Apple

In App Store Connect → Users and Access → Integrations → App Store Connect API, create a **team key** with the
**Sales** role (Finance also works) and download its `.p8` file (Apple only lets you download it once). You need:

- the **issuer ID** (top of that page) and the **key ID**
- the `.p8` file (upload it or paste it in)
- the **vendor number**, from Payments and Financial Reports (top left)

AppCharts reads Apple's daily **Subscriber report** (`SUBSCRIBER` / `DETAILED`, version `1_3`), the report
ChartMogul's App Store integration uses. One row is a purchase, renewal, free trial start or refund for one anonymous
Subscriber ID. What that means for the numbers:

- **History starts a year back.** Apple keeps daily reports for 365 days, so the backfill asks for the last
  365 and records where they start (shown on the connection). Current MRR is complete, as every active subscriber
  has paid within the last year. Earlier figures are understated until a year after the first report: someone who
  last paid before it appears when they next renew, and counts as new then. For older history, see
  [Full history](#apple-full-history) below.
- **A customer is a Subscriber ID**, so from the reports alone Apple customers aren't linked to Stripe or Google, in
  either view. [Full history](#apple-full-history) links them to your users.
- **A subscription is a Subscriber ID in one subscription group**: upgrades and downgrades stay in it.
- **Cancellations aren't in the report.** A subscription ends when its last paid period ends without a renewal.
- **Gross is Apple's customer price**, which includes VAT or GST in storefronts where prices include tax (Apple
  doesn't report the tax). **Net is developer proceeds**, after Apple's commission and tax.
- Report days are Pacific Time; each event counts from the start of its Pacific day (which can be the next day in time zones east of it).
- Refunds link to the purchase by date and count as full once they add up to its price.

#### Apple full history

With two more things, AppCharts builds Apple's ledger from each subscriber's **transaction history** (App Store
Server API) instead of the reports. That goes back to each subscriber's first purchase and links each subscription
to your app's user.

1. **An In-App Purchase key.** App Store Connect → Users and Access → Integrations → In-App Purchase → generate a key,
   download its `.p8`. On the Apple connection, **Add In-App Purchase key**: key ID, `.p8` and your app's bundle ID.
   The issuer ID is the reports key's.
2. **User links**: a CSV of your app's subscriptions with columns `store,token,user_id` (plus `status,expires,trialends`
   for [Compare with your app](#compare-with-your-app); others are ignored). The Apple token is the original
   transaction id. See [docs/backend-feed.md](docs/backend-feed.md#the-user-links-csv) for the format.

   If your app marks a retired row by adding text to its token (`-DELETED-<date>` or `_OLD`, say), the row is read as
   retired: the Apple purchase id is the run of 10+ digits, the Stripe one the `sub_…` part.

   Then **Upload user links** on the Apple connection. Upload a newer CSV now and then: subscribers who started since
   are only fetched once they're in it, or once the app backend feed has had a notification for them.

The next sync fetches the history of every Apple token (four at a time; a few thousand take some minutes). Daily
runs fetch again only those active in the last 60 days, and new ones. How the histories become the ledger:

- **A subscription is an original transaction id**, which stays the same across renewals and plan changes in the
  group. Apple keeps it for a resubscribe too, but a purchase more than a day after the last period ended (other than
  a renewal Apple charged on a retry, below) starts a new subscription, so someone who lets it lapse and comes back is
  churn and reactivation, and isn't still listed as set to cancel. **A customer is your app's user** (`user:<id>`), or
  `apple:<original id>` for one that isn't linked to a user.
- **Gross is the transaction's price.** Transactions don't carry proceeds, so **net is estimated**: gross × that
  month's proceeds ÷ price from the Subscriber reports, per currency (the nearest month's before the reports start;
  85%, Apple's Small Business Program rate, for a currency the reports never had).
- **A renewal Apple charged on a retry after a failed payment is continuous.** Apple retries a failed renewal for
  up to 60 days, and when it succeeds the new period starts that day. The customer never cancelled, so the period
  counts from the end of the last one: no churn and reactivation for the gap, in either view, whichever
  [failed renewal choice](#counting-choices) the app makes. A customer who comes back themselves (`transactionReason`
  PURCHASE), or a renewal more than 60 days late, is churn and reactivation.
- A revoked transaction is a full refund on its revocation date. Free trials, Family Sharing and sandbox purchases
  carry no money.
- Subscribers your app has no record of aren't in the user links, so they're missing. The sync log warns when
  the histories have fewer active subscriptions than the reports.
- Each transaction is a JWS signed by Apple. It comes straight from Apple's API over TLS in answer to our own signed
  request, so AppCharts decodes it without checking Apple's certificate chain.

## Backups: two volumes

| Volume | What | If you lose it |
|---|---|---|
| `db` | Postgres: raw imports, ledger, metrics, users | Everything. Back it up (`docker compose exec db pg_dump -U appcharts appcharts > backup.sql`). |
| `keys` | ASP.NET Data Protection keys: they encrypt the stored store credentials, and the token-signing key | Re-enter each connection's credentials. Everyone is signed out. No data is lost. |

They're separate on purpose: a copy of the database alone can't decrypt the store credentials. Back up `keys`
separately (and keep it somewhere safer).

## How the numbers are made

```
store APIs/reports ──fetch──▶ rawimports ──normalise──▶ customers / subscriptions / transactions (ledger)
                                                                    │
                                                    metrics engine (pure, tested)
                                                                    ▼
                                             mrrsegments · mrrmovements · dailymetrics
```

- **Raw first.** Everything a store returns is saved as-is in `rawimports`, versioned by content hash. The ledger is
  rebuilt from the latest raw versions, so a normaliser fix needs **Rebuild**, not a re-download.
- **Derived tables are disposable.** After every sync the org's metrics are recomputed from the ledger.
- **Money** is stored as integer minor units, in the transaction's currency, plus converted to the reporting currency at that day's ECB rate
  (from [Frankfurter](https://frankfurter.dev); weekends use the last working day's rate). ECB covers about 30
  currencies; the rest (AED, SAR, VND and others the App Store sells in) come from
  [currency-api](https://github.com/fawazahmed0/exchange-api), daily from March 2024. A transaction with no rate is
  left out of MRR, and the sync log names the currency.

### Definitions

- **MRR**: for each paying subscription, the price of the current paid period as a monthly amount (annual ÷ 12,
  weekly × 52 ÷ 12), after discounts. Converted at the payment's date, so it doesn't move mid-period.
- **Gross / Net**: gross is what the customer paid. For Apple and Google that includes GST/VAT (the store price);
  for Stripe it excludes tax the invoice lists. Under **ChartMogul rules**, Google's gross excludes tax too, as
  ChartMogul counts it (checked against a real export: within about 1%); Apple's stays the store price, as
  ChartMogul's does. Net is what reached you after Stripe's fees and Apple's and Google's commission and tax.
  Toggle at the top of each chart.
- **Trials** aren't MRR. A trial becomes **New** MRR when the first payment lands.
- **Churn** is recognised when the paid period ends (or at once for an immediate cancellation), not when auto-renew
  is turned off. Future churn isn't shown until it happens. A renewal that's due but not imported yet keeps the
  subscription live for a few days (the late renewal grace).
- **Movements** are per customer per day: new, expansion, contraction, churn, reactivation, and **exchange rate**
  (same subscriptions and native prices, different value in the reporting currency). A same-day plan switch is expansion or contraction.
- **Customer churn rate** = customers lost in the month ÷ customers at its start.
  **Net MRR churn** = (churn + contraction − expansion − reactivation) ÷ MRR at its start.
- **LTV** = ARPA ÷ average monthly customer churn over the last 3 months.

### Two views

| | Linked (default) | ChartMogul rules |
|---|---|---|
| A customer | One person, linked across Apple, Google and Stripe by your app's user id (user links, the app backend feed, or Stripe customer metadata `user_id`, `userId` or `UserId`) | One per source |
| Moving from Apple to Stripe | Not churn | Churn + new |
| Full refund | Removes MRR from the refund date | Doesn't change MRR (cash only) |
| Partial refund | Doesn't change MRR | Doesn't change MRR |
| Google Play gross | Includes GST/VAT | Excludes it |
| Stripe subscription past due | Leaves MRR when the paid period ends (switchable) | Keeps MRR until it's cancelled |

Use **ChartMogul rules** to check figures against ChartMogul exports for the same months. Exchange rates differ
(ChartMogul uses Open Exchange Rates), so expect small differences on revenue in other currencies.

### Counting choices

Some rules are a matter of taste, so each app chooses them at setup or later in **Settings → How numbers are
counted**. The defaults are how appcharts has always counted. Changing one recounts the whole history from the stored
data (a rebuild shows in the Sync log).

| Choice | Default | Other option |
|---|---|---|
| Failed renewals (Linked view) | Churn when the paid period ends; undone if the store collects | Keep as a subscriber until the store gives up, as ChartMogul does: Apple's billing retry and Google's grace period and account hold (from the app backend feed), and Stripe's past due |
| Count pending sales | On: payments the app backend saw before the store's data has them count straight away | Off: they count once the store's data has them |
| Full refunds remove MRR (Linked view) | On, from the refund date | Off: MRR runs to the end of the paid period |
| Late renewal grace | 3 days | 0 to 14 days |
| Default view and amounts | Linked, gross | ChartMogul rules, net. Only a starting point: each browser remembers its own pick |
| Syncing | Automatic: every connection daily, and the app backend feed every few minutes | Only when someone clicks **Sync now** (a new connection still imports its history straight away) |
| Daily sync | 7:00 in the app's time zone (or `APPCHARTS_DAILY_HOUR`) | Any hour |
| Weeks start on | Monday | Sunday |

The ChartMogul view always follows ChartMogul's own rules, whatever the failed renewal and refund choices are.

## Develop

Needs the .NET 10 SDK, Node 22 and a local Postgres.

```sh
# API (uses appsettings.Development.json: local Postgres, keys in ./.keys)
createuser -P -d appcharts && createdb -O appcharts appcharts        # password: appcharts
cd src/AppCharts.Web && ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://localhost:5080 dotnet run

# Front end with hot reload, proxying /api to :5080
cd src/AppCharts.Web/ClientApp && npm install && npm run dev
```

In Development, `POST /api/dev/demo` (signed in) adds a **synthetic** Stripe connection with three years of made-up
customers, so the pipeline and UI can be tried without a Stripe account. It's labelled "Demo data (synthetic)".
Remove it from Connections.

Tests: `dotnet test`. The integration tests need a throwaway Postgres database: they use `APPCHARTS_TEST_DB` (default
`Host=localhost;Database=appcharts_test;Username=appcharts;Password=appcharts`), drop and recreate it, and are skipped
when it can't be reached (create it first: `createdb -O appcharts appcharts_test`). The exchange rate tests use a
second one, `APPCHARTS_TEST_FX_DB` (default: the same with `Database=appcharts_test_fx`). The `appcharts` role needs
to be able to create databases (`createuser -P -d`).

Migrations: `dotnet ef migrations add <Name> -p src/AppCharts.Model -s src/AppCharts.Model -o Migrations`.
They're applied at startup.

### Layout

| Project | What |
|---|---|
| `src/AppCharts.Model` | Entities, `AppDbContext` (tenant query filters, lowercase names), migrations |
| `src/AppCharts.Services` | Connectors (fetch + normalise), ledger writer, FX, metrics engine and rebuilder, sync runner |
| `src/AppCharts.Web` | API controllers, auth, scheduler; `ClientApp/` is the Vue app, built into `wwwroot/` |
| `tests/AppCharts.Tests` | Metrics engine, connectors and normalisers (Stripe, Apple, Google, the app backend feed, ChartMogul), FX, payouts, the scheduler, and API integration tests |

### Security notes

- Passwords, lockout and hashing: ASP.NET Core Identity. Tokens: `JsonWebTokenHandler` / `JwtBearer`. Credential
  encryption: ASP.NET Core Data Protection. No hand-written crypto.
- Custom parts: the refresh-token flow (32 random bytes, stored as SHA-256, rotated on every use; reusing an old one
  revokes all of that user's sessions) and the first-run setup lock.
- Access tokens live in memory in the SPA. The refresh token is an HttpOnly, SameSite=Strict cookie scoped to
  `/api/auth`.
- Tenancy: EF query filters on every tenant table, and `SaveChanges` refuses to write a row for another org (or any
  tenant row with no org set). Background jobs set the org explicitly per scope.
- AI agent tokens: signed with the same `JsonWebTokenHandler` and key but for the `appcharts-agent` audience, and
  accepted only on `/api/agent` (a policy scheme picks the JwtBearer scheme by path). Each request also checks the
  session row is open, so ending it works at once. The token isn't stored. Custom part: that session check.

## Payouts

The Payouts page predicts each store's payouts, net of fees, in the reporting currency:

- **Apple** pays each Apple fiscal month (Sunday to Saturday; 5, 4 and 4 weeks each quarter from the start of October)
  about 33 days after it ends, and always within 45. Sales count in the fiscal month of their Pacific Time date.
- **Google Play** pays each calendar month's earnings (Pacific Time) around the 15th of the next month.
- **Stripe** is assumed to pay out daily (Stripe's default): each payment on the day it becomes available, from its
  balance transaction's `available_on`.

A payout whose period isn't over is what's been earned so far plus renewals still due before the period ends, each at
its last net amount × the share of that platform's renewals (annual and shorter plans apart) that went through over
the past year. Trials converting aren't counted. Store exchange rates differ a little from ours, and Apple's net is
estimated in history mode, so check past payouts against the bank.

## Compare with your app

**Checks → Compare with your app** lines your app's subscriptions up with the store data, subscription by subscription,
from the last user links CSV uploaded with its `status` column.

- **Current in your app**: a status of `active`, `trialing` or `grace_period`, on a row that isn't
  retired. A purchase on several rows (it moved account) counts once.
- **Paying in AppCharts**: live MRR today, in the Linked view.
- **Apple and Stripe match by token** (the original transaction id, the subscription id). Each difference says why,
  from the store's side: on a trial, payment failing (billing retry), refunded, the store says it ended, or not in the
  store data; or from your app's: a status that doesn't give access, only retired rows, or no row at all. User ids
  link to your admin if you set a **user page link** in Settings (`https://admin.example.com/users/{id}`).
- **Google Play is compared by count only**: your app has purchase tokens, the reports have order ids.
- Rows with any other store name (gift cards, say) have no store payment, so they only appear in your app's count.

## Export report

**Data → Export report**: pick sections (summary, MRR, movements, a period's breakdown, platforms, customers, churn,
upcoming payouts), the range, view and gross or net, and give it a title. The preview is the page at A4 width;
**Create PDF** opens the browser's print dialog, where "Save as PDF" saves it. Charts stay vector, tables carry over
pages with their headers, and it prints in light colours whatever the theme. The choices are kept in the browser.

## AI prompts

**Insights → AI prompts** writes a question about your numbers, with your data, ready to paste into an AI assistant such
as Claude. It holds monthly totals only (MRR, movements, customers, churn rates, MRR by store, what's set to cancel),
never customers' names or emails, and appcharts doesn't send it anywhere: copy it, or download it as Markdown.

- **Is my MRR and ARR actually increasing?** Growth once FX, the partial current month and seasonality are set aside,
  how fast, and what's driving it.
- **What are my best and worst months?** Rankings by net MRR, new business and churn, and seasonal patterns across years.

- **Dig into the data with your own question** (needs an AI session): the agent fetches what it needs and answers.

It follows the Gross/Net and Linked/ChartMogul rules filters. New prompts go in
`src/AppCharts.Web/ClientApp/src/lib/prompts.js`: a title, a description and a `build` that returns the text.

### AI sessions: live, read-only data for an agent

To let an AI agent fetch the rows itself, start an **AI session** on the same page. Pick how long it lasts (1, 4 or 24
hours) and appcharts gives you a token and instructions to paste into the agent. While the session is open the prompts
include them too. **End session** cuts the agent off at once; otherwise the token stops at the end of the session.

- The agent reads `GET /api/agent/guide` first: Markdown listing the endpoints and the rules (keep the data and the token
  to itself, work locally, read only, say when it's done).
- Its endpoints, under `/api/agent`, only read: `summary`, `monthly`, `daily`, `movements`, `churn`, `plans`,
  `platforms`, `cancellations`, `retrying`, `subscriptions`, `transactions` and `customers`. Money is in minor units of
  the reporting currency; lists come in pages (`limit`, `cursor`). The guide also says how this app counts (its
  [counting choices](#counting-choices)), so the agent reads the numbers the same way.
- Nothing in them identifies a person: no emails, names, store customer ids or app user ids. Customers are numbers.
- The token is a JWT for its own audience: it opens only `/api/agent`, and the sign-in token doesn't open `/api/agent`.
  Each request checks the session is still open and counts it, so the page shows how much the agent read and when.
- It works for an agent that can reach your appcharts server and send a header, such as Claude Code on your computer. A
  chat in a browser can't, so use a prompt there.
- appcharts can't control what an agent does with what it reads. The guide tells it to keep the data local, and the data
  has no personal details, but only give the token to an agent you trust.

## Plans

**Subscribers → Plans** lists each store product and plan with subscriptions paying today or on a free trial: how many,
how many are set to cancel, the MRR, the MRR per subscription, the price most of them last paid (in its own currency),
and each plan's share of MRR.

## Compare with ChartMogul

**Checks → Compare with ChartMogul** takes ChartMogul's MRR movements export (Reports → MRR → Export, filtered to
some data sources if you like) and lines it up month by month against ours under ChartMogul's rules: MRR at each
month's end, and new, churn, reactivation, expansion and contraction with their customer counts. Pick the same
stores the export was filtered to. The range comes from the file name; the first and last months are clipped to it,
as ChartMogul does. The file stays in the browser. Endpoint: `GET /api/metrics/monthly`.

## App backend feed: sales as they happen

Apple's and Google's own data lags a day or more. Your app's backend already receives each store's notifications
(Apple's App Store Server Notifications, Google's real-time developer notifications). Add one endpoint that serves
them back in order, as [docs/backend-feed.md](docs/backend-feed.md) describes (it's written so an AI coding agent can
build it in your backend), then **Connections → Add app backend** with its address and key. AppCharts reads it every
5 minutes (`Sync__FeedMinutes`), or on **Sync now** for an app that syncs manually; the first read takes everything
the feed has kept.

- **Apple**: each notification names its purchase, whose history is fetched from the App Store Server API straight
  away (with the In-App Purchase key), so a sale is confirmed within minutes. Until then, the notification's own
  transaction counts as a pending payment. Purchases the feed had a notification for are also included in the daily
  history fetch, so new subscribers missing from an older user links CSV aren't missed.
- **Google**: the purchase your backend looked up for each notification gives the order id, plan and expiry. A
  purchase or renewal that isn't in a sales report yet counts as a pending payment under that order id, priced like
  the subscription's last payment (or the latest one on the same plan and currency, or else the plan's list price,
  with net estimated). When the report lands, its row replaces the pending one.
- **Google free trials**: each purchase in a free trial (by Google's offer phase) gives the trial's start and end: on
  the subscription its first payment renews, or on a subscription of its own, trialing until the trial ends and then
  ended, for one that never pays.
- **Users**: the feed's `userId`, or the user links CSV, links each purchase to your user. A Google customer is then
  your user (`user:<id>`, as Apple's are) in both views, so someone who buys again is a reactivation, not churn and
  new. A plan change or restore (a new token naming the one it replaced) joins the earlier subscription's customer.
- **Cancellations**: when someone turns off renewal (Apple's `DID_CHANGE_RENEWAL_STATUS` with `AUTO_RENEW_DISABLED`,
  Google's `SUBSCRIPTION_CANCELED`), their subscription shows as set to cancel, as Stripe's do: still paying, and in
  MRR, until its period ends, then churn. Turning it back on (Apple's `AUTO_RENEW_ENABLED`, Google's
  `SUBSCRIPTION_RESTARTED`), a renewal or a new purchase undoes it. A trial set to end is listed too. See them under
  **Subscribers → Cancellations** and on the dashboard. A purchase replaced by a plan change doesn't count.
- **Retrying payment**: when a renewal fails (Apple's `DID_FAIL_TO_RENEW`, Google's grace period and account hold) the
  store keeps trying to charge for up to about 60 days. By default appcharts counts the subscription as churned once
  its paid period ends, and undoes that if the store collects; ChartMogul keeps such subscribers until the store gives
  up, so its churn reads lower in the meantime. An app can choose ChartMogul's way (see
  [Counting choices](#counting-choices)). They're listed, with Stripe's past-due subscriptions, under **Subscribers →
  Cancellations → Retrying payment**, and the MRR breakdown shows how many of this period's churns they are.
- **Pending payments count** in MRR and movements (unless the app turns that off), and the dashboard says how many
  there are and what they add.
  A customer's page marks them *pending*. One the store's data hasn't confirmed after 7 days is dropped at the next
  sync.
- Stripe isn't in the feed: its API is already current.

### Moving from ChartMogul

- **Checks → Compare with ChartMogul** checks our numbers against ChartMogul's exports (see above).
- **Connections → Add ChartMogul links** (a read-only ChartMogul API key) helps if your app sent each Google purchase
  to ChartMogul with your user id as the customer's external id: ChartMogul's invoices then say which user each Google
  order belongs to, which links Google subscriptions from before the feed. Only that link is read, daily; amounts
  still come from Google's reports. Where the feed or user links name a different user, theirs is kept.
- Leaving ChartMogul: once the feed covers new purchases, use **Stop syncing, keep links** on the ChartMogul
  connection. The links already read stay in use for older Google orders, the API key is deleted, and ChartMogul isn't
  contacted again. Don't remove the connection: that deletes the links too. **Start again** takes a new key.

## Roadmap

- Finance reports as Apple's monthly control totals.
- A page showing, per source, the date before which figures are estimated.
- More stores and payment providers: a connector implements `IConnector` (fetch raw data, normalise it into the
  ledger). See `src/AppCharts.Services/Connectors`.

## Licence

MIT. See [LICENSE](LICENSE).
