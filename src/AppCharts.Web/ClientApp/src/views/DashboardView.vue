<script setup>
import { computed } from "vue";
import { api, query } from "@/lib/api";
import { useLoad } from "@/composables/useLoad";
import { useFilters } from "@/stores/filters";
import { count, dateLabel, dateTime, money, sourceColor, sourceLabel, percent, prefs, tzLabel } from "@/lib/format";
import { movementLegend, movementSeries } from "@/lib/metrics";
import FilterBar from "@/components/FilterBar.vue";
import StatTile from "@/components/StatTile.vue";
import MrrBreakdown from "@/components/MrrBreakdown.vue";
import XyChart from "@/components/charts/XyChart.vue";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";

const f = useFilters();
const params = computed(() => ({ mode: f.mode, basis: f.basis, from: f.from(), interval: f.interval }));

const overview = useLoad(() => api(`/api/metrics/overview?${query({ mode: f.mode, basis: f.basis })}`), params);
const mrr = useLoad(() => api(`/api/metrics/series?${query({ ...params.value, metric: "mrr" })}`), params);
const moves = useLoad(() => api(`/api/metrics/movements?${query(params.value)}`), params);
const cancelParams = computed(() => ({ mode: f.mode, basis: f.basis }));
const cancels = useLoad(() => api(`/api/metrics/cancellations?${query(cancelParams.value)}`), cancelParams);

const kpi = computed(() => Object.fromEntries((overview.data.value?.kpis ?? []).map((k) => [k.key, k])));
const currency = computed(() => overview.data.value?.currency ?? prefs.currency);
const m = (v) => money(v, currency.value);
const mc = (v) => money(v, currency.value, { compact: true });
const pending = computed(() => overview.data.value?.pending ?? null);
const storeNames = { stripe: "Stripe", apple: "Apple", google: "Google Play" };
const pendingDetail = computed(() =>
  (pending.value?.sources ?? [])
    .map((s) => `${storeNames[s.source] ?? s.source}: ${count(s.payments)} (${m(s.mrr)} MRR)`)
    .join("\n") + (pending.value?.oldest ? `\nOldest ${dateTime(pending.value.oldest)}` : ""));
const mrrData = computed(() => (mrr.data.value?.[0]?.points ?? []).map((p) => ({ date: p.date, mrr: p.value })));
// The soonest few to end, and how much MRR goes in the next 30 days
const cancelRows = computed(() => (cancels.data.value?.rows ?? []).filter((r) => !r.trial));
const soonest = computed(() => cancelRows.value.slice(0, 5));
const next30 = computed(() => {
  const asOf = cancels.data.value?.asOf;
  if (!asOf) return { count: 0, mrr: 0 };
  const limit = new Date(`${asOf}T00:00:00Z`).getTime() + 30 * 864e5;
  const rows = cancelRows.value.filter((r) => new Date(`${r.ends}T00:00:00Z`).getTime() <= limit);
  return { count: rows.length, mrr: rows.reduce((a, r) => a + r.mrr, 0) };
});
const hasData = computed(() => mrrData.value.some((p) => p.mrr > 0));
</script>

