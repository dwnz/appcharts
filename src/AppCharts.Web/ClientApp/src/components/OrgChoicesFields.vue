<script setup>
// How an app counts its numbers, and its sync and calendar choices, for setup, a new app and Settings. The model is
// an object with the API's field names; each default is how appcharts has always counted.
import { Label } from "@/components/ui/label";
import { Input } from "@/components/ui/input";
import { Switch } from "@/components/ui/switch";

const props = defineProps({
  // "counting", "schedule" or "all"
  part: { type: String, default: "all" },
  disabled: Boolean,
  // Labels ids, so two copies on one page don't clash
  idPrefix: { type: String, default: "choice" },
});
const choices = defineModel({ type: Object, required: true });

const hours = Array.from({ length: 24 }, (_, h) => h);
const hourLabel = (h) => `${String(h).padStart(2, "0")}:00`;
const selectClass = "border-input dark:bg-input/30 flex h-9 w-full rounded-md border bg-transparent px-3 py-1 text-base shadow-xs outline-none focus-visible:border-ring focus-visible:ring-ring/50 focus-visible:ring-[3px] disabled:cursor-not-allowed disabled:opacity-50 md:text-sm";
const id = (name) => `${props.idPrefix}-${name}`;
</script>

<template>
  <template v-if="part !== 'schedule'">
    <div class="grid gap-2">
      <Label :for="id('retry')">Failed renewals</Label>
      <select :id="id('retry')" v-model="choices.paymentRetryChurn" :class="selectClass" :disabled="disabled">
        <option value="periodEnd">Churn when the paid period ends</option>
        <option value="storeGivesUp">Keep until the store gives up</option>
      </select>
      <p class="text-xs text-muted-foreground">
        While Apple, Google or Stripe retry a payment that failed. Churning when the period ends shows lost subscribers
        sooner, and the churn is undone if the store collects. Keeping them until the store gives up is how ChartMogul
        counts. The ChartMogul view always uses ChartMogul's rule.
      </p>
    </div>
    <div class="grid gap-2">
      <div class="flex items-center gap-3">
        <Switch :id="id('pending')" v-model="choices.countPendingSales" :disabled="disabled" />
        <Label :for="id('pending')">Count pending sales</Label>
      </div>
      <p class="text-xs text-muted-foreground">
        Payments your app backend has seen that aren't in Apple's or Google's own data yet. Off: they count once the
        store's data has them, usually a day or two later.
      </p>
    </div>
    <div class="grid gap-2">
      <div class="flex items-center gap-3">
        <Switch :id="id('refunds')" v-model="choices.refundRemovesMrr" :disabled="disabled" />
        <Label :for="id('refunds')">Full refunds remove MRR</Label>
      </div>
      <p class="text-xs text-muted-foreground">
        A full refund or chargeback takes the subscription's MRR away from that day. Off: it counts until its paid period
        ends. Partial refunds never remove MRR, and the ChartMogul view never does.
      </p>
    </div>
    <div class="grid gap-2">
      <Label :for="id('grace')">Late renewal grace</Label>
      <div class="flex items-center gap-2">
        <Input :id="id('grace')" v-model.number="choices.renewalGraceDays" type="number" min="0" max="14" step="1" class="w-20" :disabled="disabled" />
        <span class="text-sm text-muted-foreground">days</span>
      </div>
      <p class="text-xs text-muted-foreground">
        How long an active subscription stays counted after its period ends while the renewal comes through, rather than
        churning and coming back the next day. 0 to 14.
      </p>
    </div>
    <div class="grid gap-4 sm:grid-cols-2">
      <div class="grid gap-2">
        <Label :for="id('mode')">Default view</Label>
        <select :id="id('mode')" v-model="choices.defaultMode" :class="selectClass" :disabled="disabled">
          <option value="linked">Linked</option>
          <option value="chartMogul">ChartMogul rules</option>
        </select>
      </div>
      <div class="grid gap-2">
        <Label :for="id('basis')">Default amounts</Label>
        <select :id="id('basis')" v-model="choices.defaultBasis" :class="selectClass" :disabled="disabled">
          <option value="gross">Gross</option>
          <option value="net">Net</option>
        </select>
      </div>
      <p class="text-xs text-muted-foreground sm:col-span-2">
        What the page filters start on. Linked counts a person who pays on more than one store as one customer; net is
        after store and payment fees. Once someone picks another, their browser remembers it.
      </p>
    </div>
  </template>

  <template v-if="part !== 'counting'">
    <div class="grid gap-2">
      <Label :for="id('auto')">Syncing</Label>
      <select :id="id('auto')" v-model="choices.autoSync" :class="selectClass" :disabled="disabled">
        <option :value="true">Automatic, every day</option>
        <option :value="false">Only when I click Sync now</option>
      </select>
      <p class="text-xs text-muted-foreground">
        Automatic syncs each connection every day and reads your app backend's feed every few minutes. Manual waits for
        Sync now on the Connections page; a new connection still imports its history straight away.
      </p>
    </div>
    <div class="grid gap-4 sm:grid-cols-2">
      <div class="grid gap-2">
        <Label :for="id('hour')">Daily sync</Label>
        <select :id="id('hour')" v-model.number="choices.dailySyncHour" :class="selectClass" :disabled="disabled || !choices.autoSync">
          <option v-for="h in hours" :key="h" :value="h">From {{ hourLabel(h) }}</option>
        </select>
      </div>
      <div class="grid gap-2">
        <Label :for="id('week')">Weeks start on</Label>
        <select :id="id('week')" v-model="choices.weekStart" :class="selectClass" :disabled="disabled">
          <option value="monday">Monday</option>
          <option value="sunday">Sunday</option>
        </select>
      </div>
      <p class="text-xs text-muted-foreground sm:col-span-2">
        The daily sync runs in the app's time zone. Too early and Apple's and Google's reports for the day before may not
        be out yet. Weekly charts start each week on the day you pick.
      </p>
    </div>
  </template>
</template>
