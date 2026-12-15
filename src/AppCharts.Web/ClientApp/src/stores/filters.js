import { computed, reactive } from "vue";
import { defineStore } from "pinia";
import { useStorage } from "@vueuse/core";

// Shared chart filters, kept between visits
export const useFilters = defineStore("filters", () => {
  // View and amounts start on the app's defaults (Settings) until this browser picks one. Nothing is stored until
  // then, so a change to the app's default reaches everyone who hasn't picked.
  // Before app defaults existed, the old defaults were stored on every first visit: those aren't picks, so they go
  // (once). A pick of linked or gross shows the same until the app's default changes.
  if (typeof localStorage !== "undefined" && !localStorage.getItem("appcharts.filterDefaults")) {
    if (localStorage.getItem("appcharts.mode") === "linked") localStorage.removeItem("appcharts.mode");
    if (localStorage.getItem("appcharts.basis") === "gross") localStorage.removeItem("appcharts.basis");
    localStorage.setItem("appcharts.filterDefaults", "1");
  }
  const defaults = reactive({ mode: "linked", basis: "gross" });
  const savedMode = useStorage("appcharts.mode", null, undefined, { writeDefaults: false });
  const savedBasis = useStorage("appcharts.basis", null, undefined, { writeDefaults: false });
  const mode = computed({ get: () => savedMode.value ?? defaults.mode, set: (v) => (savedMode.value = v) });
  const basis = computed({ get: () => savedBasis.value ?? defaults.basis, set: (v) => (savedBasis.value = v) });
  function setDefaults(org) {
    if (org?.defaultMode) defaults.mode = org.defaultMode;
    if (org?.defaultBasis) defaults.basis = org.defaultBasis;
  }
  const range = useStorage("appcharts.range", "12m");
  const interval = useStorage("appcharts.interval", "month");
  // Trend lines on the metric and churn charts
  const trend = useStorage("appcharts.trend", true);

  function from() {
    const d = new Date();
    const months = { "3m": 3, "6m": 6, "12m": 12, "24m": 24, "36m": 36 }[range.value];
    if (range.value === "all") return "2000-01-01";
    d.setMonth(d.getMonth() - (months ?? 12));
    return d.toISOString().slice(0, 10);
  }

  return { mode, basis, range, interval, trend, from, setDefaults };
});
