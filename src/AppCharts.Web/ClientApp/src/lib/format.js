import { reactive } from "vue";

// The org's reporting currency and time zone, set once the org loads (and when Settings changes them). Reactive, so
// anything formatted with them redraws.
export const prefs = reactive({ currency: "USD", timeZone: "UTC", userUrl: null, appName: null, autoSync: true, dailySyncHour: 7 });

export function setPrefs(org) {
  if (org?.reportingCurrency) prefs.currency = org.reportingCurrency;
  if (org?.timeZone) prefs.timeZone = org.timeZone;
  if (org) prefs.userUrl = org.userUrl ?? null;
  if (org?.name) prefs.appName = org.name;
  if (typeof org?.autoSync === "boolean") prefs.autoSync = org.autoSync;
  if (Number.isInteger(org?.dailySyncHour)) prefs.dailySyncHour = org.dailySyncHour;
}


// A link to a user's page in your app's admin, from the app's template (…/users/{id}); null without one
export function userUrl(id) {
  return prefs.userUrl && id ? prefs.userUrl.replaceAll("{id}", encodeURIComponent(id)) : null;
}

// The browser's locale for numbers and dates
const locale = undefined;

// A short label for the app's time zone: the browser's abbreviation for it
export function tzLabel() {
  const part = new Intl.DateTimeFormat(locale, { timeZone: prefs.timeZone, timeZoneName: "short" })
    .formatToParts(new Date()).find((p) => p.type === "timeZoneName");
  return part?.value ?? prefs.timeZone;
}

// Money values from the API are minor units (cents) of the reporting currency.

export function money(minor, currency = prefs.currency, { compact = false } = {}) {
  const value = (minor ?? 0) / 100;
  return new Intl.NumberFormat(locale, {
    style: "currency",
    currency,
    notation: compact ? "compact" : "standard",
    maximumFractionDigits: compact ? 1 : Math.abs(value) >= 1000 ? 0 : 2,
  }).format(value);
}

export function count(n) {
  return new Intl.NumberFormat(locale).format(n ?? 0);
}

export function percent(rate, digits = 1) {
  if (rate === null || rate === undefined) return "–";
  return `${(rate * 100).toFixed(digits)}%`;
}

export function dateLabel(iso, interval = "month") {
  const d = new Date(`${iso}T00:00:00`);
  if (interval === "month") return d.toLocaleDateString(locale, { month: "short", year: "numeric" });
  return d.toLocaleDateString(locale, { day: "numeric", month: "short", year: "numeric" });
}

// Timestamps come back in UTC: show them in the org's time zone, labelled
export function dateTime(iso) {
  if (!iso) return "–";
  const s = new Date(iso.endsWith("Z") ? iso : `${iso}Z`).toLocaleString(locale, {
    timeZone: prefs.timeZone,
    day: "numeric",
    month: "short",
    year: "numeric",
    hour: "numeric",
    minute: "2-digit",
  });
  return `${s} ${tzLabel()}`;
}

export function dateOnly(iso) {
  if (!iso) return "–";
  return new Date(iso.endsWith("Z") ? iso : `${iso}Z`).toLocaleDateString(locale, {
    timeZone: prefs.timeZone,
    day: "numeric",
    month: "short",
    year: "numeric",
  });
}

export const sourceLabel = { stripe: "Stripe", apple: "Apple", google: "Google Play", backend: "App backend", chartMogul: "ChartMogul links" };
export const sourceColor = { stripe: "var(--viz-stripe)", apple: "var(--viz-apple)", google: "var(--viz-google)" };
