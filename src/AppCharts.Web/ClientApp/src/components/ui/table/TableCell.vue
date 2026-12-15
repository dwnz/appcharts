<script setup>
import { cn } from "@/lib/utils";

const props = defineProps({ class: { type: null, required: false } });
</script>

<template>
  <td :class="cn('p-2 align-middle whitespace-nowrap', props.class)">
    <slot />
  </td>
</template>
