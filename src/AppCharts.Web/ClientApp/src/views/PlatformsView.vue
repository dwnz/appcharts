<script setup>
import { computed } from "vue";
import { useStorage } from "@vueuse/core";
import { api, query } from "@/lib/api";
import { useLoad } from "@/composables/useLoad";
import { useFilters } from "@/stores/filters";
import { count, dateLabel, money, percent, sourceColor, sourceLabel, prefs, tzLabel } from "@/lib/format";
import FilterBar from "@/components/FilterBar.vue";
import PieChart from "@/components/charts/PieChart.vue";
import XyChart from "@/components/charts/XyChart.vue";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { Tabs, TabsList, TabsTrigger } from "@/components/ui/tabs";

const f = useFilters();
const now = computed(() => ({ mode: f.mode, basis: f.basis }));
const stats = useLoad(() => api(`/api/metrics/platforms?${query(now.value)}`), now);
const overview = useLoad(() => api(`/api/metrics/overview?${query(now.value)}`), now);
const trendParams = computed(() => ({ metric: "subscriptions", mode: f.mode, basis: f.basis, from: f.from(), interval: f.interval, bySource: true }));
const trend = useLoad(() => api(`/api/metrics/series?${query(trendParams.value)}`), trendParams);

const measure = useStorage("appcharts.platforms.measure", "subscriptions");
const currency = computed(() => stats.data.value?.currency ?? prefs.currency);
const m = (v) => money(v, currency.value);
const platforms = computed(() => stats.data.value?.platforms ?? []);
const totals = computed(() => ({
  subscriptions: platforms.value.reduce((a, p) => a + p.subscriptions, 0),
  mrr: platforms.value.reduce((a, p) => a + p.mrr, 0),
}));

const parts = computed(() =>
  platforms.value.map((p) => ({
    key: p.source, label: sourceLabel[p.source], color: sourceColor[p.source],
    value: measure.value === "mrr" ? p.mrr : p.subscriptions,
  })));
const pieFormat = (v) => (measure.value === "mrr" ? m(v) : `${count(v)} subscriptions`);
const share = (v, total) => (total ? v / total : 0);

function change(now, then) {
  if (then === null || then === undefined || then === 0) return null;
  return (now - then) / Math.abs(then);
}
const changeText = (c) => (c === null ? "" : `${c >= 0 ? "+" : "−"}${(Math.abs(c) * 100).toFixed(1)}% vs 30 days ago`);
const kpi = computed(() => Object.fromEntries((overview.data.value?.kpis ?? []).map((k) => [k.key, k])));

// The comparison table: one row per stat, one column per platform
const rows = computed(() => [
  { label: "Paying subscriptions", value: (p) => count(p.subscriptions), sub: (p) => changeText(change(p.subscriptions, p.subscriptionsBefore)), total: count(totals.value.subscriptions) },
  { label: "Share of subscriptions", value: (p) => percent(share(p.subscriptions, totals.value.subscriptions)), total: "100%" },
  { label: "Customers", value: (p) => count(p.customers), total: count(kpi.value.customers?.value), help: f.mode === "linked" ? "Someone on two platforms counts on each; the total counts them once" : "" },
  { label: "On a free trial", value: (p) => count(p.trialing), total: count(platforms.value.reduce((a, p) => a + p.trialing, 0)) },
  { label: "MRR", value: (p) => m(p.mrr), sub: (p) => changeText(change(p.mrr, p.mrrBefore)), total: m(totals.value.mrr) },
  { label: "Share of MRR", value: (p) => percent(share(p.mrr, totals.value.mrr)), total: "100%" },
  { label: "MRR per subscription", value: (p) => m(p.subscriptions ? Math.round(p.mrr / p.subscriptions) : 0), total: m(totals.value.subscriptions ? Math.round(totals.value.mrr / totals.value.subscriptions) : 0) },
  { label: "Kept after store fees", value: (p) => percent(share(p.mrrNet, p.mrrGross)), total: percent(share(platforms.value.reduce((a, p) => a + p.mrrNet, 0), platforms.value.reduce((a, p) => a + p.mrrGross, 0))), help: "Net MRR ÷ gross MRR: what's left after the store's or Stripe's fees" },
  { label: "On an annual plan", value: (p) => percent(share(p.annual, p.subscriptions)), total: percent(share(platforms.value.reduce((a, p) => a + p.annual, 0), totals.value.subscriptions)) },
  { label: "New customers, last 30 days", value: (p) => count(p.newCustomers), sub: (p) => `${m(p.newMrr)} MRR`, total: count(platforms.value.reduce((a, p) => a + p.newCustomers, 0)) },
  { label: "Returning customers, last 30 days", value: (p) => count(p.reactivatedCustomers), total: count(platforms.value.reduce((a, p) => a + p.reactivatedCustomers, 0)) },
  { label: "Churned customers, last 30 days", value: (p) => count(p.churnedCustomers), sub: (p) => `${m(p.churnedMrr)} MRR`, total: count(platforms.value.reduce((a, p) => a + p.churnedCustomers, 0)) },
  { label: "Customer churn, last 30 days", value: (p) => (p.customersBefore ? percent(p.churnedCustomers / p.customersBefore) : "–"), total: "", help: "Churned customers ÷ customers 30 days ago" },
]);

