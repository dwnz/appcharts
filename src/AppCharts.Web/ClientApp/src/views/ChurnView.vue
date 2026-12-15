<script setup>
import { computed } from "vue";
import { api, query } from "@/lib/api";
import { useLoad } from "@/composables/useLoad";
import { useFilters } from "@/stores/filters";
import { count, dateLabel, money, percent } from "@/lib/format";
import FilterBar from "@/components/FilterBar.vue";
import TrendToggle from "@/components/TrendToggle.vue";
import XyChart from "@/components/charts/XyChart.vue";
import DataTable from "@/components/charts/DataTable.vue";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";

const f = useFilters();
const params = computed(() => ({ mode: f.mode, basis: f.basis, from: f.from() }));
const churn = useLoad(() => api(`/api/metrics/churn?${query(params.value)}`), params);
const rows = computed(() => churn.data.value ?? []);
const customerData = computed(() => rows.value.map((r) => ({ date: r.date, rate: r.customerChurnRate ?? 0 })));
const mrrData = computed(() => rows.value.map((r) => ({ date: r.date, rate: r.netMrrChurnRate ?? 0 })));
const pct = (v) => percent(v);
const m = (v) => money(v);

const columns = [
  { key: "date", label: "Month", format: (d) => dateLabel(d, "month") },
  { key: "customersAtStart", label: "Customers at start", format: count, align: "right" },
  { key: "churnedCustomers", label: "Churned", format: count, align: "right" },
  { key: "customerChurnRate", label: "Customer churn", format: pct, align: "right" },
  { key: "mrrAtStart", label: "MRR at start", format: m, align: "right" },
  { key: "churnMrr", label: "Churned MRR", format: m, align: "right" },
  { key: "contractionMrr", label: "Contraction", format: m, align: "right" },
  { key: "expansionMrr", label: "Expansion", format: m, align: "right" },
  { key: "reactivationMrr", label: "Reactivation", format: m, align: "right" },
  { key: "grossMrrChurnRate", label: "Gross MRR churn", format: pct, align: "right" },
  { key: "netMrrChurnRate", label: "Net MRR churn", format: pct, align: "right" },
];
</script>

<template>
  <div class="grid gap-6">
    <div class="flex flex-wrap items-end justify-between gap-3">
      <div>
        <h1 class="text-2xl font-semibold">Churn</h1>
        <p class="text-sm text-muted-foreground">
          Monthly. Customer churn = customers lost ÷ customers at the start of the month. Net MRR churn = (churn +
          contraction − expansion − reactivation) ÷ MRR at the start; it goes negative when growth from existing
          customers outweighs losses.
        </p>
      </div>
      <FilterBar :show-interval="false"><TrendToggle /></FilterBar>
    </div>
    <p v-if="churn.error.value" class="text-sm text-destructive">{{ churn.error.value }}</p>
    <div class="grid gap-4 lg:grid-cols-2">
      <Card>
        <CardHeader><CardTitle class="text-base">Customer churn rate</CardTitle><CardDescription>Per month</CardDescription></CardHeader>
        <CardContent>
          <XyChart :series="[{ key: 'rate', label: 'Customer churn', color: 'var(--viz-series-1)' }]" :data="customerData" :trend="f.trend" :format="pct" :format-date="(d) => dateLabel(d, 'month')" />
        </CardContent>
      </Card>
      <Card>
        <CardHeader><CardTitle class="text-base">Net MRR churn rate</CardTitle><CardDescription>Per month</CardDescription></CardHeader>
        <CardContent>
          <XyChart :series="[{ key: 'rate', label: 'Net MRR churn', color: 'var(--viz-series-1)' }]" :data="mrrData" :trend="f.trend" :format="pct" :format-date="(d) => dateLabel(d, 'month')" />
        </CardContent>
      </Card>
    </div>
    <Card>
      <CardHeader><CardTitle class="text-base">Table</CardTitle></CardHeader>
      <CardContent><DataTable :columns="columns" :rows="[...rows].reverse()" /></CardContent>
    </Card>
  </div>
</template>
