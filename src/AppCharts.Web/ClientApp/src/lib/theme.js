import { ref } from "vue";

const stored = localStorage.getItem("theme");
/** "system", "light" or "dark", kept in this browser */
export const theme = ref(stored === "light" || stored === "dark" ? stored : "system");

export function setTheme(value) {
  theme.value = value;
  if (value === "system") localStorage.removeItem("theme");
  else localStorage.setItem("theme", value);
  window.applyTheme?.();
}
