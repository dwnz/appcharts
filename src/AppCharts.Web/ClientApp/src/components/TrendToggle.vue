<script setup>
// Turns the charts' trend lines on and off (kept between visits)
import { useFilters } from "@/stores/filters";
import { Label } from "@/components/ui/label";
import { Switch } from "@/components/ui/switch";

const f = useFilters();
</script>

<template>
  <div class="flex items-center gap-2" title="A straight line fitted through the chart (least squares), from its first non-zero value">
    <Switch id="trend" v-model="f.trend" />
    <Label for="trend">Trend line</Label>
  </div>
</template>
