<script setup>
// Pick sections, preview them at A4 width, and print to PDF. The preview is the printed page: charts are SVG, so they
// stay sharp, and they're laid out at the paper's width so nothing resizes when printing.
import { computed, onBeforeUnmount, onMounted, ref, watch } from "vue";
import { useStorage } from "@vueuse/core";
import { api, query } from "@/lib/api";
import { useFilters } from "@/stores/filters";
import { count, dateLabel, dateTime, money, percent, sourceColor, sourceLabel, prefs, tzLabel } from "@/lib/format";
import { movementLegend, movementSeries } from "@/lib/metrics";
import FilterBar from "@/components/FilterBar.vue";
import XyChart from "@/components/charts/XyChart.vue";
import PieChart from "@/components/charts/PieChart.vue";
import DataTable from "@/components/charts/DataTable.vue";
import { Button } from "@/components/ui/button";
import { Card, CardContent } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { Switch } from "@/components/ui/switch";

const sections = [
  { key: "summary", label: "Summary", help: "MRR, ARR, customers, ARPA, trials and churn, with the change" },
  { key: "mrr", label: "MRR over time", help: "Chart" },
  { key: "movements", label: "MRR movements", help: "Chart and table: new, expansion, contraction, churn, reactivation" },
  { key: "breakdown", label: "MRR breakdown", help: "One period's movements, like ChartMogul's panel" },
  { key: "platforms", label: "Platforms", help: "MRR by store, as a pie and a table" },
  { key: "customers", label: "Customers over time", help: "Chart" },
  { key: "churn", label: "Churn", help: "Monthly churn rates, chart and table" },
  { key: "payouts", label: "Payouts", help: "Upcoming store payouts" },
];
const picked = useStorage("appcharts.report.sections", ["summary", "mrr", "movements", "breakdown", "platforms", "churn"]);
const title = useStorage("appcharts.report.title", "Subscription report");
const breakdownPeriod = useStorage("appcharts.report.breakdownPeriod", "lastMonth");
const has = (k) => picked.value.includes(k);
function toggle(k, on) {
  picked.value = on ? sections.map((s) => s.key).filter((x) => x === k || picked.value.includes(x)) : picked.value.filter((x) => x !== k);
}

const f = useFilters();
const data = ref({});
const loading = ref(false);
const error = ref("");
let seq = 0;

// Everything the picked sections need, fetched together
async function load() {
  const mine = ++seq;
  loading.value = true;
  error.value = "";
  const base = { mode: f.mode, basis: f.basis };
  const range = { ...base, from: f.from(), interval: f.interval };
  const want = {
    overview: () => api(`/api/metrics/overview?${query(base)}`),
    mrr: has("mrr") && (() => api(`/api/metrics/series?${query({ ...range, metric: "mrr" })}`)),
    movements: has("movements") && (() => api(`/api/metrics/movements?${query(range)}`)),
    breakdown: has("breakdown") && (() => api(`/api/metrics/breakdown?${query({ ...base, period: breakdownPeriod.value })}`)),
    platforms: has("platforms") && (() => api(`/api/metrics/platforms?${query(base)}`)),
    customers: has("customers") && (() => api(`/api/metrics/series?${query({ ...range, metric: "customers" })}`)),
    churn: has("churn") && (() => api(`/api/metrics/churn?${query({ ...base, from: f.from() })}`)),
    payouts: has("payouts") && (() => api("/api/payouts?months=3")),
  };
  try {
    const entries = await Promise.all(Object.entries(want).filter(([, fn]) => fn).map(async ([k, fn]) => [k, await fn()]));
    if (mine === seq) data.value = Object.fromEntries(entries);
  } catch (e) {
    if (mine === seq) error.value = e.message;
  } finally {
    if (mine === seq) loading.value = false;
  }
}
const key = computed(() => JSON.stringify([f.mode, f.basis, f.range, f.interval, picked.value, breakdownPeriod.value]));
let timer;
watch(key, () => { clearTimeout(timer); timer = setTimeout(load, 150); }, { immediate: true });

