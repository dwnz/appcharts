<script setup>
// A pie for one whole split into a few parts (<= 6). Slices are separated by a gap in the card's colour, carry their
// share where it fits, and show name, value and share on hover. The figures also go in a table beside it.
import { computed, ref } from "vue";

const props = defineProps({
  // [{ key, label, value, color }], in a fixed order (colour follows the part, never its size)
  parts: { type: Array, required: true },
  format: { type: Function, default: (v) => String(v) },
  size: { type: Number, default: 240 },
});

const hovered = ref(null);
const pointer = ref({ x: 0, y: 0 });
function move(e) {
  const box = e.currentTarget.getBoundingClientRect();
  pointer.value = { x: e.clientX - box.left, y: e.clientY - box.top };
}
const total = computed(() => props.parts.reduce((a, p) => a + Math.max(0, p.value), 0));
const r = computed(() => props.size / 2 - 4);
const c = computed(() => props.size / 2);

const slices = computed(() => {
  let angle = -Math.PI / 2;
  return props.parts
    .filter((p) => p.value > 0)
    .map((p) => {
      const share = total.value ? p.value / total.value : 0;
      const start = angle;
      const end = angle + share * Math.PI * 2;
      angle = end;
      const mid = (start + end) / 2;
      const point = (a, radius) => [c.value + radius * Math.cos(a), c.value + radius * Math.sin(a)];
      const [x1, y1] = point(start, r.value);
      const [x2, y2] = point(end, r.value);
      const d = share >= 0.9999
        ? `M ${c.value} ${c.value - r.value} A ${r.value} ${r.value} 0 1 1 ${c.value - 0.01} ${c.value - r.value} Z`
        : `M ${c.value} ${c.value} L ${x1} ${y1} A ${r.value} ${r.value} 0 ${end - start > Math.PI ? 1 : 0} 1 ${x2} ${y2} Z`;
      const [lx, ly] = point(mid, r.value * 0.62);
      return { ...p, share, d, lx, ly };
    });
});
const pct = (s) => `${Math.round(s * 100)}%`;
const label = computed(() => slices.value.map((s) => `${s.label} ${pct(s.share)}`).join(", "));
</script>

<template>
  <div class="relative inline-block" :style="{ width: `${size}px`, height: `${size}px` }">
    <svg :width="size" :height="size" :viewBox="`0 0 ${size} ${size}`" role="img" :aria-label="label" @mousemove="move">
      <circle v-if="!slices.length" :cx="c" :cy="c" :r="r" fill="var(--muted)" />
      <g v-for="s in slices" :key="s.key" @mouseenter="hovered = s" @mouseleave="hovered = null">
        <path :d="s.d" :fill="s.color" stroke="var(--card)" stroke-width="2" stroke-linejoin="round"
              :opacity="hovered && hovered.key !== s.key ? 0.55 : 1" class="transition-opacity" />
        <text v-if="s.share >= 0.08" :x="s.lx" :y="s.ly" text-anchor="middle" dominant-baseline="central"
              class="pointer-events-none fill-white text-sm font-semibold" style="paint-order: stroke" stroke="rgb(0 0 0 / 0.25)" stroke-width="2">
          {{ pct(s.share) }}
        </text>
      </g>
    </svg>
    <div v-if="hovered" class="pointer-events-none absolute z-10 whitespace-nowrap rounded-md border bg-popover px-3 py-2 text-sm shadow-md"
         :style="{ left: `${pointer.x + 14}px`, top: `${pointer.y + 14}px` }">
      <div class="flex items-center gap-2 font-medium">
        <span class="inline-block size-2.5 rounded-full" :style="{ background: hovered.color }" />{{ hovered.label }}
      </div>
      <div class="tabular-nums text-muted-foreground">{{ format(hovered.value) }} · {{ pct(hovered.share) }}</div>
    </div>
  </div>
</template>
