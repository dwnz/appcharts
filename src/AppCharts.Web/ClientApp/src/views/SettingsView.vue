<script setup>
import { reactive, ref, watch } from "vue";
import { api } from "@/lib/api";
import { useLoad } from "@/composables/useLoad";
import { useAuth } from "@/stores/auth";
import { dateOnly, setPrefs } from "@/lib/format";
import OrgPrefsFields from "@/components/OrgPrefsFields.vue";
import OrgChoicesFields from "@/components/OrgChoicesFields.vue";
import { choiceKeys, countingChanged, defaultChoices, pickChoices } from "@/lib/orgChoices";
import { useFilters } from "@/stores/filters";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Tabs, TabsList, TabsTrigger } from "@/components/ui/tabs";
import { setTheme, theme } from "@/lib/theme";

const auth = useAuth();
const org = useLoad(() => api("/api/org"), ref(0));
const options = useLoad(() => api("/api/org/options"), ref(0));
const prefsForm = reactive({ currency: "", timeZone: "", userUrl: "" });
const choices = reactive(defaultChoices());
watch(() => org.data.value, (o) => {
  if (!o) return;
  Object.assign(prefsForm, { currency: o.reportingCurrency, timeZone: o.timeZone, userUrl: o.userUrl ?? "" });
  Object.assign(choices, pickChoices(o));
}, { immediate: true });
const filters = useFilters();
const members = useLoad(() => api("/api/org/members"), ref(0));
const isOwner = auth.user?.role === "Owner";

const orgName = ref("");
const msg = reactive({ org: "", counting: "", schedule: "", member: "", password: "" });
const member = reactive({ name: "", email: "", password: "" });
const pw = reactive({ currentPassword: "", newPassword: "" });

// Every card saves the whole app, so one card's unsaved edits never undo another's. "where" is the card whose
// message shows the result.
async function saveOrg(where = "org") {
  for (const k of Object.keys(msg)) if (k !== "member" && k !== "password") msg[k] = "";
  try {
    const before = org.data.value;
    const body = { name: orgName.value || before.name, reportingCurrency: prefsForm.currency, timeZone: prefsForm.timeZone, userUrl: prefsForm.userUrl };
    for (const k of choiceKeys) body[k] = choices[k];
    const saved = await api("/api/org", { method: "PUT", body });
    setPrefs(saved);
    filters.setDefaults(saved);
    msg[where] = saved.reportingCurrency !== before.reportingCurrency || saved.timeZone !== before.timeZone
      ? "Saved. Rebuilding each store connection in the new currency and time zone; the Sync log shows progress."
      : countingChanged(before, saved)
        ? "Saved. Recounting the numbers with the new rules; the Sync log shows progress."
        : "Saved.";
    org.reload();
  } catch (e) {
    msg[where] = e.message;
  }
}
async function addMember() {
  try {
    await api("/api/org/members", { method: "POST", body: { email: member.email, name: member.name || null, password: member.password || null } });
    Object.assign(member, { name: "", email: "", password: "" });
    msg.member = "Added.";
    members.reload();
  } catch (e) {
    msg.member = e.message;
  }
}
async function removeMember(m) {
  if (!confirm(`Remove ${m.email}?`)) return;
  try {
    await api(`/api/org/members/${m.userId}`, { method: "DELETE" });
    members.reload();
  } catch (e) {
    msg.member = e.message;
  }
}
async function changePassword() {
  try {
    await api("/api/auth/password", { method: "POST", body: pw });
    Object.assign(pw, { currentPassword: "", newPassword: "" });
    msg.password = "Password changed. Other sessions are signed out.";
  } catch (e) {
    msg.password = e.message;
  }
}
</script>

