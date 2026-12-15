<script setup>
import { computed, watch } from "vue";
import { refDebounced, useSessionStorage, useStorage } from "@vueuse/core";
import { api, query } from "@/lib/api";
import { useLoad } from "@/composables/useLoad";
import { count, dateOnly, money, prefs, sourceLabel } from "@/lib/format";
import { sortState } from "@/lib/sort";
import SortHead from "@/components/SortHead.vue";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Switch } from "@/components/ui/switch";
import { Label } from "@/components/ui/label";
import { Table, TableBody, TableCell, TableHeader, TableRow } from "@/components/ui/table";

// Search and page last through a refresh, until the tab closes; the rest is kept between visits
const search = useSessionStorage("appcharts.customers.search", "");
const debounced = refDebounced(search, 300);
const activeOnly = useStorage("appcharts.customers.activeOnly", false);
const page = useSessionStorage("appcharts.customers.page", 1);
// Sorted by the server, as the list is paged; back to page 1 on each change
const sort = sortState(() => (page.value = 1), "customers", ["customer", "source", "status", "user", "firstSeen", "mrr", "totalPaid"]);
const params = computed(() => ({
  search: debounced.value, activeOnly: activeOnly.value, page: page.value, pageSize: 50,
  ...(sort.key ? { sort: sort.key, dir: sort.dir } : {}),
}));
const list = useLoad(() => api(`/api/customers?${query(params.value)}`), params);
const pages = computed(() => Math.max(1, Math.ceil((list.data.value?.total ?? 0) / 50)));
// A page saved before the list shrank
watch(pages, (n) => list.data.value && page.value > n && (page.value = n));

const statusVariant = { active: "default", trialing: "secondary", churned: "outline", lead: "outline" };
</script>

<template>
  <div class="grid gap-6">
    <div>
      <h1 class="text-2xl font-semibold">Customer list</h1>
      <p class="text-sm text-muted-foreground">One row per customer per source. MRR is today's, in {{ prefs.currency }}.</p>
    </div>
    <div class="flex flex-wrap items-center gap-4">
      <Input v-model="search" placeholder="Search email, name, store id or user id" class="max-w-sm" @input="page = 1" />
      <div class="flex items-center gap-2">
        <Switch id="active" v-model="activeOnly" @update:model-value="page = 1" />
        <Label for="active">Paying only</Label>
      </div>
      <span class="text-sm text-muted-foreground">{{ count(list.data.value?.total) }} customers</span>
    </div>
    <p v-if="list.error.value" class="text-sm text-destructive">{{ list.error.value }}</p>
    <Card class="py-0">
      <CardContent class="px-0">
        <Table>
          <TableHeader>
            <TableRow>
              <SortHead :sort="sort" col="customer">Customer</SortHead>
              <SortHead :sort="sort" col="source">Source</SortHead>
              <SortHead :sort="sort" col="status">Status</SortHead>
              <SortHead :sort="sort" col="user">User</SortHead>
              <SortHead :sort="sort" col="firstSeen">First seen</SortHead>
              <SortHead :sort="sort" col="mrr" class="text-right">MRR</SortHead>
              <SortHead :sort="sort" col="totalPaid" class="text-right">Total paid</SortHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            <TableRow v-for="c in list.data.value?.items ?? []" :key="c.id" class="cursor-pointer" @click="$router.push(`/customers/${c.id}`)">
              <TableCell>
                <div class="font-medium">{{ c.email || c.name || c.externalId }}</div>
                <div v-if="c.email && c.name" class="text-xs text-muted-foreground">{{ c.name }}</div>
              </TableCell>
              <TableCell>{{ sourceLabel[c.source] }}</TableCell>
              <TableCell><Badge :variant="statusVariant[c.status]">{{ c.status }}</Badge></TableCell>
              <TableCell class="tabular-nums">{{ c.appUserId ?? "–" }}</TableCell>
              <TableCell>{{ dateOnly(c.firstSeen) }}</TableCell>
              <TableCell class="text-right tabular-nums">{{ money(c.mrr) }}</TableCell>
              <TableCell class="text-right tabular-nums">{{ money(c.totalPaid) }}</TableCell>
            </TableRow>
          </TableBody>
        </Table>
      </CardContent>
    </Card>
    <div class="flex items-center justify-end gap-2">
      <Button variant="outline" size="sm" :disabled="page <= 1" @click="page--">Previous</Button>
      <span class="text-sm text-muted-foreground">Page {{ page }} of {{ pages }}</span>
      <Button variant="outline" size="sm" :disabled="page >= pages" @click="page++">Next</Button>
    </div>
  </div>
</template>
