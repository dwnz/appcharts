<script setup>
import { computed } from "vue";
import { api } from "@/lib/api";
import { useLoad } from "@/composables/useLoad";
import { dateOnly, money, prefs, sourceLabel, userUrl } from "@/lib/format";
import { useSort } from "@/lib/sort";
import SortHead from "@/components/SortHead.vue";
import { Badge } from "@/components/ui/badge";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Table, TableBody, TableCell, TableHeader, TableRow } from "@/components/ui/table";

const props = defineProps({ id: { type: String, required: true } });
const detail = useLoad(() => api(`/api/customers/${props.id}`), computed(() => props.id));
const d = computed(() => detail.data.value);
const subs = useSort(() => d.value?.subscriptions, {
  source: (s) => sourceLabel[s.source], id: (s) => s.externalId, plan: (s) => s.plan || s.product, status: (s) => s.status,
  started: (s) => s.started, trialEnd: (s) => s.trialEnd, cancelRequested: (s) => s.cancelRequested, ended: (s) => s.ended,
}, "customer.subscriptions");
const txns = useSort(() => d.value?.transactions, {
  date: (t) => t.occurred, type: (t) => t.type, period: (t) => t.periodStart, gross: (t) => t.gross, tax: (t) => t.tax,
  net: (t) => t.net, reporting: (t) => t.grossReporting, id: (t) => t.externalId,
}, "customer.transactions");
const moves = useSort(() => d.value?.movements, {
  date: (m) => m.date, view: (m) => m.mode, type: (m) => m.type, source: (m) => sourceLabel[m.source], change: (m) => m.deltaGross,
}, "customer.movements");
const minor = (amount, currency) => new Intl.NumberFormat(undefined, { style: "currency", currency }).format(amount / (["JPY", "KRW"].includes(currency) ? 1 : 100));
</script>

