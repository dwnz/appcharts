<script setup>
import { computed } from "vue";
import { api, query } from "@/lib/api";
import { useLoad } from "@/composables/useLoad";
import { useFilters } from "@/stores/filters";
import { count, money, percent, prefs, sourceColor, sourceLabel } from "@/lib/format";
import { useSort } from "@/lib/sort";
import FilterBar from "@/components/FilterBar.vue";
import SortHead from "@/components/SortHead.vue";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Table, TableBody, TableCell, TableHeader, TableRow } from "@/components/ui/table";

const f = useFilters();
const params = computed(() => ({ mode: f.mode, basis: f.basis }));
const data = useLoad(() => api(`/api/metrics/plans?${query(params.value)}`), params);
const d = computed(() => data.data.value);
const m = (v) => money(v, d.value?.currency ?? prefs.currency);

const units = { day: ["daily", "days"], week: ["weekly", "weeks"], month: ["monthly", "months"], year: ["yearly", "years"] };
function billing(p) {
  const [one, many] = units[p.interval] ?? [p.interval, p.interval];
  return p.intervalCount > 1 ? `every ${p.intervalCount} ${many}` : one;
}
// Rough months per billing period, to sort shortest first
const months = { day: 1 / 30, week: 7 / 30, month: 1, year: 12 };
const name = (p) => p.plan || p.product || "Unnamed plan";
const key = (p) => `${p.source}|${p.product}|${p.plan}|${p.interval}|${p.intervalCount}`;

const rows = computed(() => d.value?.plans ?? []);
const table = useSort(rows, {
  plan: name, source: (p) => sourceLabel[p.source], billing: (p) => (months[p.interval] ?? 0) * p.intervalCount,
  price: (p) => p.price, subscriptions: (p) => p.subscriptions, trialing: (p) => p.trialing, mrr: (p) => p.mrr,
  perSub: (p) => (p.subscriptions ? p.mrrPerSubscription : null), share: (p) => p.share,
}, "plans");
const paying = computed(() => rows.value.filter((p) => p.subscriptions).length);
</script>

<template>
  <div class="grid gap-6">
    <div class="flex flex-wrap items-end justify-between gap-3">
      <div>
        <h1 class="text-2xl font-semibold">Plans</h1>
        <p class="max-w-2xl text-sm text-muted-foreground">
          The plans people are on today: each store product and plan with a paying subscription or a free trial, what it
          adds to MRR, and the price most of them last paid.
        </p>
      </div>
      <FilterBar :show-interval="false" :show-range="false" />
    </div>

    <p v-if="data.error.value" class="text-sm text-destructive">{{ data.error.value }}</p>

    <div class="grid grid-cols-2 gap-3 lg:grid-cols-4">
      <Card class="gap-2 py-4"><CardContent class="px-4">
        <div class="text-sm text-muted-foreground">Plans with subscribers</div>
        <div class="mt-1 text-2xl font-semibold tabular-nums">{{ count(paying) }}</div>
        <div class="mt-1 text-xs text-muted-foreground">{{ count(rows.length - paying) }} more with trials only</div>
      </CardContent></Card>
      <Card class="gap-2 py-4"><CardContent class="px-4">
        <div class="text-sm text-muted-foreground">Paying subscriptions</div>
        <div class="mt-1 text-2xl font-semibold tabular-nums">{{ count(d?.subscriptions) }}</div>
      </CardContent></Card>
      <Card class="gap-2 py-4"><CardContent class="px-4">
        <div class="text-sm text-muted-foreground">On a free trial</div>
        <div class="mt-1 text-2xl font-semibold tabular-nums">{{ count(d?.trialing) }}</div>
      </CardContent></Card>
      <Card class="gap-2 py-4"><CardContent class="px-4">
        <div class="text-sm text-muted-foreground">MRR</div>
        <div class="mt-1 text-2xl font-semibold tabular-nums">{{ m(d?.mrr) }}</div>
      </CardContent></Card>
    </div>

    <Card>
      <CardHeader>
        <CardTitle>All plans</CardTitle>
        <CardDescription>
          Biggest by MRR first. The price is in the currency the customer paid, tax included; MRR is in {{ d?.currency ?? prefs.currency }}.
        </CardDescription>
      </CardHeader>
      <CardContent>
        <div class="max-h-[40rem] overflow-auto">
          <Table>
            <TableHeader>
              <TableRow>
                <SortHead :sort="table.sort" col="plan">Plan</SortHead>
                <SortHead :sort="table.sort" col="source">Source</SortHead>
                <SortHead :sort="table.sort" col="billing">Billing</SortHead>
                <SortHead :sort="table.sort" col="price" class="text-right">Price</SortHead>
                <SortHead :sort="table.sort" col="subscriptions" class="text-right">Paying</SortHead>
                <SortHead :sort="table.sort" col="trialing" class="text-right">Trials</SortHead>
                <SortHead :sort="table.sort" col="mrr" class="text-right">MRR</SortHead>
                <SortHead :sort="table.sort" col="perSub" class="text-right">MRR each</SortHead>
                <SortHead :sort="table.sort" col="share" class="text-right">Share of MRR</SortHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              <TableRow v-if="!table.sorted.value.length">
                <TableCell colspan="9" class="text-muted-foreground">{{ data.loading.value ? "Loading…" : "No subscriptions yet" }}</TableCell>
              </TableRow>
              <TableRow v-for="p in table.sorted.value" :key="key(p)">
                <TableCell class="max-w-72">
                  <div class="truncate font-medium">{{ name(p) }}</div>
                  <div v-if="p.plan && p.product && p.product !== p.plan" class="truncate text-xs text-muted-foreground">{{ p.product }}</div>
                </TableCell>
                <TableCell class="whitespace-nowrap">
                  <span class="mr-1.5 inline-block size-2.5 rounded-full align-middle" :style="{ background: sourceColor[p.source] }" aria-hidden="true" />{{ sourceLabel[p.source] }}
                </TableCell>
                <TableCell class="whitespace-nowrap">{{ billing(p) }}</TableCell>
                <TableCell class="text-right tabular-nums whitespace-nowrap">{{ p.price == null ? "–" : money(p.price, p.priceCurrency) }}</TableCell>
                <TableCell class="text-right tabular-nums">
                  {{ count(p.subscriptions) }}
                  <div v-if="p.setToCancel" class="text-xs text-muted-foreground">{{ count(p.setToCancel) }} set to cancel</div>
                </TableCell>
                <TableCell class="text-right tabular-nums">{{ p.trialing ? count(p.trialing) : "–" }}</TableCell>
                <TableCell class="text-right tabular-nums">{{ m(p.mrr) }}</TableCell>
                <TableCell class="text-right tabular-nums">{{ p.subscriptions ? m(p.mrrPerSubscription) : "–" }}</TableCell>
                <TableCell class="text-right">
                  <div class="flex items-center justify-end gap-2">
                    <div class="h-1.5 w-16 overflow-hidden rounded-full bg-muted" aria-hidden="true">
                      <div class="h-full rounded-full bg-primary" :style="{ width: `${Math.round(p.share * 100)}%` }" />
                    </div>
                    <span class="w-12 tabular-nums">{{ percent(p.share) }}</span>
                  </div>
                </TableCell>
              </TableRow>
            </TableBody>
          </Table>
        </div>
      </CardContent>
    </Card>
  </div>
</template>
