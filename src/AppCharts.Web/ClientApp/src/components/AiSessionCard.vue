<script setup>
import { computed, onMounted, ref } from "vue";
import { Check, Copy, KeyRound, Square } from "lucide-vue-next";
import { api } from "@/lib/api";
import { agentInstructions, aiSession, isOpen } from "@/lib/aiSession";
import { count, dateTime } from "@/lib/format";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { Tabs, TabsList, TabsTrigger } from "@/components/ui/tabs";

const hours = ref("4");
const label = ref("");
const busy = ref(false);
const error = ref("");
const sessions = ref([]);
const copied = ref("");

const current = computed(() => (isOpen(aiSession.value) ? aiSession.value : null));
const instructions = computed(() => (current.value ? agentInstructions(current.value) : ""));

async function load() {
  try {
    sessions.value = await api("/api/ai-sessions");
    // Ended elsewhere (another tab, another owner) or expired: forget the token
    if (aiSession.value && !sessions.value.some((s) => s.id === aiSession.value.id && s.open)) aiSession.value = null;
  } catch (e) {
    error.value = e.message;
  }
}
onMounted(load);

async function start() {
  busy.value = true;
  error.value = "";
  try {
    const r = await api("/api/ai-sessions", { method: "POST", body: { hours: Number(hours.value), label: label.value || null } });
    aiSession.value = { id: r.session.id, token: r.token, expires: r.session.expires, baseUrl: r.baseUrl, guideUrl: r.guideUrl };
    label.value = "";
    await load();
  } catch (e) {
    error.value = e.message;
  } finally {
    busy.value = false;
  }
}

async function end(id) {
  busy.value = true;
  error.value = "";
  try {
    await api(`/api/ai-sessions/${id}`, { method: "DELETE" });
    if (aiSession.value?.id === id) aiSession.value = null;
    await load();
  } catch (e) {
    error.value = e.message;
  } finally {
    busy.value = false;
  }
}

async function copy(what, text) {
  await navigator.clipboard.writeText(text);
  copied.value = what;
  setTimeout(() => (copied.value = ""), 2000);
}

const status = (s) => (s.open ? "open" : s.ended ? "ended" : "expired");
</script>

<template>
  <Card>
    <CardHeader>
      <CardTitle class="flex items-center gap-2"><KeyRound class="size-4" /> AI session</CardTitle>
      <CardDescription class="max-w-3xl">
        Lets an AI agent fetch your data itself, read-only, so it can work things out from the actual rows. It gets a token
        that only opens the agent endpoints: no settings or connections, and no customer names, emails or store ids. End
        the session when the agent's done and the token stops working at once.
      </CardDescription>
    </CardHeader>
    <CardContent class="grid gap-5">
      <p v-if="error" class="text-sm text-destructive">{{ error }}</p>

      <div v-if="!current" class="flex flex-wrap items-end gap-3">
        <div class="grid gap-1.5">
          <Label for="ai-label">What it's for (optional)</Label>
          <Input id="ai-label" v-model="label" class="w-64" maxlength="100" placeholder="e.g. Pricing questions" />
        </div>
        <div class="grid gap-1.5">
          <Label>Lasts up to</Label>
          <Tabs v-model="hours">
            <TabsList>
              <TabsTrigger value="1">1 hour</TabsTrigger>
              <TabsTrigger value="4">4 hours</TabsTrigger>
              <TabsTrigger value="24">24 hours</TabsTrigger>
            </TabsList>
          </Tabs>
        </div>
        <Button :disabled="busy" @click="start">Start AI session</Button>
      </div>

      <div v-else class="grid gap-3">
        <div class="flex flex-wrap items-center justify-between gap-3">
          <div class="text-sm">
            <Badge class="mr-2">Open</Badge>Until {{ dateTime(current.expires) }}, unless you end it first. The prompts above now include this access.
          </div>
          <div class="flex gap-2">
            <Button variant="outline" size="sm" @click="copy('token', current.token)">
              <component :is="copied === 'token' ? Check : Copy" class="size-4" /> {{ copied === "token" ? "Copied" : "Copy token" }}
            </Button>
            <Button size="sm" @click="copy('instructions', instructions)">
              <component :is="copied === 'instructions' ? Check : Copy" class="size-4" /> {{ copied === "instructions" ? "Copied" : "Copy instructions" }}
            </Button>
            <Button variant="destructive" size="sm" :disabled="busy" @click="end(current.id)"><Square class="size-4" /> End session</Button>
          </div>
        </div>
        <pre class="max-h-72 overflow-auto rounded-md border bg-muted/50 p-3 text-xs whitespace-pre-wrap" aria-label="Instructions for the agent">{{ instructions }}</pre>
        <p class="text-xs text-muted-foreground">
          The token is shown only in this tab. Paste the instructions into an agent that can make web requests to this
          server, such as Claude Code on your computer; a chat in the browser can't reach it, so use a prompt above there.
        </p>
      </div>

      <p class="text-xs text-muted-foreground">
        appcharts can't stop an agent from doing what it likes with what it reads: the guide tells it to keep the data to
        itself and work locally, and every request is counted below. Only give the token to an agent you trust.
      </p>

      <div v-if="sessions.length" class="overflow-auto">
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>Session</TableHead>
              <TableHead>Started</TableHead>
              <TableHead>Ends</TableHead>
              <TableHead class="text-right">Requests</TableHead>
              <TableHead>Last used</TableHead>
              <TableHead />
            </TableRow>
          </TableHeader>
          <TableBody>
            <TableRow v-for="s in sessions" :key="s.id">
              <TableCell>
                <div class="font-medium">{{ s.label || `Session ${s.id}` }}</div>
                <div class="text-xs text-muted-foreground">by {{ s.startedBy }}</div>
              </TableCell>
              <TableCell class="whitespace-nowrap">{{ dateTime(s.created) }}</TableCell>
              <TableCell class="whitespace-nowrap">
                <Badge :variant="s.open ? 'default' : 'outline'" class="mr-1.5">{{ status(s) }}</Badge>{{ dateTime(s.ended ?? s.expires) }}
              </TableCell>
              <TableCell class="text-right tabular-nums">{{ count(s.requests) }}</TableCell>
              <TableCell class="whitespace-nowrap">{{ s.lastUsed ? dateTime(s.lastUsed) : "–" }}</TableCell>
              <TableCell class="text-right">
                <Button v-if="s.open" variant="outline" size="sm" :disabled="busy" @click="end(s.id)">End</Button>
              </TableCell>
            </TableRow>
          </TableBody>
        </Table>
      </div>
    </CardContent>
  </Card>
</template>
