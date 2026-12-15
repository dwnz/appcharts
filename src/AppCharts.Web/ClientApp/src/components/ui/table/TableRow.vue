<script setup>
import { cn } from "@/lib/utils";

const props = defineProps({ class: { type: null, required: false } });
</script>

<template>
  <tr :class="cn('hover:bg-muted/50 border-b transition-colors', props.class)">
    <slot />
  </tr>
</template>
