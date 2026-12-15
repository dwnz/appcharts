import { computed, reactive, ref, toValue } from "vue";
import { useStorage } from "@vueuse/core";

// Click a column header to sort: ascending, then descending, then back to the table's own order.

// storageKey keeps the order between visits (in this browser); columns, when given, drops a saved column that's gone
export function sortState(onChange, storageKey, columns) {
  const none = { key: null, dir: null };
  const saved = storageKey ? useStorage(`appcharts.sort.${storageKey}`, none) : ref(none);
  const known = columns && (Array.isArray(columns) ? columns : Object.keys(columns));
  if (!["asc", "desc"].includes(saved.value?.dir) || (known && !known.includes(saved.value.key))) saved.value = none;

  return reactive({
    get key() {
      return saved.value.key;
    },
    get dir() {
      return saved.value.dir;
    },
    toggle(key) {
      const { key: current, dir } = saved.value;
      saved.value = current !== key ? { key, dir: "asc" } : dir === "asc" ? { key, dir: "desc" } : none;
      onChange?.();
    },
  });
}

const collator = new Intl.Collator(undefined, { numeric: true, sensitivity: "base" });
const blank = (v) => v === null || v === undefined || v === "" || (typeof v === "number" && Number.isNaN(v));

// Blanks always go last, whichever way the column is sorted
export function compareValues(a, b, dir) {
  if (blank(a) || blank(b)) return blank(a) === blank(b) ? 0 : blank(a) ? 1 : -1;
  const sign = dir === "desc" ? -1 : 1;
  if (typeof a === "number" && typeof b === "number") return sign * (a - b);
  if (typeof a === "boolean" && typeof b === "boolean") return sign * (Number(a) - Number(b));
  return sign * collator.compare(String(a), String(b));
}

// rows: a ref, computed or getter; columns: { key: (row) => the value to sort by }; storageKey: see sortState
export function useSort(rows, columns, storageKey) {
  const sort = sortState(null, storageKey, columns);
  const sorted = computed(() => {
    const list = toValue(rows) ?? [];
    const by = sort.key && columns[sort.key];
    if (!by) return list;
    // Stable, so rows that tie keep the table's own order
    return list.map((row, i) => ({ row, i, v: by(row) }))
      .sort((x, y) => compareValues(x.v, y.v, sort.dir) || x.i - y.i)
      .map((x) => x.row);
  });
  return { sort, sorted };
}
