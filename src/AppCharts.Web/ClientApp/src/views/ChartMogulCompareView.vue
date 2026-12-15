<script setup>
import { computed, ref, watch } from "vue";
import { useStorage } from "@vueuse/core";
import { api, query } from "@/lib/api";
import { count, money } from "@/lib/format";
import { useSort } from "@/lib/sort";
import SortHead from "@/components/SortHead.vue";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { Tabs, TabsList, TabsTrigger } from "@/components/ui/tabs";

// ChartMogul's MRR movements export (Reports → MRR → Export), kept in this browser
const saved = useStorage("appcharts.cmExport", { name: "", csv: "" });
const sources = useStorage("appcharts.cmSources", ["stripe", "apple", "google"]);
const basis = useStorage("appcharts.cmBasis", "gross");
const from = ref("");
const to = ref("");

function parse(csv) {
  const [head, ...lines] = csv.trim().split(/\r?\n/);
  const cols = head.split(",").map((c) => c.trim());
  return lines.filter((l) => l.trim()).map((l) => {
    const v = l.split(",");
    return Object.fromEntries(cols.map((c, i) => [c, c === "date" ? v[i] : Number(v[i])]));
  }).filter((r) => /^\d{4}-\d{2}-\d{2}$/.test(r.date));
}
const cm = computed(() => (saved.value.csv ? parse(saved.value.csv) : []));

// The export's file name carries its range (…-20251213-20261212.csv); otherwise the first row's month
function setRange() {
  const m = saved.value.name.match(/(\d{4})(\d{2})(\d{2})-(\d{4})(\d{2})(\d{2})/);
  if (m) {
    from.value = `${m[1]}-${m[2]}-${m[3]}`;
    to.value = `${m[4]}-${m[5]}-${m[6]}`;
  } else if (cm.value.length) {
    from.value = `${cm.value[0].date.slice(0, 7)}-01`;
    to.value = cm.value.at(-1).date;
  }
}
setRange();

const error = ref("");
async function upload(e) {
  const file = e.target.files?.[0];
  e.target.value = "";
  if (!file) return;
  const csv = await file.text();
  if (!parse(csv).length || !csv.split("\n")[0].includes("new_biz_mrr")) {
    error.value = "That isn't ChartMogul's MRR movements export: it needs date, new_biz_mrr, churn_mrr and mrr columns.";
    return;
  }
  error.value = "";
  saved.value = { name: file.name, csv };
  setRange();
}

const ours = ref([]);
const loading = ref(false);
async function load() {
  if (!from.value) return;
  loading.value = true;
  error.value = "";
  try {
    const q = query({ from: from.value, to: to.value || undefined, mode: "chartMogul", basis: basis.value });
    const s = sources.value.length === 3 ? "" : sources.value.map((x) => `&source=${x}`).join("");
    ours.value = await api(`/api/metrics/monthly?${q}${s}`);
  } catch (e) {
    error.value = e.message;
  } finally {
    loading.value = false;
  }
}
watch([from, to, sources, basis], load, { immediate: true, deep: true });

function toggle(s) {
  sources.value = sources.value.includes(s) ? sources.value.filter((x) => x !== s) : [...sources.value, s];
}

// Lined up by month
const rows = computed(() =>
  cm.value.map((c) => {
    const o = ours.value.find((x) => x.end.slice(0, 7) === c.date.slice(0, 7));
    const cents = (v) => Math.round(v * 100);
    return {
      month: c.date.slice(0, 7), end: c.date,
      mrr: [cents(c.mrr), o?.mrr],
      new: [cents(c.new_biz_mrr), o?.new, c.new_biz_customer_count, o?.newCustomers],
      churn: [cents(c.churn_mrr), o?.churn, c.churn_customer_count, o?.churnCustomers],
      reactivation: [cents(c.reactivation_mrr), o?.reactivation, c.reactivation_customer_count, o?.reactivationCustomers],
      movement: [cents(c.expansion_mrr + c.contraction_mrr), (o?.expansion ?? 0) + (o?.contraction ?? 0), c.expansion_customer_count + c.contraction_customer_count, (o?.expansionCustomers ?? 0) + (o?.contractionCustomers ?? 0)],
      fx: [cents(c.currency_fluctuations_mrr), o?.fx],
    };
  }));

