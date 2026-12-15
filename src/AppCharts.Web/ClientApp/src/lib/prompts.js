import { api, query } from "@/lib/api";
import { prefs, tzLabel } from "@/lib/format";
import { agentInstructions } from "@/lib/aiSession";

// Prompts for an AI assistant: the question, what the numbers mean, and the app's own data as tables. Only totals
// per month go in, never customers' names or emails.

const ALL_TIME = "2000-01-01";
const stores = { stripe: "Stripe", apple: "Apple App Store", google: "Google Play" };

// Whole units of the reporting currency: enough for trends, and shorter tables
const units = (minor) => Math.round((minor ?? 0) / 100);
const pct = (rate) => (rate === null || rate === undefined ? "" : (rate * 100).toFixed(1));
const monthOf = (iso) => iso.slice(0, 7);

function table(headers, rows) {
  return [`| ${headers.join(" | ")} |`, `|${headers.map(() => "---").join("|")}|`, ...rows.map((r) => `| ${r.join(" | ")} |`)].join("\n");
}

// A month is partial when its data stops before the month's last day (the current month)
function isPartial(row) {
  const end = new Date(`${row.end}T00:00:00Z`);
  const next = new Date(end);
  next.setUTCDate(end.getUTCDate() + 1);
  return next.getUTCMonth() === end.getUTCMonth();
}

// From the first month with anything in it
function trimLeading(rows) {
  const first = rows.findIndex((r) => r.mrr || r.new || r.churn || r.reactivation || r.subscriptions);
  return first < 0 ? [] : rows.slice(first);
}

async function load(f) {
  const base = { mode: f.mode, basis: f.basis };
  const [monthly, churn, cancellations, byStore] = await Promise.all([
    api(`/api/metrics/monthly?${query({ ...base, from: ALL_TIME })}`),
    api(`/api/metrics/churn?${query({ ...base, from: ALL_TIME })}`).catch(() => []),
    api(`/api/metrics/cancellations?${query(base)}`).catch(() => null),
    Promise.all(Object.keys(stores).map(async (s) => [s, await api(`/api/metrics/monthly?${query({ ...base, from: ALL_TIME, source: s })}`).catch(() => [])])),
  ]);
  const rows = trimLeading(monthly);
  const months = new Set(rows.map((r) => monthOf(r.start)));
  return {
    rows,
    churn: churn.filter((c) => months.has(monthOf(c.date))),
    cancellations,
    byStore: byStore
      .map(([s, list]) => [s, Object.fromEntries(list.map((r) => [monthOf(r.start), r.mrr]))])
      .filter(([, m]) => Object.values(m).some((v) => v)),
  };
}

function context(f, d) {
  const last = d.rows.at(-1);
  const currency = prefs.currency;
  return [
    "## About the data",
    `- It comes from appcharts, the subscription analytics for my app${prefs.appName ? `, ${prefs.appName}` : ""}: subscriptions sold through ${d.byStore.map(([s]) => stores[s]).join(", ") || "the app stores and Stripe"}.`,
    `- Amounts are whole ${currency}. ${f.basis === "net"
      ? "They're net: what reached me after store and processor fees."
      : "They're gross: what customers paid (Apple and Google prices include GST/VAT; Stripe excludes tax it lists)."}`,
    `- ${f.mode === "chartMogul"
      ? "Customers are counted as ChartMogul does: each store's customer separately."
      : "Customers are linked: one person who pays on more than one store, or comes back, is one customer."}`,
    "- MRR is monthly recurring revenue: each paying subscription's price as a monthly amount (annual ÷ 12). ARR = MRR × 12. MRR is taken on each month's last day.",
    "- MRR movements in a month: new (first-time customers), expansion (paying more), contraction (paying less, a negative number), churn (customers who stopped, negative), reactivation (former customers who came back), FX (value change from exchange rates and fees, not from customers). They add up to the month's MRR change.",
    "- Free trials don't count in MRR until the first payment.",
    last && isPartial(last) ? `- The last month, ${monthOf(last.start)}, is only to ${last.end}: it isn't a full month.` : null,
    `- Today is ${last?.end ?? "unknown"} (${tzLabel()}, ${prefs.timeZone}).`,
  ].filter(Boolean).join("\n");
}

function monthlyTable(d) {
  const churnBy = Object.fromEntries(d.churn.map((c) => [monthOf(c.date), c]));
  return table(
    ["Month", "MRR at end", "ARR at end", "Net MRR change", "New", "Expansion", "Contraction", "Churn", "Reactivation", "FX", "Subscriptions", "Customers", "New customers", "Churned customers", "Customer churn %", "Net MRR churn %"],
    d.rows.map((r) => {
      const c = churnBy[monthOf(r.start)];
      const net = r.new + r.expansion + r.contraction + r.churn + r.reactivation + r.fx;
      return [
        monthOf(r.start) + (isPartial(r) ? " (partial)" : ""), units(r.mrr), units(r.mrr * 12), units(net), units(r.new), units(r.expansion),
        units(r.contraction), units(r.churn), units(r.reactivation), units(r.fx), r.subscriptions, r.customers, r.newCustomers,
        r.churnCustomers, pct(c?.customerChurnRate), pct(c?.netMrrChurnRate),
      ];
    }),
  );
}

