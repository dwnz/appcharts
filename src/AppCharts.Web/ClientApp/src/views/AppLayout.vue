<script setup>
import { reactive, ref } from "vue";
import { useRouter } from "vue-router";
import {
  BarChart3, CalendarClock, CalendarX, MessageSquareText, Gauge, LineChart, LogOut, Plug, Repeat, Settings, TrendingDown, UserCheck, Users, Wallet, Sparkles, ScrollText,
  Layers, PieChart as PieChartIcon, Landmark, GitCompareArrows, Scale, FileDown,
} from "lucide-vue-next";
import { useAuth } from "@/stores/auth";
import { useFilters } from "@/stores/filters";
import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import OrgPrefsFields from "@/components/OrgPrefsFields.vue";
import OrgChoicesFields from "@/components/OrgChoicesFields.vue";
import { defaultChoices } from "@/lib/orgChoices";
import { api } from "@/lib/api";
import { prefs, setPrefs } from "@/lib/format";

const auth = useAuth();
const router = useRouter();

// The app's name, currency and time zone, for labels and formatting everywhere
const filters = useFilters();
api("/api/org").then((o) => {
  setPrefs(o);
  filters.setDefaults(o);
}).catch(() => {});

// Each app is its own set of connections and numbers; a login can belong to several
const apps = ref([]);
const loadApps = () => api("/api/apps").then((a) => (apps.value = a)).catch(() => {});
loadApps();
const current = () => apps.value.find((a) => a.current)?.id;
const AddApp = "add";

async function pick(e) {
  const value = e.target.value;
  if (value === AddApp) {
    e.target.value = String(current() ?? "");
    newApp.name = "";
    newApp.reportingCurrency = prefs.currency;
    newApp.timeZone = prefs.timeZone;
    newApp.error = "";
    Object.assign(newChoices, defaultChoices());
    adding.value = true;
    if (currencies.value.length <= 1) api("/api/org/options").then((o) => (currencies.value = o.currencies)).catch(() => {});
    return;
  }
  // A new login for the chosen app; reload so every page starts from that app's data
  await api("/api/auth/switch", { method: "POST", body: { appId: Number(value) } });
  location.assign("/");
}

const adding = ref(false);
const currencies = ref([prefs.currency]);
const newApp = reactive({ name: "", reportingCurrency: prefs.currency, timeZone: prefs.timeZone, error: "", busy: false });
const newChoices = reactive(defaultChoices());

async function createApp() {
  newApp.busy = true;
  newApp.error = "";
  try {
    const session = await api("/api/apps", {
      method: "POST",
      body: { name: newApp.name, reportingCurrency: newApp.reportingCurrency, timeZone: newApp.timeZone, ...newChoices },
    });
    auth.accept(session);
    location.assign("/connections");
  } catch (e) {
    newApp.error = e.message;
    newApp.busy = false;
  }
}

const groups = [
  { title: "", items: [{ to: "/", label: "Dashboard", icon: Gauge }] },
  {
    title: "Revenue",
    items: [
      { to: "/mrr", label: "MRR", icon: LineChart },
      { to: "/arr", label: "ARR", icon: BarChart3 },
      { to: "/movements", label: "MRR movements", icon: Repeat },
      { to: "/arpa", label: "ARPA", icon: Wallet },
      { to: "/payouts", label: "Payouts", icon: Landmark },
    ],
  },
  {
    title: "Subscribers",
    items: [
      { to: "/subscriptions", label: "Subscriptions", icon: CalendarClock },
      { to: "/platforms", label: "Platforms", icon: PieChartIcon },
      { to: "/plans", label: "Plans", icon: Layers },
      { to: "/customers-count", label: "Customers", icon: UserCheck },
      { to: "/trials", label: "Trials", icon: Sparkles },
      { to: "/churn", label: "Churn", icon: TrendingDown },
      { to: "/cancellations", label: "Cancellations", icon: CalendarX },
    ],
  },
  { title: "Data", items: [{ to: "/customers", label: "Customer list", icon: Users }, { to: "/connections", label: "Connections", icon: Plug }, { to: "/report", label: "Export report", icon: FileDown }] },
  { title: "Insights", items: [{ to: "/prompts", label: "AI prompts", icon: MessageSquareText }] },
  {
    title: "Checks",
    items: [
      { to: "/compare", label: "Compare with your app", icon: GitCompareArrows },
      { to: "/compare-chartmogul", label: "Compare with ChartMogul", icon: Scale },
      { to: "/sync", label: "Sync log", icon: ScrollText },
    ],
  },
];

