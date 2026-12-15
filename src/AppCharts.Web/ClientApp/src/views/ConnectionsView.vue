<script setup>
import { onUnmounted, reactive, ref } from "vue";
import { Apple, ChevronDown, CreditCard, FileUp, History, KeyRound, Link2, MoreHorizontal, Pause, Play, Plus, RefreshCw, RotateCcw, Server, Trash2, Upload } from "lucide-vue-next";
import { api } from "@/lib/api";
import { useLoad } from "@/composables/useLoad";
import { dateTime, prefs, sourceLabel, tzLabel } from "@/lib/format";
import { Textarea } from "@/components/ui/textarea";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from "@/components/ui/dropdown-menu";

// The daily sync hour, as 7am
const hourLabel = (h) => `${h % 12 || 12}${h < 12 ? "am" : "pm"}`;

// What can be connected: the stores and billing first, then the extras that add to them
const providers = {
  stripe: { icon: CreditCard, color: "var(--viz-stripe)", hint: "Subscriptions, invoices and payouts" },
  apple: { icon: Apple, color: "var(--viz-apple)", hint: "App Store subscriber and sales reports" },
  google: { icon: Play, color: "var(--viz-google)", hint: "Play Console financial reports" },
  backend: { icon: Server, color: "var(--muted-foreground)", hint: "Store notifications, so new sales count within minutes" },
  chartMogul: { icon: Link2, color: "var(--muted-foreground)", hint: "Which of your users each Google order belongs to" },
};
const sources = ["stripe", "apple", "google"];
const extras = ["backend", "chartMogul"];

const list = useLoad(() => api("/api/connections"), ref(0));
const timer = setInterval(() => list.reload(), 5000);
onUnmounted(() => clearInterval(timer));

const adding = ref(null); // "stripe" | "apple" | "google" | "backend" | "chartMogul" | null
const form = reactive({ name: "", cmKey: "", feedUrl: "", feedKey: "", apiKey: "", issuerId: "", keyId: "", privateKey: "", vendorNumber: "", serviceAccountJson: "", bucket: "" });

function open(provider) {
  form.name = sourceLabel[provider];
  error.value = "";
  canSkipCheck.value = false;
  adding.value = provider;
}

async function readFile(e, field) {
  const file = e.target.files?.[0];
  if (file) form[field] = (await file.text()).trim();
}

const credentials = () =>
  ({
    apple: { issuerId: form.issuerId, keyId: form.keyId, privateKey: form.privateKey, vendorNumber: form.vendorNumber },
    google: { serviceAccountJson: form.serviceAccountJson, bucket: form.bucket },
    stripe: { apiKey: form.apiKey },
    backend: { feedUrl: form.feedUrl, key: form.feedKey },
    chartMogul: { apiKey: form.cmKey },
  })[adding.value];
const error = ref("");
const busy = ref(false);
const message = ref("");

// Google can take a day to give a new service account access to the reports bucket: save anyway and upload
// reports by hand meanwhile
const canSkipCheck = ref(false);

async function add(skipCheck = false) {
  busy.value = true;
  error.value = "";
  canSkipCheck.value = false;
  try {
    await api("/api/connections", {
      method: "POST",
      body: { provider: adding.value, name: form.name, credentials: credentials(), skipCheck },
    });
    adding.value = null;
    Object.assign(form, { apiKey: "", issuerId: "", keyId: "", privateKey: "", vendorNumber: "", serviceAccountJson: "", bucket: "" });
    message.value = skipCheck
      ? "Saved. Upload reports below to see numbers now; the sync will work once Google gives the service account access."
      : "Connected. The backfill has started: it imports all history, so it can take a while.";
    await list.reload();
  } catch (e) {
    error.value = e.message;
    canSkipCheck.value = adding.value === "google" && /refused access|no sales reports/i.test(e.message);
  } finally {
    busy.value = false;
  }
}

