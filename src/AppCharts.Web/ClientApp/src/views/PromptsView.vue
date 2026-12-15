<script setup>
import { computed, ref, watch } from "vue";
import { useSessionStorage } from "@vueuse/core";
import { Check, Copy, Download } from "lucide-vue-next";
import { useFilters } from "@/stores/filters";
import { prompts } from "@/lib/prompts";
import { aiSession, isOpen } from "@/lib/aiSession";
import AiSessionCard from "@/components/AiSessionCard.vue";
import { count } from "@/lib/format";
import FilterBar from "@/components/FilterBar.vue";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Textarea } from "@/components/ui/textarea";

const f = useFilters();
// The prompt picked lasts through a refresh, until the tab closes
const picked = useSessionStorage("appcharts.prompts.picked", prompts[0].id);
const text = ref("");
const loading = ref(false);
const error = ref("");
const copied = ref(false);
const session = computed(() => (isOpen(aiSession.value) ? aiSession.value : null));

async function build() {
  const p = prompts.find((x) => x.id === picked.value) ?? prompts[0];
  loading.value = true;
  error.value = "";
  copied.value = false;
  try {
    const built = await p.build(f, session.value);
    text.value = built ?? "";
    if (!built) {
      error.value = p.needsSession && !session.value
        ? "This one needs live data access: start an AI session below first."
        : "No data yet: add a connection and let it sync first.";
    }
  } catch (e) {
    error.value = e.message;
    text.value = "";
  } finally {
    loading.value = false;
  }
}
watch([picked, () => f.mode, () => f.basis, () => session.value?.id], build, { immediate: true });

async function copy() {
  await navigator.clipboard.writeText(text.value);
  copied.value = true;
  setTimeout(() => (copied.value = false), 2000);
}

function download() {
  const url = URL.createObjectURL(new Blob([text.value], { type: "text/markdown" }));
  const a = Object.assign(document.createElement("a"), { href: url, download: `appcharts-${picked.value}-prompt.md` });
  a.click();
  URL.revokeObjectURL(url);
}
</script>

<template>
  <div class="grid gap-6">
    <div class="flex flex-wrap items-end justify-between gap-3">
      <div>
        <h1 class="text-2xl font-semibold">AI prompts</h1>
        <p class="max-w-2xl text-sm text-muted-foreground">
          Questions about your numbers, written up with your data for an AI assistant such as Claude. Copy one and paste
          it into a chat. It holds monthly totals only, no customer names or emails, and appcharts doesn't send it anywhere.
          To let an agent fetch the rows itself, start an AI session below.
        </p>
      </div>
      <FilterBar :show-interval="false" :show-range="false" />
    </div>

    <div class="grid gap-3 md:grid-cols-3">
      <button
        v-for="p in prompts"
        :key="p.id"
        type="button"
        class="rounded-xl border bg-card p-4 text-left shadow-xs transition-colors hover:bg-accent focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring/50"
        :class="picked === p.id && 'border-primary ring-1 ring-primary'"
        :aria-pressed="picked === p.id"
        @click="picked = p.id"
      >
        <div class="font-medium">{{ p.title }}</div>
        <div class="mt-1 text-sm text-muted-foreground">{{ p.description }}</div>
        <div v-if="p.needsSession" class="mt-2 text-xs font-medium" :class="session ? 'text-primary' : 'text-muted-foreground'">
          {{ session ? "AI session open" : "Needs an AI session" }}
        </div>
      </button>
    </div>

    <Card>
      <CardHeader class="flex flex-wrap items-center justify-between gap-3">
        <div>
          <CardTitle>{{ prompts.find((p) => p.id === picked)?.title }}</CardTitle>
          <CardDescription>
            {{ loading ? "Gathering your data…" : text ? `${count(text.length)} characters. Edit it here before copying if you like.` : "" }}
          </CardDescription>
        </div>
        <div class="flex gap-2">
          <Button variant="outline" size="sm" :disabled="!text" @click="download"><Download class="size-4" /> Download</Button>
          <Button size="sm" :disabled="!text" @click="copy">
            <component :is="copied ? Check : Copy" class="size-4" /> {{ copied ? "Copied" : "Copy prompt" }}
          </Button>
        </div>
      </CardHeader>
      <CardContent>
        <p v-if="error" class="mb-3 text-sm text-destructive">{{ error }}</p>
        <Textarea v-model="text" class="h-[32rem] font-mono text-xs" :disabled="loading" aria-label="Prompt" />
        <p v-if="session && text" class="mt-2 text-xs text-muted-foreground">It includes the AI session's token: share it only with the agent.</p>
      </CardContent>
    </Card>

    <AiSessionCard />
  </div>
</template>