const currency = computed(() => data.value.overview?.currency ?? prefs.currency);
const m = (v) => money(v, currency.value);
const mc = (v) => money(v, currency.value, { compact: true });
const kpi = computed(() => Object.fromEntries((data.value.overview?.kpis ?? []).map((k) => [k.key, k])));
const change = (k) => {
  const x = kpi.value[k];
  if (!x || !x.previous) return "";
  const c = (x.value - x.previous) / Math.abs(x.previous);
  return `${c >= 0 ? "+" : "−"}${(Math.abs(c) * 100).toFixed(1)}%`;
};
const tiles = computed(() => [
  { label: "MRR", value: m(kpi.value.mrr?.value ?? 0), change: change("mrr"), hint: "vs 30 days ago" },
  { label: "ARR", value: m(kpi.value.arr?.value ?? 0), change: change("arr"), hint: "vs 30 days ago" },
  { label: "Customers", value: count(kpi.value.customers?.value ?? 0), change: change("customers"), hint: "vs 30 days ago" },
  { label: "ARPA", value: m(kpi.value.arpa?.value ?? 0), change: change("arpa"), hint: "vs 30 days ago" },
  { label: "Subscriptions", value: count(kpi.value.subscriptions?.value ?? 0), change: change("subscriptions"), hint: "vs 30 days ago" },
  { label: "Trials", value: count(kpi.value.trialing?.value ?? 0), change: change("trialing"), hint: "vs 30 days ago" },
  { label: "Customer churn, last month", value: percent(kpi.value.customerChurnRate?.value ?? 0), change: change("customerChurnRate"), hint: "vs month before" },
  { label: "Net MRR churn, last month", value: percent(kpi.value.netMrrChurnRate?.value ?? 0), change: change("netMrrChurnRate"), hint: "vs month before" },
]);

const fmtDate = (d) => dateLabel(d, f.interval);
const mrrRows = computed(() => (data.value.mrr?.[0]?.points ?? []).map((p) => ({ date: p.date, mrr: p.value })));
const customerRows = computed(() => (data.value.customers?.[0]?.points ?? []).map((p) => ({ date: p.date, customers: p.value })));
const moveColumns = computed(() => [
  { key: "date", label: f.interval === "month" ? "Month" : "Period", format: fmtDate },
  { key: "new", label: "New", format: m, align: "right" },
  { key: "expansion", label: "Expansion", format: m, align: "right" },
  { key: "reactivation", label: "Reactivation", format: m, align: "right" },
  { key: "contraction", label: "Contraction", format: m, align: "right" },
  { key: "churn", label: "Churn", format: m, align: "right" },
  { key: "net", label: "Net", format: m, align: "right" },
]);
const breakdownLabels = { New: "New business", Expansion: "Expansion", Contraction: "Contraction", Churn: "Churn", Reactivation: "Reactivation", Fx: "Exchange rates" };
const periodLabels = { thisMonth: "This month", lastMonth: "Last month", last30Days: "Last 30 days", thisYear: "This year", lastYear: "Last year" };

const platforms = computed(() => data.value.platforms?.platforms ?? []);
const platformTotal = computed(() => platforms.value.reduce((a, p) => a + p.mrr, 0));
const pieParts = computed(() => platforms.value.map((p) => ({ key: p.source, label: sourceLabel[p.source], color: sourceColor[p.source], value: p.mrr })));

const churnColumns = [
  { key: "date", label: "Month", format: (d) => dateLabel(d, "month") },
  { key: "customersAtStart", label: "Customers at start", format: count, align: "right" },
  { key: "churnedCustomers", label: "Churned", format: count, align: "right" },
  { key: "customerChurnRate", label: "Customer churn", format: (v) => percent(v), align: "right" },
  { key: "grossMrrChurnRate", label: "Gross MRR churn", format: (v) => percent(v), align: "right" },
  { key: "netMrrChurnRate", label: "Net MRR churn", format: (v) => percent(v), align: "right" },
];
const churnRows = computed(() => (data.value.churn ?? []).map((r) => ({ date: r.date, rate: r.customerChurnRate ?? 0 })));
const upcoming = computed(() => (data.value.payouts?.payouts ?? []).filter((p) => p.status !== "paid"));
const day = (iso) => new Date(`${iso}T00:00:00`).toLocaleDateString(undefined, { day: "numeric", month: "short", year: "numeric" });

