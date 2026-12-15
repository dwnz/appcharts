<script setup>
import { useRouter } from "vue-router";
import { onSessionEnded } from "@/lib/api";
import { useAuth } from "@/stores/auth";

const auth = useAuth();
const router = useRouter();
onSessionEnded(() => {
  auth.signedOut();
  router.push({ name: "login" });
});
</script>

<template>
  <RouterView />
</template>
