<script setup>
// MRR movements in a period by kind, with cancellations still to come (like ChartMogul's MRR Breakdown)
import { computed, ref } from "vue";
import { api, query } from "@/lib/api";
import { useLoad } from "@/composables/useLoad";
import { useFilters } from "@/stores/filters";
import { count, money, sourceLabel, prefs } from "@/lib/format";
import { useSessionStorage, useStorage } from "@vueuse/core";
import { useSort } from "@/lib/sort";
import SortHead from "@/components/SortHead.vue";
import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogDescription, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";

const f = useFilters();
// How you view it is kept between visits; the store picked only until the tab closes
const period = useStorage("appcharts.breakdown.period", "thisMonth");
const scale = useStorage("appcharts.breakdown.scale", "mrr");
const source = useSessionStorage("appcharts.breakdown.source", "all");
const params = computed(() => ({
  mode: f.mode, basis: f.basis, period: period.value, ...(source.value === "all" ? {} : { source: source.value }),
}));
const data = useLoad(() => api(`/api/metrics/breakdown?${query(params.value)}`), params);

const rows = [
  { type: "New", label: "New business", color: "var(--viz-new)", help: "Customers who started paying" },
  { type: "Expansion", label: "Expansion", color: "var(--viz-expansion)", help: "Customers who moved to a higher price" },
  { type: "Contraction", label: "Contraction", color: "var(--viz-contraction)", help: "Customers who moved to a lower price" },
  { type: "Churn", label: "Churn", color: "var(--viz-churn)", help: "Customers who stopped paying" },
  { type: "Reactivation", label: "Reactivation", color: "var(--viz-reactivation)", help: "Churned customers who came back" },
];
const factor = computed(() => (scale.value === "arr" ? 12 : 1));
const m = (v) => money((v ?? 0) * factor.value, data.data.value?.currency ?? prefs.currency);
const line = (type) => data.data.value?.lines.find((l) => l.type === type) ?? { customers: 0, amount: 0 };
// The customers behind a line
const shown = ref(null);
const detail = ref({ rows: [], loading: false, error: "" });
async function openLine(r) {
  shown.value = r;
  detail.value = { rows: [], loading: true, error: "" };
  try {
    const rows = await api(`/api/metrics/breakdown/customers?${query({ ...params.value, type: r.type })}`);
    detail.value = { rows, loading: false, error: "" };
  } catch (e) {
    detail.value = { rows: [], loading: false, error: e.message };
  }
}
const pairLabel = computed(() => (shown.value?.type === "Reactivation" ? "Last churned" : shown.value?.type === "Churn" ? "Came back" : null));
const table = useSort(() => detail.value.rows, {
  date: (x) => x.date, customer: (x) => x.label, source: (x) => sourceLabel[x.source], amount: (x) => x.amount, previous: (x) => x.gapDays,
}, "breakdown");
const shortGaps = computed(() => detail.value.rows.filter((x) => x.gapDays !== null && x.gapDays <= 7).length);
const day = (iso) => new Date(`${iso}T00:00:00`).toLocaleDateString(undefined, { day: "numeric", month: "short", year: "numeric" });
function downloadCsv() {
  const esc = (v) => (v === null || v === undefined ? "" : /[",\n]/.test(String(v)) ? `"${String(v).replaceAll('"', '""')}"` : String(v));
  const lines = [["date", "customer", "key", "source", "amount", "previous", "gap_days"].join(",")];
  for (const x of detail.value.rows) {
    lines.push([x.date, x.label, x.customerKey, x.source, (x.amount / 100).toFixed(2), x.previous, x.gapDays].map(esc).join(","));
  }
  const a = document.createElement("a");
  a.href = URL.createObjectURL(new Blob([lines.join("\n")], { type: "text/csv" }));
  a.download = `${shown.value.type.toLowerCase()}-${data.data.value.from}-${data.data.value.to}.csv`;
  a.click();
  URL.revokeObjectURL(a.href);
}

const range = computed(() => {
  const d = data.data.value;
  if (!d) return "";
  const fmt = (iso) => new Date(`${iso}T00:00:00`).toLocaleDateString(undefined, { day: "numeric", month: "short", year: "numeric" });
  return `${fmt(d.from)} to ${fmt(d.to)}`;
});
</script>

<template>
  <Card>
    <CardHeader class="flex flex-row flex-wrap items-start justify-between gap-3">
      <div class="grid gap-1.5">
        <CardTitle><RouterLink to="/movements" class="hover:underline">{{ scale === "arr" ? "ARR" : "MRR" }} breakdown</RouterLink></CardTitle>
        <CardDescription>{{ range }}</CardDescription>
      </div>
      <div class="flex flex-wrap gap-2">
        <Select v-model="source">
          <SelectTrigger class="w-32" aria-label="Source"><SelectValue /></SelectTrigger>
          <SelectContent>
            <SelectItem value="all">All sources</SelectItem>
            <SelectItem value="stripe">Stripe</SelectItem>
            <SelectItem value="apple">Apple</SelectItem>
            <SelectItem value="google">Google Play</SelectItem>
          </SelectContent>
        </Select>
        <Select v-model="scale">
          <SelectTrigger class="w-24" aria-label="MRR or ARR"><SelectValue /></SelectTrigger>
          <SelectContent>
            <SelectItem value="mrr">MRR</SelectItem>
            <SelectItem value="arr">ARR</SelectItem>
          </SelectContent>
        </Select>
        <Select v-model="period">
          <SelectTrigger class="w-36" aria-label="Period"><SelectValue /></SelectTrigger>
          <SelectContent>
            <SelectItem value="thisMonth">This month</SelectItem>
            <SelectItem value="lastMonth">Last month</SelectItem>
            <SelectItem value="last30Days">Last 30 days</SelectItem>
            <SelectItem value="thisYear">This year</SelectItem>
            <SelectItem value="lastYear">Last year</SelectItem>
          </SelectContent>
        </Select>
      </div>
    </CardHeader>
    <CardContent>
      <p v-if="data.error.value" class="text-sm text-destructive">{{ data.error.value }}</p>
      <table class="w-full text-sm tabular-nums" :class="{ 'opacity-60': data.loading.value }">
        <thead class="sr-only">
          <tr><th>Customers</th><th>Movement</th><th>Amount</th></tr>
        </thead>
        <tbody>
          <tr v-for="r in rows" :key="r.type" :title="`${r.help}. Click for the customers.`"
              class="cursor-pointer hover:bg-muted/50" tabindex="0" @click="openLine(r)" @keydown.enter="openLine(r)">
            <td class="w-14 py-2 text-muted-foreground">{{ count(line(r.type).customers) }}</td>
            <td class="py-2">
              <span class="mr-2 inline-block size-2.5 rounded-full align-middle" :style="{ background: r.color }" aria-hidden="true" />
              <span class="underline decoration-dotted underline-offset-4">{{ r.label }}</span>
            </td>
            <td class="py-2 text-right">{{ m(line(r.type).amount) }}</td>
          </tr>
          <tr title="Same subscriptions and prices, different value: exchange rates (and fees, for net). Click for the customers."
              class="cursor-pointer hover:bg-muted/50" tabindex="0"
              @click="openLine({ type: 'Fx', label: 'Exchange rates and fees' })" @keydown.enter="openLine({ type: 'Fx', label: 'Exchange rates and fees' })">
            <td />
            <td class="py-2 pl-[1.125rem]"><span class="underline decoration-dotted underline-offset-4">Exchange rates and fees</span></td>
            <td class="py-2 text-right">{{ m(line("Fx").amount) }}</td>
          </tr>
          <tr class="border-t font-semibold">
            <td />
            <td class="py-2 pl-[1.125rem]">Net {{ scale === "arr" ? "ARR" : "MRR" }} change</td>
            <td class="py-2 text-right">{{ m(data.data.value?.net) }}</td>
          </tr>
          <tr title="Subscriptions still paying that are set to cancel at the end of a billing period before this period ends. Apple and Google come from your app's backend feed.">
            <td class="py-2 text-muted-foreground">{{ count(data.data.value?.scheduledCount) }}</td>
            <td class="py-2 pl-[1.125rem]"><RouterLink to="/cancellations" class="underline decoration-dotted underline-offset-4">Scheduled cancellations</RouterLink></td>
            <td class="py-2 text-right">{{ m(data.data.value?.scheduled) }}</td>
          </tr>
          <tr v-if="data.data.value?.retryingCount" :title="data.data.value.retryingKept
            ? 'Renewals that failed while the store (or Stripe) keeps trying to charge them. They stay counted as subscribers until the store gives up (set in Settings), as ChartMogul counts them.'
            : 'Renewals that failed while the store (or Stripe) keeps trying to charge them. Once their paid period ends they count as churn; if the store collects, that churn is undone. ChartMogul keeps them as subscribers until the store gives up, so its churn is lower until then.'">
            <td class="py-2 align-top text-muted-foreground">{{ count(data.data.value.retryingCount) }}</td>
            <td class="py-2 pl-[1.125rem]">
              <RouterLink to="/cancellations#retrying" class="underline decoration-dotted underline-offset-4">Retrying payment</RouterLink>
              <div v-if="data.data.value.retryingInChurn" class="text-xs text-muted-foreground">
                {{ count(data.data.value.retryingInChurn) }} of them ({{ m(data.data.value.retryingInChurnMrr) }}) in churn above
              </div>
            </td>
            <td class="py-2 text-right align-top">{{ m(data.data.value.retrying) }}</td>
          </tr>
        </tbody>
      </table>
    </CardContent>
  </Card>

  <Dialog :open="shown !== null" @update:open="(v) => !v && (shown = null)">
    <DialogContent class="sm:max-w-3xl">
      <DialogHeader>
        <DialogTitle>{{ shown?.label }}: {{ count(detail.rows.length) }} movements</DialogTitle>
        <DialogDescription>
          {{ range }}{{ source === "all" ? "" : `, ${sourceLabel[source]}` }}.
          <template v-if="pairLabel && shortGaps">
            {{ shortGaps }} {{ shown.type === "Churn" ? "came back" : "had churned" }} within a week: usually a renewal that went
            through late (a card retry, for example) rather than a real {{ shown.type === "Churn" ? "churn" : "return" }}.
          </template>
        </DialogDescription>
      </DialogHeader>
      <p v-if="detail.error" class="text-sm text-destructive">{{ detail.error }}</p>
      <div class="max-h-[60vh] overflow-auto">
        <Table>
          <TableHeader>
            <TableRow>
              <SortHead :sort="table.sort" col="date">Date</SortHead>
              <SortHead :sort="table.sort" col="customer">Customer</SortHead>
              <SortHead :sort="table.sort" col="source">Source</SortHead>
              <SortHead :sort="table.sort" col="amount" class="text-right">{{ scale === "arr" ? "ARR" : "MRR" }}</SortHead>
              <SortHead v-if="pairLabel" :sort="table.sort" col="previous">{{ pairLabel }}</SortHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            <TableRow v-if="detail.loading"><TableCell colspan="5" class="text-muted-foreground">Loading…</TableCell></TableRow>
            <TableRow v-for="x in table.sorted.value" :key="`${x.date}${x.customerKey}`">
              <TableCell class="whitespace-nowrap">{{ day(x.date) }}</TableCell>
              <TableCell class="max-w-64 truncate">
                <RouterLink v-if="x.customerId" :to="{ name: 'customer', params: { id: x.customerId } }" class="hover:underline">{{ x.label }}</RouterLink>
                <template v-else>{{ x.label }}</template>
              </TableCell>
              <TableCell>{{ sourceLabel[x.source] }}</TableCell>
              <TableCell class="text-right tabular-nums">{{ m(x.amount) }}</TableCell>
              <TableCell v-if="pairLabel" class="whitespace-nowrap">
                <template v-if="x.previous">{{ day(x.previous) }} <span class="text-muted-foreground">({{ x.gapDays }} days)</span></template>
                <span v-else class="text-muted-foreground">–</span>
              </TableCell>
            </TableRow>
          </TableBody>
        </Table>
      </div>
      <div class="flex justify-end">
        <Button variant="outline" size="sm" :disabled="!detail.rows.length" @click="downloadCsv">Download CSV</Button>
      </div>
    </DialogContent>
  </Dialog>
</template>
