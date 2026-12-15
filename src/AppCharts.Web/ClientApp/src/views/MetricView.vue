<script setup>
import { computed } from "vue";
import { useStorage } from "@vueuse/core";
import { api, query } from "@/lib/api";
import { useLoad } from "@/composables/useLoad";
import { useFilters } from "@/stores/filters";
import { dateLabel, sourceColor, sourceLabel, prefs } from "@/lib/format";
import { formatterFor, metricInfo } from "@/lib/metrics";
import FilterBar from "@/components/FilterBar.vue";
import TrendToggle from "@/components/TrendToggle.vue";
import { fitTrend } from "@/lib/trend";
import XyChart from "@/components/charts/XyChart.vue";
import DataTable from "@/components/charts/DataTable.vue";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Tabs, TabsList, TabsTrigger } from "@/components/ui/tabs";

const props = defineProps({ metric: { type: String, required: true } });
const f = useFilters();
const split = useStorage("appcharts.metric.split", "total");
const info = computed(() => metricInfo[props.metric]);
// ARPA doesn't add up across sources, so it's shown as one line per source rather than a stack
const stackable = computed(() => props.metric !== "arpa");

const params = computed(() => ({
  metric: props.metric, mode: f.mode, basis: f.basis, from: f.from(), interval: f.interval, bySource: split.value === "source",
}));
const series = useLoad(() => api(`/api/metrics/series?${query(params.value)}`), params);

const fmt = computed(() => formatterFor(props.metric));
const fmtCompact = computed(() => formatterFor(props.metric, prefs.currency, true));

const chartSeries = computed(() => {
  const s = series.data.value ?? [];
  if (split.value !== "source") return [{ key: "total", label: info.value.title, color: "var(--viz-series-1)" }];
  // Fixed order and colour per source, whatever's present
  return ["stripe", "apple", "google"]
    .filter((k) => s.some((x) => x.source === k))
    .map((k) => ({ key: k, label: sourceLabel[k], color: sourceColor[k] }));
});

const rows = computed(() => {
  const s = series.data.value ?? [];
  if (!s.length) return [];
  return s[0].points.map((p, i) => {
    const row = { date: p.date };
    if (split.value !== "source") row.total = p.value;
    else for (const x of s) row[x.source] = x.points[i]?.value ?? 0;
    return row;
  });
});

// How fast the total is moving along the trend: per interval, and as a share of where the trend is now
const trendSummary = computed(() => {
  if (!f.trend || (split.value === "source" && !stackable.value)) return null;
  const totals = rows.value.map((r) => chartSeries.value.reduce((a, s) => a + (r[s.key] ?? 0), 0));
  const fit = fitTrend(totals);
  if (!fit) return null;
  const now = fit.at(totals.length - 1);
  const sign = fit.slope > 0 ? "+" : fit.slope < 0 ? "−" : "";
  const share = now > 0 ? ` (${sign}${Math.abs((fit.slope / now) * 100).toFixed(1)}%)` : "";
  return `${sign}${fmt.value(Math.abs(fit.slope))} a ${f.interval}${share}`;
});

const columns = computed(() => [
  { key: "date", label: "Date", format: (d) => dateLabel(d, f.interval) },
  ...chartSeries.value.map((s) => ({ key: s.key, label: s.label, format: fmt.value, align: "right" })),
]);
</script>

<template>
  <div class="grid gap-6">
    <div class="flex flex-wrap items-end justify-between gap-3">
      <div>
        <h1 class="text-2xl font-semibold">{{ info.title }}</h1>
        <p class="text-sm text-muted-foreground">{{ info.description }}</p>
        <p v-if="trendSummary" class="text-sm text-muted-foreground" title="The trend line's slope over the range shown, and that as a share of where the line ends">
          Trend over this range: <span class="font-medium text-foreground">{{ trendSummary }}</span>
        </p>
      </div>
      <FilterBar>
        <TrendToggle />
        <Tabs v-model="split">
          <TabsList>
            <TabsTrigger value="total">Total</TabsTrigger>
            <TabsTrigger value="source">By source</TabsTrigger>
          </TabsList>
        </Tabs>
      </FilterBar>
    </div>
    <p v-if="series.error.value" class="text-sm text-destructive">{{ series.error.value }}</p>
    <Card>
      <CardContent>
        <XyChart
          :type="split === 'source' && stackable ? 'area' : 'line'"
          :series="chartSeries"
          :data="rows"
          :format="fmtCompact"
          :tooltip-format="fmt"
          :format-date="(d) => dateLabel(d, f.interval)"
          :height="340"
          :trend="f.trend"
        />
      </CardContent>
    </Card>
    <Card>
      <CardHeader><CardTitle class="text-base">Table</CardTitle></CardHeader>
      <CardContent><DataTable :columns="columns" :rows="[...rows].reverse()" /></CardContent>
    </Card>
  </div>
</template>
