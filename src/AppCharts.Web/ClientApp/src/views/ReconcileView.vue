<script setup>
import { computed, ref } from "vue";
import { api } from "@/lib/api";
import { useLoad } from "@/composables/useLoad";
import { count, dateOnly, dateTime, sourceColor, sourceLabel, userUrl } from "@/lib/format";
import { useSessionStorage } from "@vueuse/core";
import { useSort } from "@/lib/sort";
import SortHead from "@/components/SortHead.vue";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { Table, TableBody, TableCell, TableHeader, TableRow } from "@/components/ui/table";
import { Tabs, TabsList, TabsTrigger } from "@/components/ui/tabs";

const data = useLoad(() => api("/api/reconcile"), ref(0));
const d = computed(() => data.data.value);
const summary = computed(() => d.value?.summary ?? []);
const differences = computed(() => d.value?.differences ?? []);

const storeLabel = { apple: "Apple", stripe: "Stripe", google: "Google Play" };
const storeStatus = { trialing: "Trialing", active: "Active", pastDue: "Billing retry", cancelled: "Cancelled", ended: "Ended", paused: "Paused", incomplete: "Incomplete" };
// Generic wording: this page works the same whatever the app is called
const app = "your app";
const App = "Your app";

const reasonLabel = computed(() => ({
  onTrial: "On a free trial",
  inBillingRetry: "Payment failing, store retrying",
  refunded: "Refunded or revoked",
  storeEnded: "Store says it ended",
  notInStoreData: "Not in the store data",
  notCountedAsPaying: "No MRR today",
  backendMissedExpiry: `Ended, ${app} missed it`,
  sandbox: "Sandbox or TestFlight purchase",
  backendNotCurrent: `${App} has it, not current`,
  backendOnlyRetired: `Only retired rows in ${app}`,
  noBackendRow: `Not in ${app}`,
}));
const reasonHelp = computed(() => ({
  onTrial: `${App} gives access during the trial; appcharts counts them once the first payment goes through.`,
  inBillingRetry: `The store is still trying to charge. ${App} may keep access during the grace period.`,
  refunded: "The latest payment was refunded or charged back, so appcharts dropped the MRR.",
  storeEnded: `The store's last paid period is over. ${App} may not have heard the store's notice.`,
  notInStoreData: "The token isn't in any synced Apple history or Stripe subscription.",
  notCountedAsPaying: "The store has the subscription, but it has no MRR today.",
  backendMissedExpiry: `The store says it ended and ${app}'s own expiry date has passed, but ${app} still has it as current: the store's notice never got through.`,
  sandbox: "An Apple sandbox or TestFlight purchase (the id starts 2000000), so no real money. Production data never has these.",
  backendNotCurrent: `${App} has the subscription with a status that doesn't give access.`,
  backendOnlyRetired: `${App} marked every row for this purchase as old or deleted: it may have moved account.`,
  noBackendRow: `No row in ${app} has this token: it may have been bought before the app recorded it.`,
}));

const totals = computed(() => {
  const sum = (k) => summary.value.reduce((a, s) => a + (s[k] ?? 0), 0);
  return { backendCurrent: sum("backendCurrent"), appChartsPaying: sum("appChartsPaying") };
});

// Kept through a refresh, until the tab closes
const side = useSessionStorage("appcharts.compare.side", "backendOnly");
const store = useSessionStorage("appcharts.compare.store", "all");
const reason = useSessionStorage("appcharts.compare.reason", "all");
const sideRows = computed(() => differences.value.filter((x) => x.side === side.value));
const reasons = computed(() => {
  const counts = new Map();
  for (const x of sideRows.value) if (store.value === "all" || x.source === store.value) counts.set(x.reason, (counts.get(x.reason) ?? 0) + 1);
  return [...counts.entries()];
});
const rows = computed(() =>
  sideRows.value.filter((x) => (store.value === "all" || x.source === store.value) && (reason.value === "all" || x.reason === reason.value)));
const byStore = useSort(summary, {
  store: (s) => storeLabel[s.store] ?? s.store, current: (s) => s.backendCurrent, paying: (s) => s.appChartsPaying,
  both: (s) => s.matched, backendOnly: (s) => s.backendOnly, appChartsOnly: (s) => s.appChartsOnly,
}, "compare.stores");
const table = useSort(rows, {
  store: (x) => sourceLabel[x.source], token: (x) => x.token, user: (x) => x.appUserId,
  backend: (x) => x.backendStatus,
  storeSays: (x) => (x.storeStatus ? storeStatus[x.storeStatus] ?? x.storeStatus : null),
  lastPayment: (x) => x.lastPayment, paidThrough: (x) => x.paidThrough, why: (x) => reasonLabel.value[x.reason],
}, "compare.differences");
const sideCount = (s) => differences.value.filter((x) => x.side === s).length;
function setSide(v) {
  side.value = v;
  reason.value = "all";
}

