<script setup>
import { onUnmounted, ref } from "vue";
import { api } from "@/lib/api";
import { useLoad } from "@/composables/useLoad";
import { count, dateTime } from "@/lib/format";
import { Badge } from "@/components/ui/badge";
import { Card, CardContent } from "@/components/ui/card";

const runs = useLoad(() => api("/api/syncruns?limit=100"), ref(0));
const timer = setInterval(() => runs.reload(), 5000);
onUnmounted(() => clearInterval(timer));
const open = ref(new Set());
const statusVariant = { running: "secondary", succeeded: "default", failed: "destructive" };
function toggle(id) {
  const s = new Set(open.value);
  s.has(id) ? s.delete(id) : s.add(id);
  open.value = s;
}
</script>

<template>
  <div class="grid gap-6">
    <div>
      <h1 class="text-2xl font-semibold">Sync log</h1>
      <p class="text-sm text-muted-foreground">Every import, newest first. Click a run to see its log.</p>
    </div>
    <p v-if="runs.error.value" class="text-sm text-destructive">{{ runs.error.value }}</p>
    <Card class="py-0">
      <CardContent class="divide-y px-0">
        <div v-for="r in runs.data.value ?? []" :key="r.id" class="cursor-pointer px-4 py-3" @click="toggle(r.id)">
          <div class="flex flex-wrap items-center gap-2 text-sm">
            <Badge :variant="statusVariant[r.status]">{{ r.status }}</Badge>
            <span class="font-medium">{{ r.connectionName ?? "–" }}</span>
            <span class="text-muted-foreground">{{ r.kind }}</span>
            <span class="text-muted-foreground">{{ dateTime(r.started) }}</span>
            <span class="ml-auto text-muted-foreground">{{ count(r.fetched) }} fetched · {{ count(r.changed) }} new or changed</span>
          </div>
          <p v-if="r.error" class="mt-1 text-sm text-destructive">{{ r.error }}</p>
          <pre v-if="open.has(r.id) && r.log" class="mt-2 overflow-x-auto rounded-md bg-muted p-3 text-xs whitespace-pre-wrap">{{ r.log }}</pre>
        </div>
      </CardContent>
    </Card>
  </div>
</template>
