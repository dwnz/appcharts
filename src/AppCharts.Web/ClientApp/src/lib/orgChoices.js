// An app's counting, sync and calendar choices, as the API names them. The defaults are how appcharts has always
// counted; the daily sync hour's is the server's usual one.
export const choiceKeys = [
  "paymentRetryChurn", "countPendingSales", "refundRemovesMrr", "renewalGraceDays",
  "defaultMode", "defaultBasis", "dailySyncHour", "weekStart", "autoSync",
];

export function defaultChoices() {
  return {
    paymentRetryChurn: "periodEnd",
    countPendingSales: true,
    refundRemovesMrr: true,
    renewalGraceDays: 3,
    defaultMode: "linked",
    defaultBasis: "gross",
    dailySyncHour: 7,
    weekStart: "monday",
    autoSync: true,
  };
}

// The choices from an app the API returned
export function pickChoices(org) {
  const result = defaultChoices();
  for (const k of choiceKeys) if (org?.[k] !== undefined && org[k] !== null) result[k] = org[k];
  return result;
}

// The choices that change how the numbers are counted, so saving them rebuilds the metrics
const countingKeys = ["paymentRetryChurn", "countPendingSales", "refundRemovesMrr", "renewalGraceDays"];
export const countingChanged = (before, after) => countingKeys.some((k) => before?.[k] !== after?.[k]);
