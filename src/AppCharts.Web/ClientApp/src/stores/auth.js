import { defineStore } from "pinia";
import { api, refreshSession, setAccessToken } from "@/lib/api";

export const useAuth = defineStore("auth", {
  state: () => ({ user: null, ready: false, needsSetup: false }),
  actions: {
    async init() {
      if (this.ready) return;
      const setup = await api("/api/setup");
      this.needsSetup = setup.needsSetup;
      if (!this.needsSetup) {
        const session = await refreshSession();
        this.user = session?.user ?? null;
      }
      this.ready = true;
    },
    accept(session) {
      setAccessToken(session.accessToken);
      this.user = session.user;
      this.needsSetup = false;
    },
    async login(email, password) {
      this.accept(await api("/api/auth/login", { method: "POST", body: { email, password } }));
    },
    async setup(body) {
      this.accept(await api("/api/setup", { method: "POST", body }));
    },
    async logout() {
      await api("/api/auth/logout", { method: "POST" }).catch(() => {});
      setAccessToken(null);
      this.user = null;
    },
    signedOut() {
      setAccessToken(null);
      this.user = null;
    },
  },
});
