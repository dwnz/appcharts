<script setup>
import { computed } from "vue";
import { api, query } from "@/lib/api";
import { useLoad } from "@/composables/useLoad";
import { useFilters } from "@/stores/filters";
import { count, dateLabel, money, prefs } from "@/lib/format";
import { movementLegend, movementSeries } from "@/lib/metrics";
import FilterBar from "@/components/FilterBar.vue";
import XyChart from "@/components/charts/XyChart.vue";
import DataTable from "@/components/charts/DataTable.vue";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";

const f = useFilters();
const params = computed(() => ({ mode: f.mode, basis: f.basis, from: f.from(), interval: f.interval }));
const moves = useLoad(() => api(`/api/metrics/movements?${query(params.value)}`), params);
const m = (v) => money(v);
const mc = (v) => money(v, prefs.currency, { compact: true });

const columns = [
  { key: "date", label: "Date", format: (d) => dateLabel(d, f.interval) },
  { key: "new", label: "New", format: m, align: "right" },
  { key: "expansion", label: "Expansion", format: m, align: "right" },
  { key: "reactivation", label: "Reactivation", format: m, align: "right" },
  { key: "contraction", label: "Contraction", format: m, align: "right" },
  { key: "churn", label: "Churn", format: m, align: "right" },
  { key: "fx", label: "Exchange rates and fees", format: m, align: "right" },
  { key: "net", label: "Net change", format: m, align: "right" },
  { key: "newCustomers", label: "New customers", format: count, align: "right" },
  { key: "churnedCustomers", label: "Churned customers", format: count, align: "right" },
];
</script>

<template>
  <div class="grid gap-6">
    <div class="flex flex-wrap items-end justify-between gap-3">
      <div>
        <h1 class="text-2xl font-semibold">MRR movements</h1>
        <p class="text-sm text-muted-foreground">
          How MRR changed: new customers, upgrades (expansion), downgrades (contraction), cancellations (churn) and
          returning customers (reactivation). Exchange-rate moves are only in the table.
        </p>
      </div>
      <FilterBar />
    </div>
    <p v-if="moves.error.value" class="text-sm text-destructive">{{ moves.error.value }}</p>
    <Card>
      <CardContent>
        <XyChart type="bar" :series="movementSeries"
            :legend="movementLegend" :data="moves.data.value ?? []" :format="mc" :tooltip-format="m" :format-date="(d) => dateLabel(d, f.interval)" :height="340" />
      </CardContent>
    </Card>
    <Card>
      <CardHeader><CardTitle class="text-base">Table</CardTitle></CardHeader>
      <CardContent><DataTable :columns="columns" :rows="[...(moves.data.value ?? [])].reverse()" /></CardContent>
    </Card>
  </div>
</template>
