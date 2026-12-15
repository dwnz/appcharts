<script setup>
// One chart component for the app's three forms: line (one or a few series over time), stacked area (a total split by
// source) and stacked bar (MRR movements, positive above zero and negative below). Always one y-axis.
// Hover: a crosshair with a tooltip listing every series at that date.
// trend: a dashed straight line through each line (or through the total of a stacked area), from lib/trend.js.
import { computed } from "vue";
import { CurveType } from "@unovis/ts";
import { fitTrend } from "@/lib/trend";
import { VisXYContainer, VisLine, VisArea, VisStackedBar, VisAxis, VisCrosshair, VisTooltip } from "@unovis/vue";

const props = defineProps({
  type: { type: String, default: "line" }, // line | area | bar
  // [{ key, label, color }], in stacking order (first = bottom of the stack, or nearest zero for bars)
  series: { type: Array, required: true },
  // [{ date: "2026-01-01", [key]: number }]
  data: { type: Array, required: true },
  format: { type: Function, default: (v) => String(v) },
  // Exact values in the tooltip (the axis can use a compact format)
  tooltipFormat: { type: Function, default: null },
  formatDate: { type: Function, default: (d) => d },
  height: { type: Number, default: 280 },
  // Legend order as series keys; defaults to top of the stack first
  legend: { type: Array, default: null },
  trend: { type: Boolean, default: false },
});

const legendItems = computed(() =>
  props.legend ? props.legend.map((k) => props.series.find((s) => s.key === k)).filter(Boolean) : [...props.series].reverse(),
);

// One trend per line; a stacked area's is through its total. Not for bars (flows, positive and negative).
const trends = computed(() => {
  if (!props.trend || props.type === "bar" || !props.data.length) return [];
  const targets = props.type === "area"
    ? [{ key: "total", label: "Total", color: "var(--muted-foreground)", value: (d) => props.series.reduce((a, s) => a + (d[s.key] ?? 0), 0) }]
    : props.series.map((s) => ({ key: s.key, label: s.label, color: s.color, value: (d) => d[s.key] ?? 0 }));
  return targets
    .map((t) => ({ ...t, fit: fitTrend(props.data.map(t.value)) }))
    .filter((t) => t.fit);
});
const chartData = computed(() =>
  trends.value.length
    ? props.data.map((d, i) => Object.assign({ ...d }, ...trends.value.map((t) => ({ [`__trend_${t.key}`]: t.fit.at(i) }))))
    : props.data);
const trendYs = computed(() => trends.value.map((t) => (d) => d[`__trend_${t.key}`]));
const trendColor = (_, i) => trends.value[i]?.color;
// The crosshair's dots: the series first, then the trend lines
const crosshairColor = (_, i) => (i < colors.value.length ? colors.value[i] : trends.value[i - colors.value.length]?.color);

const x = (d, i) => i;
const ys = computed(() => props.series.map((s) => (d) => d[s.key] ?? 0));
const colors = computed(() => props.series.map((s) => s.color));
const colorAt = (_, i) => colors.value[i];

const tickFormat = (i) => {
  const d = props.data[Math.round(i)];
  return d ? props.formatDate(d.date) : "";
};
const numTicks = computed(() => Math.min(props.data.length, 8));

function tooltip(d) {
  if (!d) return "";
  const rows = legendItems.value
    .map(
      (s) =>
        `<div style="display:flex;align-items:center;gap:8px;justify-content:space-between">
           <span style="display:flex;align-items:center;gap:6px"><span style="width:8px;height:8px;border-radius:2px;background:${s.color}"></span>${s.label}</span>
           <span style="font-variant-numeric:tabular-nums;font-weight:500">${(props.tooltipFormat ?? props.format)(d[s.key] ?? 0)}</span>
         </div>`,
    )
    .join("") +
    [...trends.value]
      .sort((a, b) => legendItems.value.findIndex((s) => s.key === a.key) - legendItems.value.findIndex((s) => s.key === b.key))
      .filter((t) => d[`__trend_${t.key}`] !== undefined)
      .map(
        (t) =>
          `<div style="display:flex;align-items:center;gap:8px;justify-content:space-between;color:var(--muted-foreground)">
             <span style="display:flex;align-items:center;gap:6px"><span style="width:8px;border-top:2px dashed ${t.color}"></span>Trend${trends.value.length > 1 ? ` (${t.label})` : ""}</span>
             <span style="font-variant-numeric:tabular-nums">${(props.tooltipFormat ?? props.format)(d[`__trend_${t.key}`])}</span>
           </div>`,
      )
      .join("");
  return `<div style="font-size:12px;min-width:160px;display:grid;gap:4px">
            <div style="color:var(--muted-foreground)">${props.formatDate(d.date)}</div>${rows}</div>`;
}
</script>

<template>
  <div data-chart>
    <div v-if="series.length > 1 || trends.length" class="mb-3 flex flex-wrap gap-x-4 gap-y-1 text-xs text-muted-foreground">
      <template v-if="series.length > 1">
        <span v-for="s in legendItems" :key="s.key" class="flex items-center gap-1.5">
          <span class="inline-block size-2.5 rounded-sm" :style="{ background: s.color }" />
          {{ s.label }}
        </span>
      </template>
      <span v-if="trends.length" class="flex items-center gap-1.5">
        <span class="inline-block w-4 border-t-2 border-dashed" :style="{ borderColor: trends.length === 1 ? trends[0].color : 'var(--muted-foreground)' }" />
        {{ trends.length > 1 ? "Trends" : "Trend" }}
      </span>
    </div>
    <VisXYContainer :data="chartData" :height="height" :margin="{ top: 8, right: 8, bottom: 0, left: 8 }">
      <VisLine v-if="type === 'line'" :x="x" :y="ys" :color="colorAt" :line-width="2" :curve-type="CurveType.Linear" />
      <VisArea v-if="type === 'area'" :x="x" :y="ys" :color="colorAt" :opacity="0.85" :curve-type="CurveType.Linear" />
      <VisStackedBar
        v-if="type === 'bar'"
        :x="x"
        :y="ys"
        :color="colorAt"
        :rounded-corners="4"
        :bar-padding="0.3"
      />
      <VisLine
        v-if="trends.length"
        :x="x"
        :y="trendYs"
        :color="trendColor"
        :line-width="1.5"
        :line-dash-array="[6, 4]"
        :curve-type="CurveType.Linear"
      />
      <VisAxis type="x" :tick-format="tickFormat" :num-ticks="numTicks" :grid-line="false" :domain-line="false" />
      <VisAxis type="y" :tick-format="(v) => format(v)" :num-ticks="5" :domain-line="false" />
      <VisCrosshair :template="tooltip" :color="crosshairColor" />
      <VisTooltip />
    </VisXYContainer>
  </div>
</template>
