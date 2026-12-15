import { count, money, prefs } from "./format";

export const metricInfo = {
  mrr: { title: "MRR", description: "Monthly recurring revenue: each paying subscription's price, as a monthly amount (annual ÷ 12).", money: true },
  arr: { title: "ARR", description: "Annual run rate: MRR × 12.", money: true },
  subscriptions: { title: "Subscriptions", description: "Paying subscriptions on the day. Trials aren't counted.", money: false },
  customers: { title: "Customers", description: "Paying customers on the day. In linked mode, one person with several sources counts once.", money: false },
  arpa: { title: "ARPA", description: "Average revenue per account: MRR ÷ customers.", money: true },
  trialing: { title: "Trials", description: "Subscriptions on a free trial on the day.", money: false },
};

export function formatterFor(metric, currency = prefs.currency, compact = false) {
  return metricInfo[metric]?.money ? (v) => money(v, currency, { compact }) : (v) => count(v);
}

export const movementSeries = [
  // Order matters: validated for adjacent stacking. Negatives (contraction, churn) stack below zero.
  { key: "reactivation", label: "Reactivation", color: "var(--viz-reactivation)" },
  { key: "expansion", label: "Expansion", color: "var(--viz-expansion)" },
  { key: "new", label: "New", color: "var(--viz-new)" },
  { key: "contraction", label: "Contraction", color: "var(--viz-contraction)" },
  { key: "churn", label: "Churn", color: "var(--viz-churn)" },
];

export const movementLegend = ["new", "expansion", "reactivation", "contraction", "churn"];