function storeTable(d) {
  if (d.byStore.length < 2) return null;
  return table(["Month", ...d.byStore.map(([s]) => stores[s])], d.rows.map((r) => [monthOf(r.start), ...d.byStore.map(([, m]) => units(m[monthOf(r.start)]))]));
}

function cancellationsText(d) {
  const c = d.cancellations;
  if (!c) return null;
  const soon = c.rows.filter((r) => !r.trial && (new Date(`${r.ends}T00:00:00Z`) - new Date(`${c.asOf}T00:00:00Z`)) / 864e5 <= 30);
  return [
    `- ${c.paying} paying subscriptions are set to cancel (renewal turned off), taking ${units(c.mrr)} MRR as each one ends; ${soon.length} of them (${units(soon.reduce((a, r) => a + r.mrr, 0))} MRR) end in the next 30 days.`,
    `- ${c.trials} free trials are set to end without converting.`,
    c.storesCovered ? null : "- Only Stripe reports this here, so Apple and Google cancellations are missing.",
  ].filter(Boolean).join("\n");
}

function dataSection(d) {
  const storeMrr = storeTable(d);
  const cancels = cancellationsText(d);
  return [
    "## Monthly figures",
    monthlyTable(d),
    storeMrr ? "## MRR at the end of each month, by store\n" + storeMrr : null,
    cancels ? "## Set to cancel today\n" + cancels : null,
  ].filter(Boolean).join("\n\n");
}

// With an open AI session, the agent can fetch the rows behind the tables and check or go past them
function finish(parts, session) {
  if (!session) return parts.join("\n\n");
  return [...parts, agentInstructions(session) + "\n\nUse it to check the figures above and to dig further where they don't answer the question, fetching only what you need."].join("\n\n");
}

export const prompts = [
  {
    id: "growth",
    title: "Is my MRR and ARR actually increasing?",
    description: "Whether revenue is really growing once exchange rates, the partial current month and seasonality are set aside, how fast, and what's driving it.",
    async build(f, session) {
      const d = await load(f);
      if (!d.rows.length) return null;
      return finish([
        "I run a subscription app and want an honest answer to one question: **is my MRR (and so ARR) actually increasing?**",
        context(f, d),
        dataSection(d),
        [
          "## What I'd like from you",
          "1. A direct answer first: growing, flat or shrinking, with the two or three numbers that show it.",
          "2. Separate real growth from noise: FX movements (exchange rates and fees, not customers), one-off jumps or drops, the partial current month, and seasonality (compare the same months in different years where the data allows).",
          "3. The underlying growth rate: average monthly growth (compounded) over the last 3, 6 and 12 full months, and whether it's speeding up or slowing down.",
          "4. What's driving it: new business against churn, expansion and contraction, reactivations, and which store is growing or shrinking.",
          "5. What the subscriptions set to cancel mean for the next month or two.",
          "6. Anything that looks off in the data, and what you'd look at next.",
          "Show the calculations you rely on, keep it concise, and say plainly when there isn't enough data to tell.",
        ].join("\n"),
      ], session);
    },
  },
  {
    id: "months",
    title: "What are my best and worst months?",
    description: "Ranks months by net MRR gained, new business and churn, looks for seasonal patterns across years, and what set the best and worst apart.",
    async build(f, session) {
      const d = await load(f);
      if (!d.rows.length) return null;
      return finish([
        "I run a subscription app and want to know **which months are my best and which are my worst**, and why.",
        context(f, d),
        dataSection(d),
        [
          "## What I'd like from you",
          "1. The best and worst 3 full months by net MRR change, and separately by new business (new MRR and new customers) and by churn. Leave out the partial current month, or flag it if it stands out.",
          "2. For each, what made it good or bad: new customers, churn, expansion, reactivations, FX, or a single store.",
          "3. Seasonality: do the same calendar months tend to be strong or weak year after year? Group by calendar month across years where the data allows, and say how confident the pattern is given how many years there are.",
          "4. Whether the bad months are getting less bad over time, and whether the good ones are getting better.",
          "5. Practical ideas from the pattern, such as when to run promotions, launch features or change prices, kept cautious where the data is thin.",
          "Use a small table for the rankings, show the numbers behind each conclusion, and keep it concise.",
        ].join("\n"),
      ], session);
    },
  },
  {
    id: "explore",
    title: "Dig into the data with your own question",
    description: "For an agent with live access: it fetches the rows it needs (plans, subscriptions, payments, movements) and answers whatever you ask.",
    needsSession: true,
    async build(f, session) {
      if (!session) return null;
      return [
        `I run a subscription app${prefs.appName ? `, ${prefs.appName},` : ""} and want you to analyse its subscription data for me.`,
        agentInstructions(session),
        [
          "## Getting started",
          `1. Read the guide, then fetch \`/summary\` to see what's there. Use \`mode=${f.mode}\` and \`basis=${f.basis}\` unless the question needs otherwise.`,
          "2. Fetch only what the question needs, and show the calculations behind your answer.",
          "3. Say plainly when the data can't answer something.",
        ].join("\n"),
        "## My question\n\n(Write your question here.)",
      ].join("\n\n");
    },
  },
];
