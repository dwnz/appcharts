<script setup>
// The table view behind every chart, so no value depends on colour or hover alone
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";

defineProps({
  columns: { type: Array, required: true }, // [{ key, label, format?, align? }]
  rows: { type: Array, required: true },
});
</script>

<template>
  <Table>
    <TableHeader>
      <TableRow>
        <TableHead v-for="c in columns" :key="c.key" :class="c.align === 'right' ? 'text-right' : ''">{{ c.label }}</TableHead>
      </TableRow>
    </TableHeader>
    <TableBody>
      <TableRow v-for="(r, i) in rows" :key="i">
        <TableCell v-for="c in columns" :key="c.key" :class="c.align === 'right' ? 'text-right tabular-nums' : ''">
          {{ c.format ? c.format(r[c.key], r) : r[c.key] }}
        </TableCell>
      </TableRow>
    </TableBody>
  </Table>
</template>