<template>
  <div v-if="d" class="grid gap-6">
    <div>
      <RouterLink to="/customers" class="text-sm text-muted-foreground hover:underline">← Customer list</RouterLink>
      <h1 class="mt-1 text-2xl font-semibold">{{ d.customer.email || d.customer.name || d.customer.externalId }}</h1>
      <p class="text-sm text-muted-foreground">
        {{ sourceLabel[d.customer.source] }} · {{ d.customer.externalId }}
        <template v-if="d.customer.appUserId"> · user <a v-if="userUrl(d.customer.appUserId)" :href="userUrl(d.customer.appUserId)" target="_blank" rel="noopener" class="hover:underline">{{ d.customer.appUserId }}</a><template v-else>{{ d.customer.appUserId }}</template></template>
        · MRR {{ money(d.customer.mrr) }} · total paid {{ money(d.customer.totalPaid) }}
      </p>
    </div>

    <Card v-if="d.linked.length">
      <CardHeader><CardTitle class="text-base">Same user on other sources</CardTitle></CardHeader>
      <CardContent class="grid gap-1 text-sm">
        <RouterLink v-for="l in d.linked" :key="l.id" :to="`/customers/${l.id}`" class="hover:underline">
          {{ sourceLabel[l.source] }} · {{ l.email || l.externalId }} · MRR {{ money(l.mrr) }}
        </RouterLink>
      </CardContent>
    </Card>

    <Card>
      <CardHeader><CardTitle class="text-base">Subscriptions</CardTitle></CardHeader>
      <CardContent>
        <Table>
          <TableHeader><TableRow><SortHead :sort="subs.sort" col="source">Source</SortHead><SortHead :sort="subs.sort" col="id">Store id</SortHead><SortHead :sort="subs.sort" col="plan">Plan</SortHead><SortHead :sort="subs.sort" col="status">Status</SortHead><SortHead :sort="subs.sort" col="started">Started</SortHead><SortHead :sort="subs.sort" col="trialEnd">Trial ends</SortHead><SortHead :sort="subs.sort" col="cancelRequested">Cancel requested</SortHead><SortHead :sort="subs.sort" col="ended">Ended</SortHead></TableRow></TableHeader>
          <TableBody>
            <TableRow v-for="s in subs.sorted.value" :key="s.id">
              <TableCell>{{ sourceLabel[s.source] }}</TableCell>
              <TableCell class="font-mono text-xs">{{ s.externalId }}</TableCell>
              <TableCell>{{ s.plan || s.product || "–" }} ({{ s.intervalCount > 1 ? s.intervalCount + " " : "" }}{{ s.interval }})</TableCell>
              <TableCell><Badge variant="outline">{{ s.status }}</Badge></TableCell>
              <TableCell>{{ dateOnly(s.started) }}</TableCell>
              <TableCell>{{ dateOnly(s.trialEnd) }}</TableCell>
              <TableCell>{{ dateOnly(s.cancelRequested) }}</TableCell>
              <TableCell>{{ dateOnly(s.ended) }}</TableCell>
            </TableRow>
          </TableBody>
        </Table>
      </CardContent>
    </Card>

    <Card>
      <CardHeader><CardTitle class="text-base">Transactions</CardTitle></CardHeader>
      <CardContent>
        <Table>
          <TableHeader><TableRow><SortHead :sort="txns.sort" col="date">Date</SortHead><SortHead :sort="txns.sort" col="type">Type</SortHead><SortHead :sort="txns.sort" col="period">Period</SortHead><SortHead :sort="txns.sort" col="gross" class="text-right">Gross</SortHead><SortHead :sort="txns.sort" col="tax" class="text-right">Tax</SortHead><SortHead :sort="txns.sort" col="net" class="text-right">Net</SortHead><SortHead :sort="txns.sort" col="reporting" class="text-right">Gross ({{ prefs.currency }})</SortHead><SortHead :sort="txns.sort" col="id">Id</SortHead></TableRow></TableHeader>
          <TableBody>
            <TableRow v-for="t in txns.sorted.value" :key="t.id">
              <TableCell>{{ dateOnly(t.occurred) }}</TableCell>
              <TableCell>{{ t.type }}<Badge v-if="t.provenance === 'backendHint'" variant="outline" class="ml-1" title="Your app's backend saw the store's notification; the store's own data doesn't have it yet. Counted, and confirmed or dropped within a week.">pending</Badge><Badge v-else-if="!t.verified" variant="outline" class="ml-1">unverified</Badge></TableCell>
              <TableCell class="text-xs">{{ t.periodStart ? `${dateOnly(t.periodStart)} – ${dateOnly(t.periodEnd)}` : "–" }}</TableCell>
              <TableCell class="text-right tabular-nums">{{ minor(t.gross, t.currency) }}</TableCell>
              <TableCell class="text-right tabular-nums">{{ minor(t.tax, t.currency) }}</TableCell>
              <TableCell class="text-right tabular-nums">{{ t.net === null ? "–" : minor(t.net, t.netCurrency) }}{{ t.netEstimated ? " (est.)" : "" }}</TableCell>
              <TableCell class="text-right tabular-nums">{{ t.grossReporting === null ? "no rate yet" : money(t.grossReporting) }}</TableCell>
              <TableCell class="font-mono text-xs">{{ t.externalId }}</TableCell>
            </TableRow>
          </TableBody>
        </Table>
      </CardContent>
    </Card>

    <Card>
      <CardHeader><CardTitle class="text-base">MRR movements</CardTitle></CardHeader>
      <CardContent>
        <Table>
          <TableHeader><TableRow><SortHead :sort="moves.sort" col="date">Date</SortHead><SortHead :sort="moves.sort" col="view">View</SortHead><SortHead :sort="moves.sort" col="type">Movement</SortHead><SortHead :sort="moves.sort" col="source">Source</SortHead><SortHead :sort="moves.sort" col="change" class="text-right">Change</SortHead></TableRow></TableHeader>
          <TableBody>
            <TableRow v-for="(m, i) in moves.sorted.value" :key="i">
              <TableCell>{{ m.date }}</TableCell>
              <TableCell>{{ m.mode === "linked" ? "Linked" : "ChartMogul rules" }}</TableCell>
              <TableCell>{{ m.type }}</TableCell>
              <TableCell>{{ sourceLabel[m.source] }}</TableCell>
              <TableCell class="text-right tabular-nums">{{ money(m.deltaGross) }}</TableCell>
            </TableRow>
          </TableBody>
        </Table>
      </CardContent>
    </Card>
  </div>
  <p v-else-if="detail.error.value" class="text-sm text-destructive">{{ detail.error.value }}</p>
</template>