<template>
  <div class="grid max-w-2xl gap-6">
    <h1 class="text-2xl font-semibold">Settings</h1>
    <Card>
      <CardHeader>
        <CardTitle class="text-base">Appearance</CardTitle>
        <CardDescription>Light or dark mode for this browser. System follows your device's setting.</CardDescription>
      </CardHeader>
      <CardContent>
        <Tabs :model-value="theme" @update:model-value="setTheme">
          <TabsList aria-label="Theme">
            <TabsTrigger value="system">System</TabsTrigger>
            <TabsTrigger value="light">Light</TabsTrigger>
            <TabsTrigger value="dark">Dark</TabsTrigger>
          </TabsList>
        </Tabs>
      </CardContent>
    </Card>
    <Card v-if="org.data.value">
      <CardHeader>
        <CardTitle class="text-base">App</CardTitle>
        <CardDescription>
          Amounts are converted to the reporting currency at each payment's date's rate. Changing the currency or time zone
          rebuilds every store connection from its stored data.
        </CardDescription>
      </CardHeader>
      <CardContent>
        <form class="grid gap-4" @submit.prevent="saveOrg('org')">
          <div class="grid gap-2">
            <Label for="org-name">App name</Label>
            <Input id="org-name" :placeholder="org.data.value.name" v-model="orgName" :disabled="!isOwner" />
          </div>
          <OrgPrefsFields v-model:currency="prefsForm.currency" v-model:time-zone="prefsForm.timeZone"
            :currencies="options.data.value?.currencies ?? [prefsForm.currency]" :disabled="!isOwner" />
          <div class="grid gap-2">
            <Label for="user-url">User page link</Label>
            <Input id="user-url" v-model="prefsForm.userUrl" placeholder="https://admin.example.com/users/{id}" :disabled="!isOwner" />
            <p class="text-xs text-muted-foreground">Optional. Where a user id links to in your app's admin; {id} is replaced with the id.</p>
          </div>
          <Button type="submit" variant="outline" class="w-fit" :disabled="!isOwner">Save</Button>
        </form>
        <p v-if="msg.org" class="mt-2 text-sm">{{ msg.org }}</p>
      </CardContent>
    </Card>

    <Card v-if="org.data.value">
      <CardHeader>
        <CardTitle class="text-base">How numbers are counted</CardTitle>
        <CardDescription>
          Choices people count differently. The defaults are how AppCharts has always counted. Changing a rule recounts
          the history from the stored data.
        </CardDescription>
      </CardHeader>
      <CardContent>
        <form class="grid gap-5" @submit.prevent="saveOrg('counting')">
          <OrgChoicesFields v-model="choices" part="counting" id-prefix="settings" :disabled="!isOwner" />
          <Button type="submit" variant="outline" class="w-fit" :disabled="!isOwner">Save</Button>
        </form>
        <p v-if="msg.counting" class="mt-2 text-sm">{{ msg.counting }}</p>
      </CardContent>
    </Card>

    <Card v-if="org.data.value">
      <CardHeader>
        <CardTitle class="text-base">Sync and calendar</CardTitle>
      </CardHeader>
      <CardContent>
        <form class="grid gap-4" @submit.prevent="saveOrg('schedule')">
          <OrgChoicesFields v-model="choices" part="schedule" id-prefix="settings" :disabled="!isOwner" />
          <Button type="submit" variant="outline" class="w-fit" :disabled="!isOwner">Save</Button>
        </form>
        <p v-if="msg.schedule" class="mt-2 text-sm">{{ msg.schedule }}</p>
      </CardContent>
    </Card>

    <Card>
      <CardHeader>
        <CardTitle class="text-base">Users</CardTitle>
        <CardDescription>Who can see this app. Someone who already uses another app here only needs their email.</CardDescription>
      </CardHeader>
      <CardContent class="grid gap-4">
        <div v-for="m in members.data.value ?? []" :key="m.userId" class="flex items-center justify-between text-sm">
          <span>{{ m.name || m.email }} <span class="text-muted-foreground">· {{ m.email }} · {{ m.role }} · since {{ dateOnly(m.created) }}</span></span>
          <Button v-if="isOwner && m.userId !== auth.user.id" size="sm" variant="ghost" class="text-destructive" @click="removeMember(m)">Remove</Button>
        </div>
        <form v-if="isOwner" class="grid gap-2 border-t pt-4" @submit.prevent="addMember">
          <div class="text-sm font-medium">Add a user</div>
          <Input v-model="member.email" type="email" placeholder="Email" required />
          <Input v-model="member.name" placeholder="Name (new users only)" />
          <Input v-model="member.password" type="password" placeholder="Password, 12+ characters (new users only)" minlength="12" autocomplete="new-password" />
          <Button type="submit" variant="outline" class="w-fit">Add user</Button>
        </form>
        <p v-if="msg.member" class="text-sm">{{ msg.member }}</p>
      </CardContent>
    </Card>

    <Card>
      <CardHeader><CardTitle class="text-base">Change password</CardTitle></CardHeader>
      <CardContent>
        <form class="grid gap-2" @submit.prevent="changePassword">
          <Label for="cur">Current password</Label>
          <Input id="cur" v-model="pw.currentPassword" type="password" autocomplete="current-password" required />
          <Label for="new">New password</Label>
          <Input id="new" v-model="pw.newPassword" type="password" autocomplete="new-password" minlength="12" required />
          <Button type="submit" variant="outline" class="w-fit">Change password</Button>
        </form>
        <p v-if="msg.password" class="mt-2 text-sm">{{ msg.password }}</p>
      </CardContent>
    </Card>
  </div>
</template>