const modeLabel = computed(() => (f.mode === "linked" ? "Linked (one person across stores)" : "ChartMogul's rules"));
const rangeLabel = computed(() => ({ "3m": "last 3 months", "6m": "last 6 months", "12m": "last 12 months", "24m": "last 24 months", "36m": "last 36 months", all: "all time" })[f.range] ?? f.range);

// Print in light colours whatever the app's theme
function lightForPrint() {
  document.documentElement.classList.remove("dark");
  document.body.classList.remove("theme-dark");
}
const restoreTheme = () => window.applyTheme?.();
onMounted(() => {
  addEventListener("beforeprint", lightForPrint);
  addEventListener("afterprint", restoreTheme);
});
onBeforeUnmount(() => {
  removeEventListener("beforeprint", lightForPrint);
  removeEventListener("afterprint", restoreTheme);
  restoreTheme();
});
function print() {
  lightForPrint();
  const old = document.title;
  document.title = `${title.value} ${data.value.overview?.asOf ?? ""}`.trim();
  // Let the light colours apply before the print snapshot
  requestAnimationFrame(() => requestAnimationFrame(() => {
    window.print();
    document.title = old;
  }));
}
</script>

<template>
  <div class="grid gap-6">
    <div class="print:hidden">
      <h1 class="text-2xl font-semibold">Export report</h1>
      <p class="text-sm text-muted-foreground">
        Pick what goes in. The preview below is the PDF: <strong>Create PDF</strong> opens the print dialog, where you choose
        “Save as PDF”.
      </p>
    </div>

    <Card class="print:hidden">
      <CardContent class="grid gap-5">
        <div class="grid gap-1.5 sm:max-w-md">
          <Label for="report-title">Title</Label>
          <Input id="report-title" v-model="title" />
        </div>
        <div class="grid gap-x-6 gap-y-3 sm:grid-cols-2">
          <label v-for="s in sections" :key="s.key" class="flex items-start gap-3">
            <Switch :model-value="has(s.key)" @update:model-value="(on) => toggle(s.key, on)" class="mt-0.5" />
            <span>
              <span class="text-sm font-medium">{{ s.label }}</span>
              <span class="block text-xs text-muted-foreground">{{ s.help }}</span>
            </span>
          </label>
        </div>
        <div class="flex flex-wrap items-end gap-3">
          <FilterBar />
          <div v-if="has('breakdown')" class="grid gap-1.5">
            <Label>Breakdown period</Label>
            <Select v-model="breakdownPeriod">
              <SelectTrigger class="w-40" aria-label="Breakdown period"><SelectValue /></SelectTrigger>
              <SelectContent>
                <SelectItem v-for="(l, k) in periodLabels" :key="k" :value="k">{{ l }}</SelectItem>
              </SelectContent>
            </Select>
          </div>
          <Button :disabled="loading || !picked.length" class="ml-auto" @click="print">{{ loading ? "Loading…" : "Create PDF" }}</Button>
        </div>
        <p v-if="error" class="text-sm text-destructive">{{ error }}</p>
      </CardContent>
    </Card>

    <!-- The page: 180 mm wide (A4 less 15 mm margins), on screen and on paper -->
    <div class="overflow-x-auto print:overflow-visible">
      <article class="report mx-auto grid w-[744px] grid-cols-[minmax(0,1fr)] gap-7 rounded-lg border bg-card p-8 text-card-foreground shadow-sm print:w-[680px] print:gap-6 print:rounded-none print:border-0 print:p-0 print:shadow-none">
        <header class="border-b pb-4">
          <h1 class="text-2xl font-semibold">{{ title }}</h1>
          <p class="mt-1 text-sm text-muted-foreground">
            {{ data.overview?.asOf ? `As of ${day(data.overview.asOf)} (${tzLabel()})` : "…" }} · {{ f.basis === "gross" ? "Gross" : "Net" }} ·
            {{ modeLabel }} · Charts cover the {{ rangeLabel }}, by {{ f.interval }} · Amounts in {{ currency }}
          </p>
          <p v-if="data.overview?.lastSync" class="text-xs text-muted-foreground">Last sync {{ dateTime(data.overview.lastSync) }}</p>
        </header>

        <section v-if="has('summary')" class="section">
          <h2>Summary</h2>
          <div class="summary grid grid-cols-4 gap-x-4 gap-y-4">
            <div v-for="t in tiles" :key="t.label">
              <div class="text-xs text-muted-foreground">{{ t.label }}</div>
              <div class="text-lg font-semibold tabular-nums">{{ t.value }}</div>
              <div class="text-xs text-muted-foreground">{{ t.change ? `${t.change} ${t.hint}` : "" }}</div>
            </div>
          </div>
        </section>

        <section v-if="has('mrr')" class="section">
          <h2>MRR</h2>
          <p class="note">At the end of each {{ f.interval }}</p>
          <XyChart :series="[{ key: 'mrr', label: 'MRR', color: 'var(--viz-series-1)' }]" :data="mrrRows" :format="mc" :tooltip-format="m" :format-date="fmtDate" :height="220" />
        </section>

        <section v-if="has('movements')" class="section">
          <h2>MRR movements</h2>
          <p class="note">Gains above zero, losses below</p>
          <XyChart type="bar" :series="movementSeries" :legend="movementLegend" :data="data.movements ?? []" :format="mc" :tooltip-format="m" :format-date="fmtDate" :height="220" />
          <div class="mt-3 text-xs"><DataTable :columns="moveColumns" :rows="[...(data.movements ?? [])].reverse()" /></div>
        </section>

        <section v-if="has('breakdown') && data.breakdown" class="section">
          <h2>MRR breakdown: {{ periodLabels[breakdownPeriod].toLowerCase() }}</h2>
          <p class="note">{{ day(data.breakdown.from) }} to {{ day(data.breakdown.to) }}</p>
          <table class="w-full text-sm">
            <tbody>
              <tr v-for="l in data.breakdown.lines" :key="l.type" class="border-b">
                <td class="py-1.5 tabular-nums text-muted-foreground">{{ l.type === "Fx" ? "" : count(l.customers) }}</td>
                <td class="py-1.5">{{ breakdownLabels[l.type] ?? l.type }}</td>
                <td class="py-1.5 text-right tabular-nums">{{ m(l.amount) }}</td>
              </tr>
              <tr class="font-medium">
                <td />
                <td class="py-1.5">Net MRR change</td>
                <td class="py-1.5 text-right tabular-nums">{{ m(data.breakdown.net) }}</td>
              </tr>
              <tr v-if="data.breakdown.scheduledCount" class="text-muted-foreground">
                <td class="py-1.5 tabular-nums">{{ count(data.breakdown.scheduledCount) }}</td>
                <td class="py-1.5">Scheduled to cancel</td>
                <td class="py-1.5 text-right tabular-nums">{{ m(data.breakdown.scheduled) }}</td>
              </tr>
            </tbody>
          </table>
        </section>

        <section v-if="has('platforms') && platforms.length" class="section">
          <h2>MRR by platform</h2>
          <p class="note">Today</p>
          <div class="grid grid-cols-[180px_1fr] items-center gap-6">
            <PieChart :parts="pieParts" :format="m" :size="180" />
            <table class="w-full text-sm">
              <thead><tr class="border-b text-xs text-muted-foreground"><th class="py-1.5 text-left font-medium">Platform</th><th class="text-right font-medium">Subscriptions</th><th class="text-right font-medium">MRR</th><th class="text-right font-medium">Share</th></tr></thead>
              <tbody>
                <tr v-for="p in platforms" :key="p.source" class="border-b">
                  <td class="py-1.5"><span class="mr-1.5 inline-block size-2.5 rounded-full align-middle" :style="{ background: sourceColor[p.source] }" />{{ sourceLabel[p.source] }}</td>
                  <td class="text-right tabular-nums">{{ count(p.subscriptions) }}</td>
                  <td class="text-right tabular-nums">{{ m(p.mrr) }}</td>
                  <td class="text-right tabular-nums">{{ percent(platformTotal ? p.mrr / platformTotal : 0) }}</td>
                </tr>
                <tr class="font-medium">
                  <td class="py-1.5">Total</td>
                  <td class="text-right tabular-nums">{{ count(platforms.reduce((a, p) => a + p.subscriptions, 0)) }}</td>
                  <td class="text-right tabular-nums">{{ m(platformTotal) }}</td>
                  <td class="text-right">100%</td>
                </tr>
              </tbody>
            </table>
          </div>
        </section>

        <section v-if="has('customers')" class="section">
          <h2>Customers</h2>
          <p class="note">At the end of each {{ f.interval }}</p>
          <XyChart :series="[{ key: 'customers', label: 'Customers', color: 'var(--viz-series-1)' }]" :data="customerRows" :format="count" :format-date="fmtDate" :height="220" />
        </section>

        <section v-if="has('churn')" class="section">
          <h2>Churn</h2>
          <p class="note">Customer churn = customers lost ÷ customers at the start of the month</p>
          <XyChart :series="[{ key: 'rate', label: 'Customer churn', color: 'var(--viz-series-1)' }]" :data="churnRows" :format="(v) => percent(v)" :format-date="(d) => dateLabel(d, 'month')" :height="200" />
          <div class="mt-3 text-xs"><DataTable :columns="churnColumns" :rows="[...(data.churn ?? [])].reverse()" /></div>
        </section>

        <section v-if="has('payouts')" class="section">
          <h2>Upcoming payouts</h2>
          <p class="note">Net of store fees, in {{ data.payouts?.currency ?? currency }}. Includes expected renewals.</p>
          <table class="w-full text-sm">
            <thead><tr class="border-b text-xs text-muted-foreground"><th class="py-1.5 text-left font-medium">Expected</th><th class="text-left font-medium">Platform</th><th class="text-left font-medium">For</th><th class="text-right font-medium">Payout</th></tr></thead>
            <tbody>
              <tr v-if="!upcoming.length"><td colspan="4" class="py-1.5 text-muted-foreground">None</td></tr>
              <tr v-for="p in upcoming.slice(0, 20)" :key="`${p.source}${p.periodStart}`" class="border-b">
                <td class="py-1.5 whitespace-nowrap">{{ day(p.expectedDate) }}</td>
                <td>{{ sourceLabel[p.source] }}</td>
                <td>{{ p.label }}</td>
                <td class="text-right tabular-nums">{{ money(p.total, data.payouts.currency) }}</td>
              </tr>
            </tbody>
          </table>
        </section>

        <footer class="border-t pt-3 text-xs text-muted-foreground">
          Gross is what customers paid: {{ f.mode === "chartMogul" ? "Apple with GST/VAT, Google and Stripe without (as ChartMogul counts them)" : "Apple and Google with GST/VAT, Stripe excluding tax it lists" }}. Times in {{ tzLabel() }}.
        </footer>
      </article>
    </div>
  </div>
</template>

<style scoped>
.report h2 {
  font-size: 1rem;
  font-weight: 600;
}
.report .note {
  margin-bottom: 0.75rem;
  font-size: 0.75rem;
  color: var(--muted-foreground);
}
/* Keep a heading with what follows, and each chart and table row whole; long tables carry on over the page */
.report h2,
.report .note {
  break-after: avoid;
}
.report [data-chart],
.report tr,
.report .summary {
  break-inside: avoid;
}
</style>

<style>
@media print {
  @page {
    size: A4;
    margin: 15mm;
  }
  html,
  body {
    background: white !important;
  }
}
</style>
