import { ref, watch } from "vue";

// Loads data whenever its inputs change; keeps the last result while reloading
export function useLoad(loader, sources) {
  const data = ref(null);
  const error = ref("");
  const loading = ref(false);
  let seq = 0;

  async function run() {
    const mine = ++seq;
    loading.value = true;
    error.value = "";
    try {
      const result = await loader();
      if (mine === seq) data.value = result;
    } catch (e) {
      if (mine === seq) error.value = e.message;
    } finally {
      if (mine === seq) loading.value = false;
    }
  }

  watch(sources, run, { immediate: true, deep: true });
  return { data, error, loading, reload: run };
}
