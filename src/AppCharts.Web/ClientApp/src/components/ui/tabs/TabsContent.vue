<script setup>
import { TabsContent } from "reka-ui";
import { cn } from "@/lib/utils";

const props = defineProps({ value: { type: null, required: true }, class: { type: null } });
</script>

<template>
  <TabsContent data-slot="tabs-content" :value="props.value" :class="cn('flex-1 outline-none', props.class)">
    <slot />
  </TabsContent>
</template>
