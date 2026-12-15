<script setup>
import { computed, ref } from "vue";
import { api } from "@/lib/api";
import { useLoad } from "@/composables/useLoad";
import { dateLabel, money, percent, sourceColor, sourceLabel, prefs } from "@/lib/format";
import { useSessionStorage, useStorage } from "@vueuse/core";
import { useSort } from "@/lib/sort";
import SortHead from "@/components/SortHead.vue";
import XyChart from "@/components/charts/XyChart.vue";
import { Badge } from "@/components/ui/badge";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Table, TableBody, TableCell, TableHeader, TableRow } from "@/components/ui/table";
import { Tabs, TabsList, TabsTrigger } from "@/components/ui/tabs";

const data = useLoad(() => api("/api/payouts?months=12"), ref(0));
const payouts = computed(() => data.data.value?.payouts ?? []);
const currency = computed(() => data.data.value?.currency ?? prefs.currency);
const m = (v) => money(v, currency.value);
const mc = (v) => money(v, currency.value, { compact: true });
const day = (iso) => new Date(`${iso}T00:00:00`).toLocaleDateString(undefined, { weekday: "short", day: "numeric", month: "short", year: "numeric" });
const short = (iso) => new Date(`${iso}T00:00:00`).toLocaleDateString(undefined, { day: "numeric", month: "short" });
const sources = computed(() => ["stripe", "apple", "google"].filter((s) => payouts.value.some((p) => p.source === s)));

// The next payout per platform; Stripe's daily payouts are summed over the next 7 days
const next = computed(() =>
  sources.value.map((s) => {
    const upcoming = payouts.value.filter((p) => p.source === s && p.status !== "paid");
    if (s === "stripe") {
      const week = upcoming.filter((p) => (new Date(`${p.expectedDate}T00:00:00`) - new Date()) / 864e5 < 7);
      return {
        source: s, title: "Next 7 days", when: week.length ? `${short(week[0].expectedDate)} to ${short(week.at(-1).expectedDate)}` : "",
        total: week.reduce((a, p) => a + p.total, 0), earned: week.reduce((a, p) => a + p.earned, 0),
        expected: week.reduce((a, p) => a + p.expected, 0), note: "Paid out daily, as each payment becomes available",
      };
    }
    const p = upcoming[0];
    return p && {
      source: s, title: p.label, when: day(p.expectedDate), total: p.total, earned: p.earned, expected: p.expected,
      note: p.status === "accruing" ? `Period runs to ${short(p.periodEnd)}` : "Period closed",
    };
  }).filter(Boolean));

// Payouts by the month they arrive
const monthly = computed(() => {
  const rows = new Map();
  for (const p of payouts.value) {
    const key = `${p.expectedDate.slice(0, 7)}-01`;
    if (!rows.has(key)) rows.set(key, { date: key, stripe: 0, apple: 0, google: 0 });
    rows.get(key)[p.source] += p.total;
  }
  return [...rows.values()].sort((a, b) => a.date.localeCompare(b.date));
});
const series = computed(() => sources.value.map((s) => ({ key: s, label: sourceLabel[s], color: sourceColor[s] })));

// How you view it is kept between visits; the platform picked only until the tab closes
const view = useStorage("appcharts.payouts.view", "upcoming");
const platform = useSessionStorage("appcharts.payouts.platform", "all");
const rows = computed(() => {
  let list = payouts.value.filter((p) => (view.value === "upcoming" ? p.status !== "paid" : p.status === "paid"));
  if (platform.value !== "all") list = list.filter((p) => p.source === platform.value);
  return view.value === "upcoming" ? list : [...list].reverse();
});
const table = useSort(rows, {
  expected: (p) => p.expectedDate, platform: (p) => sourceLabel[p.source], for: (p) => p.periodStart, earned: (p) => p.earned,
  renewals: (p) => p.expected, payout: (p) => p.total, status: (p) => statusLabel(p),
}, "payouts");
const statusLabel = (p) =>
  p.status === "paid" ? "Should have arrived"
  : p.source === "stripe" ? (p.status === "due" ? "Held by Stripe" : "Renewals due")
  : p.status === "due" ? "Period closed" : "Still earning";
const plural = (n, word) => `${n} ${word}${n === 1 ? "" : "s"}`;
const monthName = (iso) => new Date(`${iso}T00:00:00`).toLocaleDateString(undefined, { month: "long" });
const chartNote = computed(() => {
  const today = data.data.value?.today;
  const last = monthly.value.at(-1)?.date;
  if (!today || !last) return "";
  return `Bars from ${monthName(today)} on are predictions. ${monthName(last)} only has the payouts predicted so far.`;
});
const rateText = computed(() =>
  Object.entries(data.data.value?.renewalRates ?? {})
    .map(([k, v]) => { const [s, plan] = k.split(":"); return `${sourceLabel[s]} ${plan === "annual" ? "annual" : "monthly"} ${percent(v, 0)}`; })
    .join(", "));
</script>

