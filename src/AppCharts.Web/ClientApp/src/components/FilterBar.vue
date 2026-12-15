<script setup>
// Shared filters, in one row above the charts
import { useFilters } from "@/stores/filters";
import { Tabs, TabsList, TabsTrigger } from "@/components/ui/tabs";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";

defineProps({ showInterval: { type: Boolean, default: true }, showRange: { type: Boolean, default: true } });
const f = useFilters();
</script>

<template>
  <div class="flex flex-wrap items-center gap-2">
    <Select v-if="showRange" v-model="f.range">
      <SelectTrigger class="w-40" aria-label="Date range"><SelectValue /></SelectTrigger>
      <SelectContent>
        <SelectItem value="3m">Last 3 months</SelectItem>
        <SelectItem value="6m">Last 6 months</SelectItem>
        <SelectItem value="12m">Last 12 months</SelectItem>
        <SelectItem value="24m">Last 24 months</SelectItem>
        <SelectItem value="36m">Last 36 months</SelectItem>
        <SelectItem value="all">All time</SelectItem>
      </SelectContent>
    </Select>
    <Tabs v-if="showInterval" v-model="f.interval">
      <TabsList>
        <TabsTrigger value="day">Day</TabsTrigger>
        <TabsTrigger value="week">Week</TabsTrigger>
        <TabsTrigger value="month">Month</TabsTrigger>
      </TabsList>
    </Tabs>
    <Tabs v-model="f.basis">
      <TabsList>
        <TabsTrigger value="gross" title="What customers paid: the store price including GST/VAT for Apple and Google (Google without it under ChartMogul rules), excluding listed tax for Stripe">Gross</TabsTrigger>
        <TabsTrigger value="net" title="What reached you after store and processor fees">Net</TabsTrigger>
      </TabsList>
    </Tabs>
    <Tabs v-model="f.mode">
      <TabsList>
        <TabsTrigger value="linked" title="One person across Apple, Google and Stripe, linked by your app's user id">Linked</TabsTrigger>
        <TabsTrigger value="chartMogul" title="ChartMogul's rules, for checking numbers against it">ChartMogul rules</TabsTrigger>
      </TabsList>
    </Tabs>
    <slot />
  </div>
</template>
