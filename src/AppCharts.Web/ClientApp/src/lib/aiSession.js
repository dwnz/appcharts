import { StorageSerializers, useSessionStorage } from "@vueuse/core";
import { dateTime } from "@/lib/format";

// The open AI session started in this tab, with its token. The token is shown only when a session starts, so it lasts
// until the tab closes and no longer; the session itself can be ended from any tab.
export const aiSession = useSessionStorage("appcharts.ai.session", null, { serializer: StorageSerializers.object });

export function isOpen(s) {
  return !!s && new Date(s.expires.endsWith("Z") ? s.expires : `${s.expires}Z`) > new Date();
}

// What to hand an AI agent: where the data is, the token, and the rules it must follow
export function agentInstructions(s) {
  return [
    "## Live data access",
    "You have temporary, read-only access to my app's subscription data in appcharts, so you can fetch the actual rows and work the numbers out yourself.",
    "",
    `- API: ${s.baseUrl}/api/agent`,
    `- Token: \`${s.token}\``,
    "- Send it on every request as the header `Authorization: Bearer <token>`.",
    `- Read the guide first, with that header: ${s.guideUrl}. It lists the endpoints and the rules, and you must follow them.`,
    "",
    "The data must stay with you: don't send it, or anything worked out from it, to any other service, website or tool, and don't put the token anywhere but that header. Work on it locally, delete any files you make when you're done, and tell me when you've finished so I can end the session.",
    `The token stops working when I end the session, or at ${dateTime(s.expires)} at the latest.`,
  ].join("\n");
}
