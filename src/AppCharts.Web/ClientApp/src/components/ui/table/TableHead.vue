<script setup>
import { cn } from "@/lib/utils";

const props = defineProps({ class: { type: null, required: false } });
</script>

<template>
  <th :class="cn('text-muted-foreground h-10 px-2 text-left align-middle font-medium whitespace-nowrap', props.class)">
    <slot />
  </th>
</template>