const uploading = ref(null);
async function upload(c, e) {
  const files = [...(e.target.files ?? [])];
  e.target.value = "";
  if (!files.length) return;
  const body = new FormData();
  for (const f of files) body.append("files", f);
  uploading.value = c.id;
  message.value = "";
  try {
    const r = await api(`/api/connections/${c.id}/upload`, { method: "POST", body });
    const parts = [`Uploaded ${r.imported.length} report${r.imported.length === 1 ? "" : "s"}.`];
    if (r.skipped.length) parts.push(`Skipped (not a Play sales or earnings report): ${r.skipped.join(", ")}.`);
    if (r.imported.length) {
      parts.push("Processing: watch the sync log (it waits for any sync already running on this connection).");
    }
    message.value = parts.join(" ");
    await list.reload();
  } catch (err) {
    message.value = err.message;
  } finally {
    uploading.value = null;
  }
}

// Apple full history: an In-App Purchase key, and the user links whose histories to fetch
const historyFor = ref(null);
const historyForm = reactive({ inAppKeyId: "", inAppPrivateKey: "", bundleId: "" });
const historyError = ref("");
function openHistoryKey(c) {
  Object.assign(historyForm, { inAppKeyId: "", inAppPrivateKey: "" });
  historyError.value = "";
  historyFor.value = c;
}
async function readHistoryKey(e) {
  const file = e.target.files?.[0];
  if (file) historyForm.inAppPrivateKey = (await file.text()).trim();
}
async function saveHistoryKey() {
  busy.value = true;
  historyError.value = "";
  try {
    await api(`/api/connections/${historyFor.value.id}/apple-history-key`, { method: "POST", body: { ...historyForm } });
    historyFor.value = null;
    message.value = "In-App Purchase key saved. Upload the user links next, if you haven't.";
    await list.reload();
  } catch (e) {
    historyError.value = e.message;
  } finally {
    busy.value = false;
  }
}
// ChartMogul links: stop syncing once you've left ChartMogul, keeping the links already read; a new key starts it again
async function stopSync(c) {
  message.value = "";
  if (!confirm(`Stop syncing ${c.name}? The ${c.links ?? 0} Google order links already read are kept and still used. The API key is deleted, so ChartMogul isn't contacted again.`)) return;
  try {
    await api(`/api/connections/${c.id}/stop-sync`, { method: "POST" });
    message.value = "Syncing stopped. The links are kept.";
    await list.reload();
  } catch (e) {
    message.value = e.message;
  }
}
const resumeFor = ref(null);
const resumeKey = ref("");
const resumeError = ref("");
function openResume(c) {
  resumeKey.value = "";
  resumeError.value = "";
  resumeFor.value = c;
}
async function resume() {
  busy.value = true;
  resumeError.value = "";
  try {
    await api(`/api/connections/${resumeFor.value.id}/credentials`, { method: "PUT", body: { credentials: { apiKey: resumeKey.value } } });
    resumeFor.value = null;
    message.value = "Syncing again. It's fetching the links now.";
    await list.reload();
  } catch (e) {
    resumeError.value = e.message;
  } finally {
    busy.value = false;
  }
}

async function uploadIds(c, e) {
  const file = e.target.files?.[0];
  e.target.value = "";
  if (!file) return;
  const body = new FormData();
  body.append("file", file);
  uploading.value = c.id;
  message.value = "";
  try {
    const r = await api(`/api/connections/${c.id}/user-links`, { method: "POST", body });
    message.value = `Uploaded ${r.apple} Apple subscription ids. ` +
      (c.hasHistoryKey ? "Fetching their histories: watch the sync log." : "Add the In-App Purchase key to fetch their histories.");
    await list.reload();
  } catch (err) {
    message.value = err.message;
  } finally {
    uploading.value = null;
  }
}

// One hidden file input for every card's uploads: Google reports, or Apple user links
const fileInput = ref(null);
const picking = ref(null); // { c, kind: "reports" | "links" }
function pick(c, kind) {
  picking.value = { c, kind };
  fileInput.value.accept = kind === "reports" ? ".zip,.csv" : ".csv";
  fileInput.value.multiple = kind === "reports";
  fileInput.value.click();
}
function picked(e) {
  const { c, kind } = picking.value ?? {};
  if (!c) return;
  (kind === "reports" ? upload : uploadIds)(c, e);
}

