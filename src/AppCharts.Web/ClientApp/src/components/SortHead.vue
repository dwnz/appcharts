<script setup>
// A table header that sorts its column (see lib/sort.js)
import { computed } from "vue";
import { ArrowDown, ArrowUp, ArrowUpDown } from "lucide-vue-next";
import { TableHead } from "@/components/ui/table";
import { cn } from "@/lib/utils";

const props = defineProps({ sort: { type: Object, required: true }, col: { type: String, required: true }, class: { type: null, required: false } });
const dir = computed(() => (props.sort.key === props.col ? props.sort.dir : null));
const right = computed(() => String(props.class ?? "").includes("text-right"));
const next = computed(() => (dir.value === "asc" ? "descending" : dir.value === "desc" ? "the original order" : "ascending"));
</script>

<template>
  <TableHead :class="props.class" :aria-sort="dir === 'asc' ? 'ascending' : dir === 'desc' ? 'descending' : undefined">
    <button
      type="button"
      :class="cn('-mx-1 inline-flex cursor-pointer items-center gap-1 rounded px-1 hover:text-foreground focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring/50', dir && 'text-foreground', right && 'flex-row-reverse')"
      :title="`Sort ${next}`"
      @click="sort.toggle(col)"
    >
      <slot />
      <ArrowUp v-if="dir === 'asc'" class="size-3.5 shrink-0" />
      <ArrowDown v-else-if="dir === 'desc'" class="size-3.5 shrink-0" />
      <ArrowUpDown v-else class="size-3.5 shrink-0 opacity-40" />
    </button>
  </TableHead>
</template>