async function logout() {
  await auth.logout();
  router.push({ name: "login" });
}
</script>

<template>
  <div class="flex min-h-svh">
    <aside class="sticky top-0 hidden h-svh print:hidden w-56 shrink-0 flex-col border-r bg-card md:flex">
      <div class="px-4 py-4">
        <div class="text-xs font-medium text-muted-foreground">AppCharts</div>
        <select
          aria-label="App"
          class="-mx-1 mt-0.5 w-[calc(100%+0.5rem)] cursor-pointer truncate rounded-md bg-transparent px-1 py-0.5 font-semibold outline-none hover:bg-accent focus-visible:ring-2 focus-visible:ring-ring/50"
          :value="String(current() ?? '')"
          @change="pick"
        >
          <option v-if="!apps.length" value="">{{ auth.user?.orgName }}</option>
          <option v-for="a in apps" :key="a.id" :value="String(a.id)">{{ a.current && prefs.appName ? prefs.appName : a.name }}</option>
          <option :value="AddApp">Add app…</option>
        </select>
      </div>
      <nav class="flex-1 overflow-y-auto px-2">
        <div v-for="g in groups" :key="g.title" class="mb-3">
          <div v-if="g.title" class="px-2 pb-1 text-xs font-medium text-muted-foreground">{{ g.title }}</div>
          <RouterLink
            v-for="i in g.items"
            :key="i.to"
            :to="i.to"
            class="flex items-center gap-2 rounded-md px-2 py-1.5 text-sm hover:bg-accent"
            exact-active-class="bg-accent font-medium"
          >
            <component :is="i.icon" class="size-4 text-muted-foreground" />
            {{ i.label }}
          </RouterLink>
        </div>
      </nav>
      <div class="border-t p-2">
        <RouterLink to="/settings" class="flex items-center gap-2 rounded-md px-2 py-1.5 text-sm hover:bg-accent" active-class="bg-accent font-medium">
          <Settings class="size-4 text-muted-foreground" /> Settings
        </RouterLink>
        <Button variant="ghost" size="sm" class="w-full justify-start px-2 font-normal" @click="logout">
          <LogOut class="size-4 text-muted-foreground" /> Sign out
        </Button>
        <div class="truncate px-2 pt-1 text-xs text-muted-foreground">{{ auth.user?.email }}</div>
      </div>
    </aside>
    <div class="min-w-0 flex-1">
      <nav class="flex gap-3 overflow-x-auto border-b px-4 py-2 text-sm md:hidden print:hidden">
        <RouterLink v-for="i in groups.flatMap((g) => g.items)" :key="i.to" :to="i.to" class="whitespace-nowrap" exact-active-class="font-semibold">{{ i.label }}</RouterLink>
      </nav>
      <main class="mx-auto max-w-6xl p-4 md:p-6 print:max-w-none print:p-0">
        <RouterView />
      </main>
    </div>

    <Dialog :open="adding" @update:open="(v) => (adding = v)">
      <DialogContent class="max-h-[90svh] overflow-y-auto">
        <DialogHeader>
          <DialogTitle>Add an app</DialogTitle>
          <DialogDescription>Each app has its own connections, numbers and users. You're its owner, and you can switch between apps at the top of the sidebar.</DialogDescription>
        </DialogHeader>
        <form id="add-app" class="grid gap-4" @submit.prevent="createApp">
          <div class="grid gap-2"><Label for="app-name">App name</Label><Input id="app-name" v-model="newApp.name" required /></div>
          <OrgPrefsFields v-model:currency="newApp.reportingCurrency" v-model:time-zone="newApp.timeZone" :currencies="currencies" />
          <details class="group rounded-md border px-3 py-2">
            <summary class="cursor-pointer text-sm font-medium">How numbers are counted <span class="font-normal text-muted-foreground">· optional, change any time in Settings</span></summary>
            <div class="grid gap-5 pt-4">
              <OrgChoicesFields v-model="newChoices" id-prefix="new-app" />
            </div>
          </details>
          <p v-if="newApp.error" class="text-sm text-destructive">{{ newApp.error }}</p>
        </form>
        <DialogFooter>
          <Button variant="outline" @click="adding = false">Cancel</Button>
          <Button type="submit" form="add-app" :disabled="newApp.busy">Add app</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </div>
</template>
