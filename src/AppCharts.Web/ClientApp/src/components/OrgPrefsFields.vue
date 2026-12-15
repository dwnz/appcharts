<script setup>
// Reporting currency and time zone, for setup and Settings
import { computed } from "vue";
import { Label } from "@/components/ui/label";

const props = defineProps({ currencies: { type: Array, default: () => [] }, disabled: Boolean });
const currency = defineModel("currency", { type: String });
const timeZone = defineModel("timeZone", { type: String });

const zones = computed(() => {
  const list = typeof Intl.supportedValuesOf === "function" ? Intl.supportedValuesOf("timeZone") : [];
  return timeZone.value && !list.includes(timeZone.value) ? [timeZone.value, ...list] : list;
});
const currencyName = (c) => new Intl.DisplayNames(undefined, { type: "currency" }).of(c) ?? c;
const selectClass = "border-input dark:bg-input/30 flex h-9 w-full rounded-md border bg-transparent px-3 py-1 text-base shadow-xs outline-none focus-visible:border-ring focus-visible:ring-ring/50 focus-visible:ring-[3px] disabled:cursor-not-allowed disabled:opacity-50 md:text-sm";
</script>

<template>
  <div class="grid gap-2">
    <Label for="currency">Reporting currency</Label>
    <select id="currency" v-model="currency" :class="selectClass" :disabled="disabled">
      <option v-for="c in props.currencies" :key="c" :value="c">{{ c }} · {{ currencyName(c) }}</option>
    </select>
  </div>
  <div class="grid gap-2">
    <Label for="tz">Time zone</Label>
    <select id="tz" v-model="timeZone" :class="selectClass" :disabled="disabled">
      <option v-for="z in zones" :key="z" :value="z">{{ z.replaceAll("_", " ") }}</option>
    </select>
    <p class="text-xs text-muted-foreground">Days, months and the daily sync follow this time zone.</p>
  </div>
</template>
