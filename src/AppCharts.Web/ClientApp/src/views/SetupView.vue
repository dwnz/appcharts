<script setup>
import { reactive, ref } from "vue";
import { useRouter } from "vue-router";
import { useAuth } from "@/stores/auth";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import OrgPrefsFields from "@/components/OrgPrefsFields.vue";
import OrgChoicesFields from "@/components/OrgChoicesFields.vue";
import { defaultChoices } from "@/lib/orgChoices";
import { api } from "@/lib/api";

const auth = useAuth();
const router = useRouter();
const form = reactive({ orgName: "", name: "", email: "", password: "", reportingCurrency: "USD", timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone || "UTC" });
const choices = reactive(defaultChoices());
const currencies = ref(["USD"]);
api("/api/setup").then((s) => (currencies.value = s.currencies ?? currencies.value)).catch(() => {});
const error = ref("");
const busy = ref(false);

async function submit() {
  busy.value = true;
  error.value = "";
  try {
    await auth.setup({ ...form, ...choices });
    router.push({ name: "connections" });
  } catch (e) {
    error.value = e.message;
  } finally {
    busy.value = false;
  }
}
</script>

<template>
  <div class="flex min-h-svh items-center justify-center p-4">
    <Card class="w-full max-w-md">
      <CardHeader>
        <CardTitle>Set up AppCharts</CardTitle>
        <CardDescription>Name your app and create the first user. This page closes once it's done.</CardDescription>
      </CardHeader>
      <CardContent>
        <form class="grid gap-4" @submit.prevent="submit">
          <div class="grid gap-2"><Label for="org">App name</Label><Input id="org" v-model="form.orgName" placeholder="The name people know your app by" required /></div>
          <OrgPrefsFields v-model:currency="form.reportingCurrency" v-model:time-zone="form.timeZone" :currencies="currencies" />
          <details class="group rounded-md border px-3 py-2">
            <summary class="cursor-pointer text-sm font-medium">How numbers are counted <span class="font-normal text-muted-foreground">· optional, change any time in Settings</span></summary>
            <div class="grid gap-5 pt-4">
              <OrgChoicesFields v-model="choices" id-prefix="setup" />
            </div>
          </details>
          <div class="grid gap-2"><Label for="name">Your name</Label><Input id="name" v-model="form.name" autocomplete="name" required /></div>
          <div class="grid gap-2"><Label for="email">Email</Label><Input id="email" v-model="form.email" type="email" autocomplete="username" required /></div>
          <div class="grid gap-2">
            <Label for="password">Password</Label>
            <Input id="password" v-model="form.password" type="password" autocomplete="new-password" minlength="12" required />
            <p class="text-xs text-muted-foreground">At least 12 characters.</p>
          </div>
          <p v-if="error" class="text-sm text-destructive">{{ error }}</p>
          <Button type="submit" :disabled="busy">Create app</Button>
        </form>
      </CardContent>
    </Card>
  </div>
</template>