const m = (v) => (v === undefined || v === null ? "–" : money(v));
const diff = (a, b) => (b === undefined || b === null ? null : b - a);
const signed = (v, f) => (v === null ? "" : `${v > 0 ? "+" : v < 0 ? "−" : "±"}${f(Math.abs(v))}`);
const pct = (a, b) => (a && b !== undefined ? `${(((b - a) / Math.abs(a)) * 100).toFixed(1)}%` : "");
// Sorting a pair column orders it by how far apart ChartMogul and appcharts are
const gap = (pair) => { const d = diff(pair[0], pair[1]); return d === null ? null : Math.abs(d); };
const table = useSort(rows, {
  month: (r) => r.month, mrr: (r) => gap(r.mrr), new: (r) => gap(r.new), churn: (r) => gap(r.churn),
  reactivation: (r) => gap(r.reactivation), movement: (r) => gap(r.movement), fx: (r) => gap(r.fx),
}, "chartmogul");
const off = (a, b, tolerance) => b !== undefined && b !== null && Math.abs(b - a) > tolerance;
const latest = computed(() => rows.value.at(-1));
const storeLabel = { stripe: "Stripe", apple: "Apple", google: "Google Play" };
</script>

<template>
  <div class="grid gap-6">
    <div>
      <h1 class="text-2xl font-semibold">Compare with ChartMogul</h1>
      <p class="text-sm text-muted-foreground">
        ChartMogul's MRR movements export, month by month, next to ours under ChartMogul's rules. Filter ChartMogul to the
        same stores before exporting, and pick them here.
      </p>
    </div>

    <Card>
      <CardContent class="flex flex-wrap items-end gap-4">
        <div class="grid gap-1.5">
          <Label>ChartMogul export</Label>
          <label>
            <input type="file" accept=".csv,text/csv" class="sr-only" @change="upload" />
            <Button as="span" variant="outline" size="sm" class="cursor-pointer">{{ saved.name ? "Replace" : "Upload CSV" }}</Button>
          </label>
          <span v-if="saved.name" class="max-w-64 truncate text-xs text-muted-foreground" :title="saved.name">{{ saved.name }}</span>
        </div>
        <div class="grid gap-1.5">
          <Label>Stores in the export</Label>
          <div class="flex gap-1">
            <Button v-for="s in ['stripe', 'apple', 'google']" :key="s" size="sm" :variant="sources.includes(s) ? 'default' : 'outline'"
                :aria-pressed="sources.includes(s)" @click="toggle(s)">{{ storeLabel[s] }}</Button>
          </div>
        </div>
        <div class="grid gap-1.5">
          <Label for="cm-from">From</Label>
          <Input id="cm-from" v-model="from" type="date" class="w-40" />
        </div>
        <div class="grid gap-1.5">
          <Label for="cm-to">To</Label>
          <Input id="cm-to" v-model="to" type="date" class="w-40" />
        </div>
        <Tabs v-model="basis">
          <TabsList>
            <TabsTrigger value="gross">Gross</TabsTrigger>
            <TabsTrigger value="net">Net</TabsTrigger>
          </TabsList>
        </Tabs>
      </CardContent>
    </Card>
    <p v-if="error" class="text-sm text-destructive">{{ error }}</p>

    <div v-if="latest" class="grid gap-3 md:grid-cols-3">
      <Card class="gap-1 py-4"><CardContent class="px-4">
        <div class="text-sm text-muted-foreground">ChartMogul MRR, {{ latest.end }}</div>
        <div class="text-2xl font-semibold tabular-nums">{{ m(latest.mrr[0]) }}</div>
      </CardContent></Card>
      <Card class="gap-1 py-4"><CardContent class="px-4">
        <div class="text-sm text-muted-foreground">Ours</div>
        <div class="text-2xl font-semibold tabular-nums">{{ m(latest.mrr[1]) }}</div>
      </CardContent></Card>
      <Card class="gap-1 py-4"><CardContent class="px-4">
        <div class="text-sm text-muted-foreground">Difference</div>
        <div class="text-2xl font-semibold tabular-nums">{{ signed(diff(latest.mrr[0], latest.mrr[1]), m) }}</div>
        <div class="text-xs text-muted-foreground">{{ pct(latest.mrr[0], latest.mrr[1]) }} of ChartMogul's</div>
      </CardContent></Card>
    </div>

    <Card v-if="rows.length">
      <CardHeader>
        <CardTitle>Month by month</CardTitle>
        <CardDescription>
          Each cell is ChartMogul, then ours. Counts are distinct customers. Rows where we differ by more than a dollar, or a
          customer, are marked. The first and last months cover only the export's dates.
        </CardDescription>
      </CardHeader>
      <CardContent>
        <div class="overflow-x-auto">
          <Table>
            <TableHeader>
              <TableRow>
                <SortHead :sort="table.sort" col="month">Month</SortHead>
                <SortHead :sort="table.sort" col="mrr" class="text-right">MRR at end</SortHead>
                <SortHead :sort="table.sort" col="new" class="text-right">New</SortHead>
                <SortHead :sort="table.sort" col="churn" class="text-right">Churn</SortHead>
                <SortHead :sort="table.sort" col="reactivation" class="text-right">Reactivation</SortHead>
                <SortHead :sort="table.sort" col="movement" class="text-right">Expansion and contraction</SortHead>
                <SortHead :sort="table.sort" col="fx" class="text-right">FX</SortHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              <TableRow v-for="r in table.sorted.value" :key="r.month">
                <TableCell class="whitespace-nowrap">{{ r.month }}</TableCell>
                <TableCell class="text-right tabular-nums" :class="off(r.mrr[0], r.mrr[1], 100) && 'bg-amber-500/10'">
                  {{ m(r.mrr[0]) }} · {{ m(r.mrr[1]) }}
                  <div class="text-xs text-muted-foreground">{{ signed(diff(r.mrr[0], r.mrr[1]), m) }} ({{ pct(r.mrr[0], r.mrr[1]) }})</div>
                </TableCell>
                <TableCell v-for="k in ['new', 'churn', 'reactivation', 'movement']" :key="k" class="text-right tabular-nums"
                    :class="(off(r[k][0], r[k][1], 100) || off(r[k][2], r[k][3], 0)) && 'bg-amber-500/10'">
                  {{ m(r[k][0]) }} · {{ m(r[k][1]) }}
                  <div class="text-xs text-muted-foreground">{{ count(r[k][2]) }} · {{ r[k][3] === undefined ? "–" : count(r[k][3]) }} customers</div>
                </TableCell>
                <TableCell class="text-right tabular-nums">{{ m(r.fx[0]) }} · {{ m(r.fx[1]) }}</TableCell>
              </TableRow>
            </TableBody>
          </Table>
        </div>
        <p class="mt-3 text-xs text-muted-foreground">
          Ours is in our reporting currency, at each payment's date's rate; ChartMogul's in its account currency. As in
          ChartMogul, Apple's gross includes GST/VAT (the store price), and Google's and Stripe's exclude tax. Sorting a
          column orders it by the size of the difference.
        </p>
      </CardContent>
    </Card>
    <p v-else-if="!saved.csv" class="text-sm text-muted-foreground">
      In ChartMogul: Reports → MRR, filter by data source if you like, set the dates, and export. Then upload it here.
    </p>
  </div>
</template>