function downloadCsv() {
  const esc = (v) => (v === null || v === undefined ? "" : /[",\n]/.test(String(v)) ? `"${String(v).replaceAll('"', '""')}"` : String(v));
  const lines = [["store", "side", "reason", "token", "backend_user", "backend_status", "backend_expires", "store_status", "last_payment", "paid_through", "trial_end"].join(",")];
  for (const x of table.sorted.value) {
    lines.push([x.source, x.side, x.reason, x.token, x.appUserId, x.backendStatus, x.backendExpires,
      x.storeStatus, x.lastPayment, x.paidThrough, x.trialEnd].map(esc).join(","));
  }
  const a = document.createElement("a");
  a.href = URL.createObjectURL(new Blob([lines.join("\n")], { type: "text/csv" }));
  a.download = `app-${side.value === "backendOnly" ? "only" : "appcharts-only"}.csv`;
  a.click();
  URL.revokeObjectURL(a.href);
}

const uploading = ref(false);
const message = ref("");
async function upload(e) {
  const file = e.target.files?.[0];
  e.target.value = "";
  if (!file) return;
  const body = new FormData();
  body.append("file", file);
  uploading.value = true;
  message.value = "";
  try {
    await api(`/api/connections/${d.value.uploadConnectionId}/user-links`, { method: "POST", body });
    message.value = "Uploaded. Apple is re-syncing with the new links: reload this page once the sync log shows it finished.";
    await data.reload();
  } catch (err) {
    message.value = err.message;
  } finally {
    uploading.value = false;
  }
}

const example = `store,token,user_id,status,expires,trialends
apple,2000001234567890,42,active,2027-01-14T03:00:00Z,
google,kpmhjgaocdo...,77,grace_period,2026-12-20T01:00:00Z,
stripe,sub_1Abc...,9,canceled,2026-11-02T00:00:00Z,`;
const copied = ref(false);
async function copyExample() {
  await navigator.clipboard.writeText(example);
  copied.value = true;
  setTimeout(() => (copied.value = false), 1500);
}
</script>

<template>
  <div class="grid gap-6">
    <div class="flex flex-wrap items-start justify-between gap-3">
      <div>
        <h1 class="text-2xl font-semibold">Compare with {{ app }}</h1>
        <p class="text-sm text-muted-foreground">
          Who {{ app }} gives access to, against who the stores say is paying, subscription by subscription.
          <template v-if="d?.uploaded">Subscriptions CSV uploaded {{ dateTime(d.uploaded) }}.</template>
        </p>
      </div>
      <div v-if="d" class="flex items-center gap-2">
        <label v-if="d.uploadConnectionId">
          <input type="file" accept=".csv,text/csv" class="sr-only" :disabled="uploading" @change="upload" />
          <Button as="span" variant="outline" size="sm" :disabled="uploading" class="cursor-pointer">
            {{ uploading ? "Uploading…" : "Upload subscriptions CSV" }}
          </Button>
        </label>
        <span v-else class="text-sm text-muted-foreground">Add an Apple connection to upload the CSV.</span>
      </div>
    </div>
    <p v-if="data.error.value" class="text-sm text-destructive">{{ data.error.value }}</p>
    <p v-if="message" class="text-sm">{{ message }}</p>

    <Card v-if="d && (!d.uploaded || !d.hasStatus)" class="border-dashed">
      <CardHeader>
        <CardTitle>{{ d.uploaded ? "This CSV has no status column" : `Upload ${app}'s subscriptions` }}</CardTitle>
        <CardDescription>
          {{ d.uploaded
            ? `The uploaded file has no status column, so nothing counts as current in ${app}. Export the subscriptions with their status and upload that instead: it replaces the links file and links customers the same way.`
            : `Export ${app}'s subscriptions as a CSV (see below) and upload it here.` }}
        </CardDescription>
      </CardHeader>
    </Card>

    <details class="rounded-lg border bg-card px-4 py-3 text-sm">
      <summary class="cursor-pointer font-medium">The CSV it takes</summary>
      <p class="mt-2 text-muted-foreground">One row per subscription in {{ app }}: <code>store</code> (apple, google or stripe), <code>token</code> (Apple original transaction id, Google purchase token or Stripe subscription id) and <code>user_id</code>. Add <code>status</code> (a word such as active, grace_period, canceled or expired), <code>expires</code> and <code>trialends</code> to compare who has access. Extra columns are ignored.</p>
      <div class="relative mt-2">
        <pre class="overflow-x-auto rounded-md bg-muted p-3 text-xs">{{ example }}</pre>
        <Button variant="outline" size="sm" class="absolute right-2 top-2" @click="copyExample">{{ copied ? "Copied" : "Copy" }}</Button>
      </div>
    </details>

    <Card v-if="summary.length">
      <CardHeader>
        <CardTitle>By store</CardTitle>
        <CardDescription>A subscription is current in {{ app }} when its status is active, trialing or in a grace period. Apple and Stripe are matched by token; Google Play only by count, as its reports don't have purchase tokens.</CardDescription>
      </CardHeader>
      <CardContent>
        <Table>
          <TableHeader>
            <TableRow>
              <SortHead :sort="byStore.sort" col="store">Store</SortHead>
              <SortHead :sort="byStore.sort" col="current" class="text-right">Current in {{ app }}</SortHead>
              <SortHead :sort="byStore.sort" col="paying" class="text-right">Paying in appcharts</SortHead>
              <SortHead :sort="byStore.sort" col="both" class="text-right">In both</SortHead>
              <SortHead :sort="byStore.sort" col="backendOnly" class="text-right">Only in {{ app }}</SortHead>
              <SortHead :sort="byStore.sort" col="appChartsOnly" class="text-right">appcharts only</SortHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            <TableRow v-for="s in byStore.sorted.value" :key="s.store">
              <TableCell class="whitespace-nowrap">
                <span v-if="sourceColor[s.store]" class="mr-1.5 inline-block size-2.5 rounded-full align-middle" :style="{ background: sourceColor[s.store] }" aria-hidden="true" />{{ storeLabel[s.store] ?? s.store }}
              </TableCell>
              <TableCell class="text-right tabular-nums">
                {{ count(s.backendCurrent) }}
                <div v-if="s.backendUsers !== s.backendCurrent" class="text-xs text-muted-foreground">{{ count(s.backendUsers) }} people</div>
              </TableCell>
              <TableCell class="text-right tabular-nums">{{ count(s.appChartsPaying) }}</TableCell>
              <template v-if="s.matched !== null">
                <TableCell class="text-right tabular-nums">{{ count(s.matched) }}</TableCell>
                <TableCell class="text-right tabular-nums">
                  <button v-if="s.backendOnly" class="underline-offset-2 hover:underline" @click="setSide('backendOnly'); store = s.store">{{ count(s.backendOnly) }}</button>
                  <template v-else>0</template>
                </TableCell>
                <TableCell class="text-right tabular-nums">
                  <button v-if="s.appChartsOnly" class="underline-offset-2 hover:underline" @click="setSide('appChartsOnly'); store = s.store">{{ count(s.appChartsOnly) }}</button>
                  <template v-else>0</template>
                </TableCell>
              </template>
              <TableCell v-else colspan="3" class="text-right text-muted-foreground">
                Count only: {{ s.backendCurrent - s.appChartsPaying >= 0 ? "+" : "" }}{{ count(s.backendCurrent - s.appChartsPaying) }} in {{ app }}
              </TableCell>
            </TableRow>
            <TableRow class="font-medium">
              <TableCell>Total</TableCell>
              <TableCell class="text-right tabular-nums">{{ count(totals.backendCurrent) }}</TableCell>
              <TableCell class="text-right tabular-nums">{{ count(totals.appChartsPaying) }}</TableCell>
              <TableCell colspan="3" />
            </TableRow>
          </TableBody>
        </Table>
        <p class="mt-3 text-xs text-muted-foreground">Rows with any other store name have no store payment, so appcharts never counts them as paying.</p>
      </CardContent>
    </Card>

    <Card v-if="d?.uploaded">
      <CardHeader class="flex flex-row flex-wrap items-start justify-between gap-3">
        <div class="grid gap-1.5">
          <CardTitle>Differences</CardTitle>
          <CardDescription>
            {{ side === "backendOnly"
              ? `${App} gives these people access, but appcharts doesn't count them as paying today.`
              : `appcharts counts these as paying today, but ${app} doesn't give access.` }}
          </CardDescription>
        </div>
        <div class="flex flex-wrap items-center gap-2">
          <Tabs :model-value="side" @update:model-value="setSide">
            <TabsList>
              <TabsTrigger value="backendOnly">Only in {{ app }} ({{ count(sideCount("backendOnly")) }})</TabsTrigger>
              <TabsTrigger value="appChartsOnly">appcharts only ({{ count(sideCount("appChartsOnly")) }})</TabsTrigger>
            </TabsList>
          </Tabs>
          <Select v-model="store">
            <SelectTrigger class="w-36" aria-label="Store"><SelectValue /></SelectTrigger>
            <SelectContent>
              <SelectItem value="all">All stores</SelectItem>
              <SelectItem value="apple">Apple</SelectItem>
              <SelectItem value="stripe">Stripe</SelectItem>
            </SelectContent>
          </Select>
          <Select v-model="reason">
            <SelectTrigger class="w-60" aria-label="Reason"><SelectValue /></SelectTrigger>
            <SelectContent>
              <SelectItem value="all">All reasons</SelectItem>
              <SelectItem v-for="[r, n] in reasons" :key="r" :value="r">{{ reasonLabel[r] }} ({{ count(n) }})</SelectItem>
            </SelectContent>
          </Select>
          <Button variant="outline" size="sm" :disabled="!rows.length" @click="downloadCsv">Download CSV</Button>
        </div>
      </CardHeader>
      <CardContent>
        <p v-if="reason !== 'all'" class="mb-3 text-sm text-muted-foreground">{{ reasonHelp[reason] }}</p>
        <div class="max-h-[36rem] overflow-auto">
          <Table>
            <TableHeader>
              <TableRow>
                <SortHead :sort="table.sort" col="store">Store</SortHead>
                <SortHead :sort="table.sort" col="token">Token</SortHead>
                <SortHead :sort="table.sort" col="user">User</SortHead>
                <SortHead :sort="table.sort" col="backend">{{ App }}</SortHead>
                <SortHead :sort="table.sort" col="storeSays">Store says</SortHead>
                <SortHead :sort="table.sort" col="lastPayment">Last payment</SortHead>
                <SortHead :sort="table.sort" col="paidThrough">Paid through</SortHead>
                <SortHead :sort="table.sort" col="why">Why</SortHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              <TableRow v-if="!rows.length"><TableCell colspan="8" class="text-muted-foreground">{{ data.loading.value ? "Loading…" : "None" }}</TableCell></TableRow>
              <TableRow v-for="x in table.sorted.value" :key="`${x.source}${x.side}${x.token}`">
                <TableCell class="whitespace-nowrap">
                  <span class="mr-1.5 inline-block size-2.5 rounded-full align-middle" :style="{ background: sourceColor[x.source] }" aria-hidden="true" />{{ sourceLabel[x.source] }}
                </TableCell>
                <TableCell class="font-mono text-xs">
                  <RouterLink v-if="x.customerId" :to="{ name: 'customer', params: { id: x.customerId } }" class="hover:underline" title="Open in appcharts">{{ x.token }}</RouterLink>
                  <template v-else>{{ x.token }}</template>
                </TableCell>
                <TableCell>
                  <a v-if="userUrl(x.appUserId)" :href="userUrl(x.appUserId)" target="_blank" rel="noopener" class="hover:underline">{{ x.appUserId }}</a>
                  <template v-else-if="x.appUserId">{{ x.appUserId }}</template>
                  <span v-else class="text-muted-foreground">–</span>
                </TableCell>
                <TableCell class="whitespace-nowrap">
                  <template v-if="x.backendStatus !== null">{{ x.backendStatus }}<template v-if="x.reason === 'backendOnlyRetired'"> (retired row)</template></template>
                  <span v-else class="text-muted-foreground">–</span>
                  <div v-if="x.backendExpires" class="text-xs text-muted-foreground">expires {{ dateOnly(x.backendExpires) }}</div>
                </TableCell>
                <TableCell class="whitespace-nowrap">
                  <template v-if="x.storeStatus">{{ storeStatus[x.storeStatus] ?? x.storeStatus }}</template>
                  <span v-else class="text-muted-foreground">–</span>
                  <div v-if="x.trialEnd" class="text-xs text-muted-foreground">trial ends {{ dateOnly(x.trialEnd) }}</div>
                </TableCell>
                <TableCell class="whitespace-nowrap tabular-nums">{{ dateOnly(x.lastPayment) }}</TableCell>
                <TableCell class="whitespace-nowrap tabular-nums">{{ dateOnly(x.paidThrough) }}</TableCell>
                <TableCell><Badge variant="outline" :title="reasonHelp[x.reason]">{{ reasonLabel[x.reason] }}</Badge></TableCell>
              </TableRow>
            </TableBody>
          </Table>
        </div>
      </CardContent>
    </Card>
  </div>
</template>
