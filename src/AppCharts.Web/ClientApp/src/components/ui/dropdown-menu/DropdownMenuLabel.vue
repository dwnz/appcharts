<script setup>
import { DropdownMenuLabel } from "reka-ui";
import { cn } from "@/lib/utils";

const props = defineProps({ class: { type: null, required: false } });
</script>

<template>
  <DropdownMenuLabel data-slot="dropdown-menu-label" :class="cn('text-muted-foreground px-2 py-1.5 text-xs font-medium', props.class)">
    <slot />
  </DropdownMenuLabel>
</template>
