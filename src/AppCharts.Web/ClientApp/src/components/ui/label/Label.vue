<script setup>
import { Label } from "reka-ui";
import { cn } from "@/lib/utils";

const props = defineProps({ for: { type: String, required: false }, class: { type: null, required: false } });
</script>

<template>
  <Label
    data-slot="label"
    :for="props.for"
    :class="cn('flex items-center gap-2 text-sm leading-none font-medium select-none', props.class)"
  >
    <slot />
  </Label>
</template>