const trendSeries = computed(() =>
  ["stripe", "apple", "google"]
    .filter((k) => (trend.data.value ?? []).some((x) => x.source === k))
    .map((k) => ({ key: k, label: sourceLabel[k], color: sourceColor[k] })));
const trendRows = computed(() => {
  const s = trend.data.value ?? [];
  if (!s.length) return [];
  return s[0].points.map((p, i) => Object.fromEntries([["date", p.date], ...s.map((x) => [x.source, x.points[i]?.value ?? 0])]));
});
</script>

<template>
  <div class="grid gap-6">
    <div class="flex flex-wrap items-end justify-between gap-3">
      <div>
        <h1 class="text-2xl font-semibold">Platforms</h1>
        <p class="text-sm text-muted-foreground">Subscribers and revenue on each platform, as of {{ stats.data.value?.asOf ?? "…" }} ({{ tzLabel() }}).</p>
      </div>
      <FilterBar />
    </div>
    <p v-if="stats.error.value" class="text-sm text-destructive">{{ stats.error.value }}</p>

    <Card>
      <CardHeader class="flex flex-row flex-wrap items-start justify-between gap-3">
        <div class="grid gap-1.5">
          <CardTitle>{{ measure === "mrr" ? "MRR" : "Subscribers" }} by platform</CardTitle>
          <CardDescription>{{ measure === "mrr" ? "Monthly recurring revenue" : "Paying subscriptions (trials aren't counted)" }} today</CardDescription>
        </div>
        <Tabs v-model="measure">
          <TabsList>
            <TabsTrigger value="subscriptions">Subscribers</TabsTrigger>
            <TabsTrigger value="mrr">MRR</TabsTrigger>
          </TabsList>
        </Tabs>
      </CardHeader>
      <CardContent class="flex flex-wrap items-center gap-10">
        <PieChart :parts="parts" :format="pieFormat" />
        <table class="min-w-72 flex-1 text-sm tabular-nums">
          <thead>
            <tr class="text-left text-muted-foreground">
              <th class="py-2 font-normal">Platform</th>
              <th class="py-2 text-right font-normal">{{ measure === "mrr" ? "MRR" : "Subscribers" }}</th>
              <th class="py-2 text-right font-normal">Share</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="p in parts" :key="p.key" class="border-t">
              <td class="py-2"><span class="mr-2 inline-block size-2.5 rounded-full align-middle" :style="{ background: p.color }" aria-hidden="true" />{{ p.label }}</td>
              <td class="py-2 text-right">{{ measure === "mrr" ? m(p.value) : count(p.value) }}</td>
              <td class="py-2 text-right">{{ percent(share(p.value, measure === "mrr" ? totals.mrr : totals.subscriptions)) }}</td>
            </tr>
            <tr class="border-t font-semibold">
              <td class="py-2 pl-[1.125rem]">Total</td>
              <td class="py-2 text-right">{{ measure === "mrr" ? m(totals.mrr) : count(totals.subscriptions) }}</td>
              <td class="py-2 text-right">100%</td>
            </tr>
          </tbody>
        </table>
      </CardContent>
    </Card>

    <Card>
      <CardHeader>
        <CardTitle>Platform stats</CardTitle>
        <CardDescription>Today, and the last 30 days. Amounts are {{ f.basis === "gross" ? "gross" : "net" }}, in {{ currency }}.</CardDescription>
      </CardHeader>
      <CardContent>
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead />
              <TableHead v-for="p in platforms" :key="p.source" class="text-right">
                <span class="mr-1.5 inline-block size-2.5 rounded-full align-middle" :style="{ background: sourceColor[p.source] }" aria-hidden="true" />{{ sourceLabel[p.source] }}
              </TableHead>
              <TableHead class="text-right">All</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            <TableRow v-for="r in rows" :key="r.label">
              <TableCell :title="r.help" :class="{ 'underline decoration-dotted underline-offset-4': r.help }">{{ r.label }}</TableCell>
              <TableCell v-for="p in platforms" :key="p.source" class="text-right tabular-nums">
                {{ r.value(p) }}
                <div v-if="r.sub && r.sub(p)" class="text-xs text-muted-foreground">{{ r.sub(p) }}</div>
              </TableCell>
              <TableCell class="text-right font-medium tabular-nums">{{ r.total }}</TableCell>
            </TableRow>
          </TableBody>
        </Table>
      </CardContent>
    </Card>

    <Card>
      <CardHeader>
        <CardTitle>Subscribers by platform over time</CardTitle>
        <CardDescription>At the end of each {{ f.interval }}</CardDescription>
      </CardHeader>
      <CardContent>
        <XyChart type="area" :series="trendSeries" :data="trendRows" :format="count" :format-date="(d) => dateLabel(d, f.interval)" :height="300" />
      </CardContent>
    </Card>
  </div>
</template>
