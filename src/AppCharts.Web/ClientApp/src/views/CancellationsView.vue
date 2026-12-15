<script setup>
import { computed, nextTick, watch } from "vue";
import { useRoute } from "vue-router";
import { useSessionStorage } from "@vueuse/core";
import { api, query } from "@/lib/api";
import { useLoad } from "@/composables/useLoad";
import { useFilters } from "@/stores/filters";
import { count, dateLabel, dateOnly, money, prefs, sourceColor, sourceLabel, userUrl } from "@/lib/format";
import { useSort } from "@/lib/sort";
import FilterBar from "@/components/FilterBar.vue";
import SortHead from "@/components/SortHead.vue";
import { Badge } from "@/components/ui/badge";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Table, TableBody, TableCell, TableHeader, TableRow } from "@/components/ui/table";
import { Tabs, TabsList, TabsTrigger } from "@/components/ui/tabs";

const f = useFilters();
const params = computed(() => ({ mode: f.mode, basis: f.basis }));
const data = useLoad(() => api(`/api/metrics/cancellations?${query(params.value)}`), params);
const d = computed(() => data.data.value);
const m = (v) => money(v, d.value?.currency ?? prefs.currency);

// Kept through a refresh, until the tab closes
const show = useSessionStorage("appcharts.cancellations.show", "all");
const all = computed(() => d.value?.rows ?? []);
const filtered = computed(() => all.value.filter((r) => (show.value === "all" ? true : show.value === "trials" ? r.trial : !r.trial && r.source === show.value)));
const payingSources = computed(() => ["stripe", "apple", "google"].filter((s) => all.value.some((r) => !r.trial && r.source === s)));
const table = useSort(filtered, {
  customer: (r) => r.customer, source: (r) => sourceLabel[r.source], plan: (r) => r.plan, turnedOff: (r) => r.cancelRequested,
  ends: (r) => r.ends, mrr: (r) => r.mrr,
}, "cancellations");

// Paying subscriptions ending in the next week and the next 30 days
const daysUntil = (iso) => Math.round((new Date(`${iso}T00:00:00Z`) - new Date(`${d.value.asOf}T00:00:00Z`)) / 864e5);
const within = (days) => {
  const rows = all.value.filter((r) => !r.trial && daysUntil(r.ends) <= days);
  return { count: rows.length, mrr: rows.reduce((a, r) => a + r.mrr, 0) };
};
const week = computed(() => (d.value ? within(7) : null));
const month = computed(() => (d.value ? within(30) : null));
// Renewals that failed and are still being retried
const retryData = useLoad(() => api(`/api/metrics/retrying?${query(params.value)}`), params);
const r = computed(() => retryData.data.value);
const retryRows = computed(() => r.value?.rows ?? []);
const retrying = useSort(retryRows, {
  customer: (x) => x.customer, source: (x) => sourceLabel[x.source], plan: (x) => x.plan, failed: (x) => x.failedSince,
  paidThrough: (x) => x.paidThrough, mrr: (x) => x.mrr, churn: (x) => (x.inChurn ? 1 : 0),
}, "retrying");
// A link to #retrying lands on that section once the tables above have loaded and taken their height
const route = useRoute();
watch(() => [route.hash, data.loading.value, retryData.loading.value], async ([hash, a, b]) => {
  if (hash !== "#retrying" || a || b) return;
  await nextTick();
  document.getElementById("retrying")?.scrollIntoView({ block: "start" });
}, { immediate: true });

const daysAgo = (iso) => {
  const n = Math.round((new Date(`${d.value?.asOf ?? r.value?.asOf}T00:00:00Z`) - new Date(`${iso}T00:00:00Z`)) / 864e5);
  return n <= 0 ? "today" : n === 1 ? "yesterday" : `${n} days ago`;
};

const inDays = (iso) => {
  const n = daysUntil(iso);
  return n <= 0 ? "today" : n === 1 ? "tomorrow" : `in ${n} days`;
};
</script>