async function act(c, action) {
  message.value = "";
  if (action === "delete" && !confirm(`Remove ${c.name} and everything imported from it?`)) return;
  try {
    if (action === "delete") await api(`/api/connections/${c.id}`, { method: "DELETE" });
    else {
      const r = await api(`/api/connections/${c.id}/${action}`, { method: "POST" });
      message.value = r?.queued === false ? "A sync for this connection is already queued." : "Queued.";
    }
    await list.reload();
  } catch (e) {
    message.value = e.message;
  }
}

const statusVariant = { new: "secondary", backfilling: "secondary", ready: "default", error: "destructive", stopped: "outline" };
const statusOf = (c) => (c.syncPending ? "syncing" : c.syncStopped ? "stopped" : c.status);

// Apple keeps reports for about a year. Until a year after they start, subscribers who last paid before then only
// show up when they next renew, so earlier Apple figures are understated.
function partialUntil(c) {
  if (!c.dataFrom) return null;
  const until = new Date(c.dataFrom);
  until.setFullYear(until.getFullYear() + 1);
  return until > new Date() ? until : null;
}
const shortDate = (d) => new Date(d).toLocaleDateString(undefined, { day: "numeric", month: "short", year: "numeric" });
</script>

<template>
  <div class="grid gap-6">
    <div class="flex flex-wrap items-end justify-between gap-3">
      <div>
        <h1 class="text-2xl font-semibold">Connections</h1>
        <p class="text-sm text-muted-foreground">
          Where the data comes from.
          <template v-if="prefs.autoSync">Each connection syncs daily after {{ hourLabel(prefs.dailySyncHour) }} {{ tzLabel() }}.</template>
          <template v-else>Connections sync only when you click Sync now (<RouterLink to="/settings" class="underline">Settings</RouterLink>).</template>
          A new one first imports all history.
        </p>
      </div>
      <div class="flex items-center gap-2">
        <Button variant="ghost" as-child><RouterLink :to="{ name: 'sync' }"><History /> Sync log</RouterLink></Button>
        <DropdownMenu>
          <DropdownMenuTrigger as-child>
            <Button><Plus /> Add connection <ChevronDown class="opacity-70" /></Button>
          </DropdownMenuTrigger>
          <DropdownMenuContent align="end" class="w-80">
            <DropdownMenuLabel>Sources</DropdownMenuLabel>
            <DropdownMenuItem v-for="p in sources" :key="p" class="items-start py-2" @select="open(p)">
              <span class="mt-0.5 flex size-7 shrink-0 items-center justify-center rounded-md text-white" :style="{ background: providers[p].color }">
                <component :is="providers[p].icon" class="!text-white" />
              </span>
              <span class="grid">
                <span class="font-medium">{{ sourceLabel[p] }}</span>
                <span class="text-xs text-muted-foreground">{{ providers[p].hint }}</span>
              </span>
            </DropdownMenuItem>
            <DropdownMenuSeparator />
            <DropdownMenuLabel>Extras</DropdownMenuLabel>
            <DropdownMenuItem v-for="p in extras" :key="p" class="items-start py-2" @select="open(p)">
              <span class="mt-0.5 flex size-7 shrink-0 items-center justify-center rounded-md border bg-muted">
                <component :is="providers[p].icon" />
              </span>
              <span class="grid">
                <span class="font-medium">{{ sourceLabel[p] }}</span>
                <span class="text-xs text-muted-foreground">{{ providers[p].hint }}</span>
              </span>
            </DropdownMenuItem>
          </DropdownMenuContent>
        </DropdownMenu>
      </div>
    </div>
    <p v-if="message" class="rounded-md border bg-muted/50 px-3 py-2 text-sm">{{ message }}</p>
    <p v-if="list.error.value" class="text-sm text-destructive">{{ list.error.value }}</p>

    <!-- Nothing connected yet: the providers themselves, to pick from -->
    <div v-if="list.data.value && !list.data.value.length" class="grid gap-3">
      <p class="text-sm text-muted-foreground">Nothing connected yet. Pick a source to start:</p>
      <div class="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
        <button
          v-for="p in [...sources, ...extras]"
          :key="p"
          type="button"
          class="flex items-start gap-3 rounded-xl border bg-card p-4 text-left shadow-sm transition-colors hover:bg-accent"
          @click="open(p)"
        >
          <span class="flex size-9 shrink-0 items-center justify-center rounded-lg text-white" :style="{ background: providers[p].color }">
            <component :is="providers[p].icon" class="size-5" />
          </span>
          <span class="grid gap-0.5">
            <span class="font-medium">{{ sourceLabel[p] }}</span>
            <span class="text-sm text-muted-foreground">{{ providers[p].hint }}</span>
          </span>
        </button>
      </div>
    </div>

    <div class="grid gap-4 md:grid-cols-2 xl:grid-cols-3">
      <Card v-for="c in list.data.value ?? []" :key="c.id" class="gap-4 py-5">
        <CardHeader class="px-5">
          <div class="flex items-start gap-3">
            <span class="flex size-9 shrink-0 items-center justify-center rounded-lg text-white" :style="{ background: providers[c.provider]?.color }">
              <component :is="providers[c.provider]?.icon" class="size-5" />
            </span>
            <div class="grid min-w-0 flex-1 gap-0.5 self-center">
              <CardTitle class="truncate text-base">{{ c.name }}</CardTitle>
              <CardDescription v-if="c.name !== sourceLabel[c.provider]">{{ sourceLabel[c.provider] }}</CardDescription>
            </div>
            <Badge :variant="statusVariant[statusOf(c)] ?? 'secondary'">{{ statusOf(c) }}</Badge>
          </div>
        </CardHeader>
        <CardContent class="flex flex-1 flex-col gap-3 px-5">
          <dl class="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1 text-sm">
            <dt class="text-muted-foreground">Last sync</dt>
            <dd>{{ dateTime(c.lastSync) }}</dd>
            <template v-if="c.syncStopped">
              <dt class="text-muted-foreground">Stopped</dt>
              <dd>{{ dateTime(c.syncStopped) }}</dd>
            </template>
            <template v-else>
              <dt class="text-muted-foreground">Backfill</dt>
              <dd>{{ c.backfillCompleted ? `finished ${dateTime(c.backfillCompleted)}` : "not finished" }}</dd>
            </template>
            <template v-if="c.links != null">
              <dt class="text-muted-foreground">Google orders linked</dt>
              <dd>{{ c.links.toLocaleString() }}</dd>
            </template>
            <template v-if="c.dataFrom">
              <dt class="text-muted-foreground">Reports from</dt>
              <dd>{{ shortDate(c.dataFrom) }}</dd>
            </template>
            <template v-if="c.historyFetched">
              <dt class="text-muted-foreground">Full history</dt>
              <dd>fetched {{ shortDate(c.historyFetched) }}</dd>
            </template>
          </dl>
          <p v-if="c.lastError" class="rounded-md bg-destructive/10 px-3 py-2 text-sm text-destructive">{{ c.lastError }}</p>
          <p v-if="c.provider === 'chartMogul' && c.syncStopped" class="text-xs text-muted-foreground">
            Syncing stopped: the links already read are kept and still link older Google orders to your users. ChartMogul
            isn't contacted, and the API key is deleted. Newer orders are linked by your app's backend feed.
          </p>
          <p v-else-if="c.provider === 'chartMogul'" class="text-xs text-muted-foreground">
            Reads which of your users each Google Play order belongs to from ChartMogul, daily. Only the links: amounts
            still come from Google's reports. Leaving ChartMogul? Stop syncing from the menu to keep the links.
          </p>
          <p v-if="c.provider === 'backend'" class="text-xs text-muted-foreground">
            Reads the Apple and Google notifications your app's backend receives, every few minutes. A new sale counts straight away
            as pending, until the store's own data confirms it (Apple's in minutes, with the In-App Purchase key; Google's
            when the next sales report lands).
          </p>
          <p v-if="c.historyFetched" class="text-xs text-muted-foreground">
            Full history from the App Store Server API, linked to your users.
          </p>
          <p v-if="c.dataFrom" class="text-xs text-muted-foreground">
            Apple keeps reports for about a year.
            <template v-if="partialUntil(c)">
              Until {{ shortDate(partialUntil(c)) }}, Apple figures before {{ shortDate(c.dataFrom) }} are understated:
              someone who last paid before then appears when they next renew, and counts as new then.
            </template>
          </p>
        </CardContent>
        <div class="flex items-center gap-2 border-t px-5 pt-4">
          <Button v-if="c.syncStopped" size="sm" variant="outline" @click="openResume(c)"><Play /> Start again</Button>
          <Button v-else size="sm" variant="outline" :disabled="c.syncPending" @click="act(c, 'sync')"><RefreshCw /> Sync now</Button>
          <Button v-if="c.provider === 'google'" size="sm" variant="outline" :disabled="uploading === c.id" title="Sales and earnings report files from Play Console → Download reports → Financial" @click="pick(c, 'reports')">
            <Upload /> {{ uploading === c.id ? "Uploading…" : "Upload reports" }}
          </Button>
          <Button v-if="c.provider === 'apple'" size="sm" variant="outline" :disabled="uploading === c.id" title="CSV of your app's subscriptions: store, token, user_id" @click="pick(c, 'links')">
            <FileUp /> {{ uploading === c.id ? "Uploading…" : "Upload user links" }}
          </Button>
          <DropdownMenu>
            <DropdownMenuTrigger as-child>
              <Button size="icon-sm" variant="ghost" class="ml-auto" aria-label="More actions"><MoreHorizontal /></Button>
            </DropdownMenuTrigger>
            <DropdownMenuContent align="end" class="w-60">
              <DropdownMenuItem v-if="!c.syncStopped" :disabled="c.syncPending" @select="act(c, 'backfill')"><RotateCcw /> Re-run backfill</DropdownMenuItem>
              <DropdownMenuItem v-if="c.provider === 'chartMogul' && !c.syncStopped" :disabled="c.syncPending || !c.backfillCompleted" @select="stopSync(c)">
                <Pause /> Stop syncing, keep links
              </DropdownMenuItem>
              <DropdownMenuItem v-if="c.provider !== 'backend' && c.provider !== 'chartMogul'" :disabled="c.syncPending" @select="act(c, 'rebuild')">
                <RefreshCw /> Rebuild from stored data
              </DropdownMenuItem>
              <DropdownMenuItem v-if="c.provider === 'apple'" @select="openHistoryKey(c)">
                <KeyRound /> {{ c.hasHistoryKey ? "Replace In-App Purchase key" : "Add In-App Purchase key" }}
              </DropdownMenuItem>
              <DropdownMenuSeparator />
              <DropdownMenuItem variant="destructive" :disabled="c.syncPending" @select="act(c, 'delete')"><Trash2 /> Remove</DropdownMenuItem>
            </DropdownMenuContent>
          </DropdownMenu>
        </div>
      </Card>
    </div>
    <input ref="fileInput" type="file" class="hidden" @change="picked" />

    <Dialog :open="adding !== null" @update:open="(v) => !v && (adding = null)">
      <DialogContent>
        <DialogHeader>
          <DialogTitle>Connect {{ sourceLabel[adding] }}</DialogTitle>
          <DialogDescription v-if="adding === 'stripe'">
            Use a restricted key with read access to customers, subscriptions, invoices, charges, refunds, disputes and
            balance transactions (Stripe → Developers → API keys → Create restricted key). It's stored encrypted.
          </DialogDescription>
          <DialogDescription v-else-if="adding === 'google'">
            In Google Cloud, create a service account and download a JSON key for it. In Play Console → Users and
            permissions, invite its email with "View financial data" and "View app information" (it can take up to a
            day to apply). The bucket is in Play Console → Download reports → Financial → Copy Cloud Storage URI.
            Reports go back to the account's start, so this imports all history.
          </DialogDescription>
          <DialogDescription v-else-if="adding === 'chartMogul'">
            Reads which of your users each Google Play order belongs to, if your app sends each Google purchase to
            ChartMogul with the user's id as the customer's external id (Google's reports have no customer). Nothing else is taken from
            ChartMogul. Use an API key (ChartMogul → Profile → API keys); read-only is enough. It's stored encrypted.
          </DialogDescription>
          <DialogDescription v-else-if="adding === 'backend'">
            Your app's store events feed: the Apple and Google notifications its backend receives, with the user each
            belongs to. New sales count as pending within minutes and are confirmed (or dropped after a week) once the
            store's own data has them. See docs/backend-feed.md for what the endpoint returns. The key is stored
            encrypted.
          </DialogDescription>
          <DialogDescription v-else>
            Create a team key with the Sales role in App Store Connect → Users and Access → Integrations → App Store
            Connect API, and download its .p8 file. The vendor number is in Payments and Financial Reports. It's stored
            encrypted. Apple keeps Subscriber reports for about a year, so history starts then.
          </DialogDescription>
        </DialogHeader>
        <form id="add-connection" class="grid gap-4" @submit.prevent="add()">
          <div class="grid gap-2"><Label for="cname">Name</Label><Input id="cname" v-model="form.name" required /></div>
          <template v-if="adding === 'stripe'">
            <div class="grid gap-2"><Label for="key">Restricted key</Label><Input id="key" v-model="form.apiKey" placeholder="rk_live_…" autocomplete="off" required /></div>
          </template>
          <template v-else-if="adding === 'chartMogul'">
            <div class="grid gap-2"><Label for="cmkey">API key</Label><Input id="cmkey" v-model="form.cmKey" type="password" autocomplete="off" required /></div>
          </template>
          <template v-else-if="adding === 'backend'">
            <div class="grid gap-2"><Label for="feedurl">Feed address</Label><Input id="feedurl" v-model="form.feedUrl" type="url" placeholder="https://api.example.com/appcharts/events" autocomplete="off" required /></div>
            <div class="grid gap-2"><Label for="feedkey">Key</Label><Input id="feedkey" v-model="form.feedKey" type="password" autocomplete="off" required /></div>
          </template>
          <template v-else-if="adding === 'google'">
            <div class="grid gap-2"><Label for="bucket">Reports bucket</Label><Input id="bucket" v-model="form.bucket" placeholder="gs://pubsite_prod_rev_01234567890123456789/" autocomplete="off" required /></div>
            <div class="grid gap-2">
              <Label for="sa">Service account key (JSON)</Label>
              <input id="safile" type="file" accept=".json,application/json" class="text-sm file:mr-3 file:rounded-md file:border file:border-input file:bg-transparent file:px-3 file:py-1 file:text-sm" @change="(e) => readFile(e, 'serviceAccountJson')" />
              <Textarea id="sa" v-model="form.serviceAccountJson" rows="4" class="max-h-40 font-mono text-xs" placeholder='{ "type": "service_account", … }' required />
            </div>
          </template>
          <template v-else>
            <div class="grid gap-2"><Label for="issuer">Issuer ID</Label><Input id="issuer" v-model="form.issuerId" placeholder="57246542-96fe-1a63-e053-0824d011072a" autocomplete="off" required /></div>
            <div class="grid gap-2"><Label for="kid">Key ID</Label><Input id="kid" v-model="form.keyId" placeholder="2X9R4HXF34" autocomplete="off" required /></div>
            <div class="grid gap-2"><Label for="vendor">Vendor number</Label><Input id="vendor" v-model="form.vendorNumber" placeholder="85912345" inputmode="numeric" autocomplete="off" required /></div>
            <div class="grid gap-2">
              <Label for="p8">Private key (.p8)</Label>
              <input id="p8file" type="file" accept=".p8" class="text-sm file:mr-3 file:rounded-md file:border file:border-input file:bg-transparent file:px-3 file:py-1 file:text-sm" @change="(e) => readFile(e, 'privateKey')" />
              <Textarea id="p8" v-model="form.privateKey" rows="4" class="font-mono text-xs" placeholder="-----BEGIN PRIVATE KEY-----" required />
            </div>
          </template>
          <p v-if="error" class="text-sm text-destructive">{{ error }}</p>
        </form>
        <DialogFooter>
          <Button variant="outline" @click="adding = null">Cancel</Button>
          <Button v-if="canSkipCheck" variant="outline" :disabled="busy" title="Save now, upload reports by hand, and let the sync start once Google gives access" @click="add(true)">Save anyway</Button>
          <Button type="submit" form="add-connection" :disabled="busy">{{ busy ? "Checking…" : "Connect" }}</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>

    <Dialog :open="historyFor !== null" @update:open="(v) => !v && (historyFor = null)">
      <DialogContent>
        <DialogHeader>
          <DialogTitle>Apple full history</DialogTitle>
          <DialogDescription>
            Create a key in App Store Connect → Users and Access → Integrations → In-App Purchase, and download its .p8
            file. With it and the user links, each subscription's history is fetched back to its first purchase. The
            issuer ID is the same as the reports key's. It's stored encrypted.
          </DialogDescription>
        </DialogHeader>
        <form id="history-key" class="grid gap-4" @submit.prevent="saveHistoryKey()">
          <div class="grid gap-2"><Label for="iakid">Key ID</Label><Input id="iakid" v-model="historyForm.inAppKeyId" placeholder="2X9R4HXF34" autocomplete="off" required /></div>
          <div class="grid gap-2"><Label for="bid">Bundle ID</Label><Input id="bid" v-model="historyForm.bundleId" placeholder="com.example.app" autocomplete="off" required /></div>
          <div class="grid gap-2">
            <Label for="iap8">Private key (.p8)</Label>
            <input id="iap8file" type="file" accept=".p8" class="text-sm file:mr-3 file:rounded-md file:border file:border-input file:bg-transparent file:px-3 file:py-1 file:text-sm" @change="readHistoryKey" />
            <Textarea id="iap8" v-model="historyForm.inAppPrivateKey" rows="4" class="font-mono text-xs" placeholder="-----BEGIN PRIVATE KEY-----" required />
          </div>
          <p v-if="historyError" class="text-sm text-destructive">{{ historyError }}</p>
        </form>
        <DialogFooter>
          <Button variant="outline" @click="historyFor = null">Cancel</Button>
          <Button type="submit" form="history-key" :disabled="busy">{{ busy ? "Checking…" : "Save" }}</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>

    <Dialog :open="resumeFor !== null" @update:open="(v) => !v && (resumeFor = null)">
      <DialogContent>
        <DialogHeader>
          <DialogTitle>Start syncing {{ resumeFor?.name }} again</DialogTitle>
          <DialogDescription>
            Its API key was deleted when syncing stopped. Add a ChartMogul API key (ChartMogul → Profile → API keys;
            read-only is enough) and it fetches the links again, daily. It's stored encrypted.
          </DialogDescription>
        </DialogHeader>
        <form id="resume-key" class="grid gap-4" @submit.prevent="resume()">
          <div class="grid gap-2"><Label for="cmresume">API key</Label><Input id="cmresume" v-model="resumeKey" type="password" autocomplete="off" required /></div>
          <p v-if="resumeError" class="text-sm text-destructive">{{ resumeError }}</p>
        </form>
        <DialogFooter>
          <Button variant="outline" @click="resumeFor = null">Cancel</Button>
          <Button type="submit" form="resume-key" :disabled="busy">{{ busy ? "Checking…" : "Start again" }}</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </div>
</template>