<template>
  <div class="grid gap-6">
    <div>
      <h1 class="text-2xl font-semibold">Payouts</h1>
      <p class="text-sm text-muted-foreground">
        Predicted payouts from each store, net of fees, in {{ currency }}. Store exchange rates differ a little from ours, so bank amounts will too.
      </p>
    </div>
    <p v-if="data.error.value" class="text-sm text-destructive">{{ data.error.value }}</p>

    <div class="grid gap-3 md:grid-cols-3">
      <Card v-for="n in next" :key="n.source" class="gap-2 py-4">
        <CardContent class="px-4">
          <div class="flex items-center gap-2 text-sm text-muted-foreground">
            <span class="inline-block size-2.5 rounded-full" :style="{ background: sourceColor[n.source] }" aria-hidden="true" />
            {{ sourceLabel[n.source] }} · {{ n.title }}
          </div>
          <div class="mt-1 text-2xl font-semibold tabular-nums">{{ m(n.total) }}</div>
          <div class="text-sm">{{ n.when }}</div>
          <div class="mt-1 text-xs text-muted-foreground">
            {{ m(n.earned) }} earned<template v-if="n.expected"> + {{ m(n.expected) }} expected renewals</template>. {{ n.note }}.
          </div>
        </CardContent>
      </Card>
    </div>

    <Card>
      <CardHeader>
        <CardTitle>Payouts by month</CardTitle>
        <CardDescription>By the month each payout arrives. {{ chartNote }}</CardDescription>
      </CardHeader>
      <CardContent>
        <XyChart type="bar" :series="series" :data="monthly" :format="mc" :tooltip-format="m" :format-date="(d) => dateLabel(d, 'month')" />
      </CardContent>
    </Card>

    <Card>
      <CardHeader class="flex flex-row flex-wrap items-start justify-between gap-3">
        <div class="grid gap-1.5">
          <CardTitle>{{ view === "upcoming" ? "Upcoming payouts" : "Past payouts" }}</CardTitle>
          <CardDescription>
            {{ view === "upcoming" ? "Earned so far, plus renewals still due before the period ends." : "What should have arrived: check these against the bank." }}
          </CardDescription>
        </div>
        <div class="flex flex-wrap gap-2">
          <Tabs v-model="platform">
            <TabsList>
              <TabsTrigger value="all">All</TabsTrigger>
              <TabsTrigger v-for="s in sources" :key="s" :value="s">{{ sourceLabel[s] }}</TabsTrigger>
            </TabsList>
          </Tabs>
          <Tabs v-model="view">
            <TabsList>
              <TabsTrigger value="upcoming">Upcoming</TabsTrigger>
              <TabsTrigger value="past">Past</TabsTrigger>
            </TabsList>
          </Tabs>
        </div>
      </CardHeader>
      <CardContent>
        <div class="max-h-[32rem] overflow-auto">
          <Table>
            <TableHeader>
              <TableRow>
                <SortHead :sort="table.sort" col="expected">Expected</SortHead>
                <SortHead :sort="table.sort" col="platform">Platform</SortHead>
                <SortHead :sort="table.sort" col="for">For</SortHead>
                <SortHead :sort="table.sort" col="earned" class="text-right">Earned</SortHead>
                <SortHead v-if="view === 'upcoming'" :sort="table.sort" col="renewals" class="text-right">Expected renewals</SortHead>
                <SortHead :sort="table.sort" col="payout" class="text-right">Payout</SortHead>
                <SortHead :sort="table.sort" col="status">Status</SortHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              <TableRow v-if="!rows.length"><TableCell colspan="7" class="text-muted-foreground">{{ data.loading.value ? "Loading…" : "None" }}</TableCell></TableRow>
              <TableRow v-for="p in table.sorted.value" :key="`${p.source}${p.periodStart}`">
                <TableCell class="whitespace-nowrap">{{ day(p.expectedDate) }}</TableCell>
                <TableCell class="whitespace-nowrap">
                  <span class="mr-1.5 inline-block size-2.5 rounded-full align-middle" :style="{ background: sourceColor[p.source] }" aria-hidden="true" />{{ sourceLabel[p.source] }}
                </TableCell>
                <TableCell>
                  {{ p.label }}
                  <div v-if="p.source !== 'stripe'" class="text-xs text-muted-foreground">{{ short(p.periodStart) }} to {{ short(p.periodEnd) }}</div>
                </TableCell>
                <TableCell class="text-right tabular-nums">{{ m(p.earned) }}<div class="text-xs text-muted-foreground">{{ plural(p.transactions, "transaction") }}</div></TableCell>
                <TableCell v-if="view === 'upcoming'" class="text-right tabular-nums">
                  <template v-if="p.expectedRenewals">{{ m(p.expected) }}<div class="text-xs text-muted-foreground">{{ p.expectedRenewals }} due</div></template>
                  <span v-else class="text-muted-foreground">–</span>
                </TableCell>
                <TableCell class="text-right font-medium tabular-nums">
                  {{ m(p.total) }}
                  <div v-if="p.netEstimated" class="text-xs font-normal text-muted-foreground" title="Part of the net is estimated: Apple from its payout ratio, Google before its earnings report">estimated net</div>
                </TableCell>
                <TableCell><Badge :variant="p.status === 'paid' ? 'secondary' : 'outline'">{{ statusLabel(p) }}</Badge></TableCell>
              </TableRow>
            </TableBody>
          </Table>
        </div>
      </CardContent>
    </Card>

    <div class="grid gap-1 text-xs text-muted-foreground">
      <p><strong class="font-medium text-foreground">How these are worked out.</strong>
        Apple pays each Apple fiscal month (4 or 5 weeks, Sunday to Saturday) about 33 days after it ends, and always within 45.
        Google pays each calendar month's earnings around the 15th of the next month; it can take a few days to reach the bank.
        Stripe is assumed to pay out daily, as each payment becomes available (Stripe's default schedule).
        Store months are in Pacific Time.</p>
      <p>Expected renewals are each live subscription's next renewal before the period ends, at its last net amount, times the share of
        renewals that went through over the past year<template v-if="rateText">: {{ rateText }}</template>. Trials converting aren't counted.</p>
      <p v-if="data.data.value?.missingFx">{{ data.data.value.missingFx }} transactions have no exchange rate yet and aren't included.</p>
    </div>
  </div>
</template>