<template>
  <div class="grid gap-6">
    <div class="flex flex-wrap items-end justify-between gap-3">
      <div>
        <h1 class="text-2xl font-semibold">Cancellations</h1>
        <p class="max-w-2xl text-sm text-muted-foreground">
          Subscriptions set not to renew. They're still paying, and in MRR, until what they paid for runs out; then they
          count as churn. Trials set to end without converting are listed too, and so are renewals that failed and are
          <a href="#retrying" class="underline">being retried</a>.
        </p>
      </div>
      <FilterBar :show-interval="false" :show-range="false" />
    </div>

    <p v-if="data.error.value" class="text-sm text-destructive">{{ data.error.value }}</p>
    <p v-if="d && !d.storesCovered" class="text-sm text-muted-foreground">
      Only Stripe here: Apple and Google say when someone turns off renewal in a store notification, which appcharts reads
      from <RouterLink to="/connections" class="underline">your app's backend feed</RouterLink>.
    </p>

    <div class="grid grid-cols-2 gap-3 lg:grid-cols-4">
      <Card class="gap-2 py-4"><CardContent class="px-4">
        <div class="text-sm text-muted-foreground">Set to cancel</div>
        <div class="mt-1 text-2xl font-semibold tabular-nums">{{ count(d?.paying) }}</div>
        <div class="mt-1 text-xs text-muted-foreground">paying subscriptions</div>
      </CardContent></Card>
      <Card class="gap-2 py-4"><CardContent class="px-4">
        <div class="text-sm text-muted-foreground">MRR going</div>
        <div class="mt-1 text-2xl font-semibold tabular-nums">{{ m(d?.mrr) }}</div>
        <div class="mt-1 text-xs text-muted-foreground">as each one ends</div>
      </CardContent></Card>
      <Card class="gap-2 py-4"><CardContent class="px-4">
        <div class="text-sm text-muted-foreground">Ending in 7 days</div>
        <div class="mt-1 text-2xl font-semibold tabular-nums">{{ count(week?.count) }}</div>
        <div class="mt-1 text-xs text-muted-foreground">{{ m(week?.mrr) }} MRR · 30 days: {{ count(month?.count) }} ({{ m(month?.mrr) }})</div>
      </CardContent></Card>
      <Card class="gap-2 py-4"><CardContent class="px-4">
        <div class="text-sm text-muted-foreground">Trials set to end</div>
        <div class="mt-1 text-2xl font-semibold tabular-nums">{{ count(d?.trials) }}</div>
        <div class="mt-1 text-xs text-muted-foreground">won't convert unless turned back on</div>
      </CardContent></Card>
    </div>

    <Card>
      <CardHeader class="flex flex-wrap items-center justify-between gap-3">
        <div>
          <CardTitle>Set to cancel</CardTitle>
          <CardDescription>Soonest to end first. Someone who turns renewal back on drops off at the next sync.</CardDescription>
        </div>
        <Tabs v-model="show">
          <TabsList>
            <TabsTrigger value="all">All ({{ count(all.length) }})</TabsTrigger>
            <TabsTrigger v-for="s in payingSources" :key="s" :value="s">{{ sourceLabel[s] }}</TabsTrigger>
            <TabsTrigger v-if="d?.trials" value="trials">Trials</TabsTrigger>
          </TabsList>
        </Tabs>
      </CardHeader>
      <CardContent>
        <div class="max-h-[40rem] overflow-auto">
          <Table>
            <TableHeader>
              <TableRow>
                <SortHead :sort="table.sort" col="customer">Customer</SortHead>
                <SortHead :sort="table.sort" col="source">Source</SortHead>
                <SortHead :sort="table.sort" col="plan">Plan</SortHead>
                <SortHead :sort="table.sort" col="turnedOff">Turned off</SortHead>
                <SortHead :sort="table.sort" col="ends">Ends</SortHead>
                <SortHead :sort="table.sort" col="mrr" class="text-right">MRR</SortHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              <TableRow v-if="!table.sorted.value.length">
                <TableCell colspan="6" class="text-muted-foreground">{{ data.loading.value ? "Loading…" : "None" }}</TableCell>
              </TableRow>
              <TableRow v-for="r in table.sorted.value" :key="r.subscriptionId">
                <TableCell class="max-w-72">
                  <RouterLink :to="{ name: 'customer', params: { id: r.customerId } }" class="block truncate font-medium hover:underline">{{ r.customer }}</RouterLink>
                  <div v-if="r.appUserId" class="text-xs text-muted-foreground">
                    user <a v-if="userUrl(r.appUserId)" :href="userUrl(r.appUserId)" target="_blank" rel="noopener" class="hover:underline">{{ r.appUserId }}</a><template v-else>{{ r.appUserId }}</template>
                  </div>
                </TableCell>
                <TableCell class="whitespace-nowrap">
                  <span class="mr-1.5 inline-block size-2.5 rounded-full align-middle" :style="{ background: sourceColor[r.source] }" aria-hidden="true" />{{ sourceLabel[r.source] }}
                </TableCell>
                <TableCell>{{ r.plan || "–" }}<Badge v-if="r.trial" variant="outline" class="ml-1">trial</Badge></TableCell>
                <TableCell class="whitespace-nowrap">{{ dateOnly(r.cancelRequested) }}</TableCell>
                <TableCell class="whitespace-nowrap">
                  {{ dateLabel(r.ends, "day") }}
                  <div class="text-xs text-muted-foreground">{{ inDays(r.ends) }}</div>
                </TableCell>
                <TableCell class="text-right tabular-nums">{{ r.trial ? "–" : m(r.mrr) }}</TableCell>
              </TableRow>
            </TableBody>
          </Table>
        </div>
      </CardContent>
    </Card>

    <Card id="retrying" class="scroll-mt-6">
      <CardHeader>
        <CardTitle>Retrying payment</CardTitle>
        <CardDescription class="max-w-3xl">
          Renewals that failed while the store keeps trying to charge them: Apple's billing retry, Google's grace period and
          account hold, and Stripe's past due.
          <template v-if="r?.kept">
            This app keeps them as subscribers until the store gives up, as ChartMogul does; they churn then.
            <RouterLink to="/settings" class="underline">Settings</RouterLink> changes this.
          </template>
          <template v-else>
            Once their paid period ends they count as churn here, and if the store collects, that churn is undone.
            ChartMogul keeps them as subscribers until the store gives up, which is why its churn is lower until then.
          </template>
        </CardDescription>
      </CardHeader>
      <CardContent class="grid gap-4">
        <p v-if="retryData.error.value" class="text-sm text-destructive">{{ retryData.error.value }}</p>
        <p v-if="r && !r.storesCovered" class="text-sm text-muted-foreground">
          Only Stripe here: Apple and Google say a renewal failed in a store notification, which appcharts reads from
          <RouterLink to="/connections" class="underline">your app's backend feed</RouterLink>.
        </p>
        <div class="grid grid-cols-2 gap-3 lg:grid-cols-4">
          <div>
            <div class="text-sm text-muted-foreground">Being retried</div>
            <div class="mt-1 text-2xl font-semibold tabular-nums">{{ count(r?.count) }}</div>
          </div>
          <div>
            <div class="text-sm text-muted-foreground">Their MRR</div>
            <div class="mt-1 text-2xl font-semibold tabular-nums">{{ m(r?.mrr) }}</div>
          </div>
          <div>
            <div class="text-sm text-muted-foreground">Counted as churn now</div>
            <div class="mt-1 text-2xl font-semibold tabular-nums">{{ count(r?.inChurn) }}</div>
            <div class="mt-1 text-xs text-muted-foreground">{{ m(r?.inChurnMrr) }} MRR, back if they pay</div>
          </div>
          <div>
            <div class="text-sm text-muted-foreground">Still counted</div>
            <div class="mt-1 text-2xl font-semibold tabular-nums">{{ count((r?.count ?? 0) - (r?.inChurn ?? 0)) }}</div>
            <div class="mt-1 text-xs text-muted-foreground">{{ r?.kept ? "until the store gives up" : "paid period not over yet" }}</div>
          </div>
        </div>
        <div class="max-h-[40rem] overflow-auto">
          <Table>
            <TableHeader>
              <TableRow>
                <SortHead :sort="retrying.sort" col="customer">Customer</SortHead>
                <SortHead :sort="retrying.sort" col="source">Source</SortHead>
                <SortHead :sort="retrying.sort" col="plan">Plan</SortHead>
                <SortHead :sort="retrying.sort" col="failed">Failed</SortHead>
                <SortHead :sort="retrying.sort" col="paidThrough">Paid until</SortHead>
                <SortHead :sort="retrying.sort" col="churn">Now</SortHead>
                <SortHead :sort="retrying.sort" col="mrr" class="text-right">MRR</SortHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              <TableRow v-if="!retrying.sorted.value.length">
                <TableCell colspan="7" class="text-muted-foreground">{{ retryData.loading.value ? "Loading…" : "None" }}</TableCell>
              </TableRow>
              <TableRow v-for="x in retrying.sorted.value" :key="x.subscriptionId">
                <TableCell class="max-w-72">
                  <RouterLink :to="{ name: 'customer', params: { id: x.customerId } }" class="block truncate font-medium hover:underline">{{ x.customer }}</RouterLink>
                  <div v-if="x.appUserId" class="text-xs text-muted-foreground">
                    user <a v-if="userUrl(x.appUserId)" :href="userUrl(x.appUserId)" target="_blank" rel="noopener" class="hover:underline">{{ x.appUserId }}</a><template v-else>{{ x.appUserId }}</template>
                  </div>
                </TableCell>
                <TableCell class="whitespace-nowrap">
                  <span class="mr-1.5 inline-block size-2.5 rounded-full align-middle" :style="{ background: sourceColor[x.source] }" aria-hidden="true" />{{ sourceLabel[x.source] }}
                </TableCell>
                <TableCell>{{ x.plan || "–" }}</TableCell>
                <TableCell class="whitespace-nowrap">{{ x.failedSince ? dateOnly(x.failedSince) : "past due" }}</TableCell>
                <TableCell class="whitespace-nowrap">
                  <template v-if="x.paidThrough">
                    {{ dateLabel(x.paidThrough, "day") }}
                    <div class="text-xs text-muted-foreground">{{ x.paidThrough <= r?.asOf ? daysAgo(x.paidThrough) : inDays(x.paidThrough) }}</div>
                  </template>
                  <template v-else>–</template>
                </TableCell>
                <TableCell><Badge :variant="x.inChurn ? 'outline' : 'secondary'">{{ x.inChurn ? "in churn" : "still counted" }}</Badge></TableCell>
                <TableCell class="text-right tabular-nums">{{ m(x.mrr) }}</TableCell>
              </TableRow>
            </TableBody>
          </Table>
        </div>
      </CardContent>
    </Card>
  </div>
</template>