<template>
  <div class="grid gap-6">
    <div class="flex flex-wrap items-end justify-between gap-3">
      <div>
        <h1 class="text-2xl font-semibold">Dashboard</h1>
        <p class="text-sm text-muted-foreground">
          As of {{ overview.data.value?.asOf ?? "…" }} ({{ tzLabel() }}). Last sync {{ dateTime(overview.data.value?.lastSync) }}.
        </p>
        <p v-if="pending" class="text-sm text-muted-foreground" :title="pendingDetail">
          Includes {{ count(pending.payments) }} pending {{ pending.payments === 1 ? "payment" : "payments" }}
          (about {{ m(pending.mrr) }} MRR): your app's backend saw the store's notification, and the store's own data doesn't
          have it yet.
        </p>
      </div>
      <FilterBar />
    </div>

    <p v-if="overview.error.value" class="text-sm text-destructive">{{ overview.error.value }}</p>

    <Card v-if="overview.data.value && !hasData && !mrr.loading.value">
      <CardHeader>
        <CardTitle>No data yet</CardTitle>
        <CardDescription>
          Add a connection to start the first import. A backfill pulls all history, so the first one can take a while.
          <RouterLink to="/connections" class="underline">Go to connections</RouterLink>
        </CardDescription>
      </CardHeader>
    </Card>

    <div class="grid grid-cols-2 gap-3 lg:grid-cols-4">
      <StatTile label="MRR" :value="kpi.mrr?.value ?? 0" :previous="kpi.mrr?.previous" :format="m" hint="vs 30 days ago" />
      <StatTile label="ARR" :value="kpi.arr?.value ?? 0" :previous="kpi.arr?.previous" :format="m" hint="vs 30 days ago" />
      <StatTile label="Customers" :value="kpi.customers?.value ?? 0" :previous="kpi.customers?.previous" :format="count" hint="vs 30 days ago" />
      <StatTile label="ARPA" :value="kpi.arpa?.value ?? 0" :previous="kpi.arpa?.previous" :format="m" hint="vs 30 days ago" />
      <StatTile label="Subscriptions" :value="kpi.subscriptions?.value ?? 0" :previous="kpi.subscriptions?.previous" :format="count" hint="vs 30 days ago" />
      <StatTile label="Trials" :value="kpi.trialing?.value ?? 0" :previous="kpi.trialing?.previous" :format="count" hint="vs 30 days ago" />
      <StatTile label="Customer churn (last month)" :value="kpi.customerChurnRate?.value ?? 0" :previous="kpi.customerChurnRate?.previous" :format="(v) => percent(v)" lower-is-better hint="vs month before" />
      <StatTile label="Net MRR churn (last month)" :value="kpi.netMrrChurnRate?.value ?? 0" :previous="kpi.netMrrChurnRate?.previous" :format="(v) => percent(v)" lower-is-better hint="vs month before" />
    </div>

    <div class="grid gap-4 lg:grid-cols-2">
      <Card>
        <CardHeader>
          <CardTitle><RouterLink to="/mrr" class="hover:underline">MRR</RouterLink></CardTitle>
          <CardDescription>At the end of each {{ f.interval }}</CardDescription>
        </CardHeader>
        <CardContent>
          <XyChart
            :series="[{ key: 'mrr', label: 'MRR', color: 'var(--viz-series-1)' }]"
            :data="mrrData"
            :format="mc" :tooltip-format="m"
            :format-date="(d) => dateLabel(d, f.interval)"
          />
        </CardContent>
      </Card>
      <Card>
        <CardHeader>
          <CardTitle><RouterLink to="/movements" class="hover:underline">MRR movements</RouterLink></CardTitle>
          <CardDescription>Gains above zero, losses below</CardDescription>
        </CardHeader>
        <CardContent>
          <XyChart
            type="bar"
            :series="movementSeries"
            :legend="movementLegend"
            :data="moves.data.value ?? []"
            :format="mc" :tooltip-format="m"
            :format-date="(d) => dateLabel(d, f.interval)"
          />
        </CardContent>
      </Card>
      <MrrBreakdown />
      <Card>
        <CardHeader>
          <CardTitle><RouterLink to="/cancellations" class="hover:underline">Set to cancel</RouterLink></CardTitle>
          <CardDescription>Still paying until their period ends, then churn</CardDescription>
        </CardHeader>
        <CardContent class="grid gap-4">
          <div class="grid grid-cols-3 gap-3">
            <div>
              <div class="text-xs text-muted-foreground">Subscriptions</div>
              <div class="text-xl font-semibold tabular-nums">{{ count(cancels.data.value?.paying) }}</div>
            </div>
            <div>
              <div class="text-xs text-muted-foreground">MRR going</div>
              <div class="text-xl font-semibold tabular-nums">{{ m(cancels.data.value?.mrr) }}</div>
            </div>
            <div>
              <div class="text-xs text-muted-foreground">Next 30 days</div>
              <div class="text-xl font-semibold tabular-nums">{{ m(next30.mrr) }}</div>
              <div class="text-xs text-muted-foreground">{{ count(next30.count) }} ending</div>
            </div>
          </div>
          <div v-if="soonest.length" class="text-sm">
            <div v-for="r in soonest" :key="r.subscriptionId" class="flex items-center gap-2 border-t py-1.5">
              <span class="inline-block size-2 shrink-0 rounded-full" :style="{ background: sourceColor[r.source] }" :title="sourceLabel[r.source]" aria-hidden="true" />
              <RouterLink :to="{ name: 'customer', params: { id: r.customerId } }" class="min-w-0 flex-1 truncate hover:underline">{{ r.customer }}</RouterLink>
              <span class="shrink-0 text-muted-foreground">ends {{ dateLabel(r.ends, "day") }}</span>
              <span class="w-24 shrink-0 text-right tabular-nums">{{ m(r.mrr) }}</span>
            </div>
          </div>
          <p v-else class="text-sm text-muted-foreground">{{ cancels.loading.value ? "Loading…" : "Nobody is set to cancel." }}</p>
          <p class="text-xs text-muted-foreground">
            <template v-if="cancels.data.value?.trials">{{ count(cancels.data.value.trials) }} {{ cancels.data.value.trials === 1 ? "trial" : "trials" }} set to end too. </template>
            <RouterLink to="/cancellations" class="underline">See all</RouterLink>
          </p>
        </CardContent>
      </Card>
    </div>
    <p class="text-xs text-muted-foreground">
      LTV estimate (ARPA ÷ average monthly customer churn, last 3 months): {{ m(kpi.ltv?.value ?? 0) }}.
      Amounts are {{ f.basis === "gross" ? (f.mode === "chartMogul" ? "what customers paid (Apple with GST/VAT, Google and Stripe without, as ChartMogul counts them)" : "what customers paid (Apple and Google with GST/VAT, Stripe without)") : "what reached you after fees" }}, in {{ currency }}.
    </p>
  </div>
</template>
