<script setup>
import { computed } from "vue";
import { ArrowDownRight, ArrowUpRight } from "lucide-vue-next";
import { Card, CardContent } from "@/components/ui/card";

const props = defineProps({
  label: String,
  value: Number,
  previous: { type: Number, default: null },
  format: { type: Function, default: (v) => String(v) },
  // For churn, down is good
  lowerIsBetter: { type: Boolean, default: false },
  hint: { type: String, default: "" },
});

const change = computed(() => {
  if (props.previous === null || props.previous === undefined || props.previous === 0) return null;
  return (props.value - props.previous) / Math.abs(props.previous);
});
const good = computed(() => change.value !== null && (props.lowerIsBetter ? change.value < 0 : change.value > 0));
</script>

<template>
  <Card class="gap-2 py-4">
    <CardContent class="px-4">
      <div class="text-sm text-muted-foreground">{{ label }}</div>
      <div class="mt-1 text-2xl font-semibold tabular-nums">{{ format(value) }}</div>
      <div class="mt-1 flex h-5 items-center gap-1 text-xs text-muted-foreground">
        <template v-if="change !== null && Math.abs(change) >= 0.0005">
          <component :is="change > 0 ? ArrowUpRight : ArrowDownRight" class="size-3.5" :class="good ? 'text-emerald-600' : 'text-red-600'" />
          <span :class="good ? 'text-emerald-700 dark:text-emerald-400' : 'text-red-700 dark:text-red-400'">
            {{ (Math.abs(change) * 100).toFixed(1) }}%
          </span>
          <span>{{ hint }}</span>
        </template>
        <span v-else-if="hint && previous !== null">no change {{ hint }}</span>
      </div>
    </CardContent>
  </Card>
</template>
