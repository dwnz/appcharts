import { createRouter, createWebHistory } from "vue-router";
import { useAuth } from "@/stores/auth";
import AppLayout from "@/views/AppLayout.vue";

const router = createRouter({
  history: createWebHistory(),
  routes: [
    { path: "/login", name: "login", component: () => import("@/views/LoginView.vue"), meta: { public: true } },
    { path: "/setup", name: "setup", component: () => import("@/views/SetupView.vue"), meta: { public: true } },
    {
      path: "/",
      component: AppLayout,
      children: [
        { path: "", name: "dashboard", component: () => import("@/views/DashboardView.vue") },
        { path: "mrr", name: "mrr", component: () => import("@/views/MetricView.vue"), props: { metric: "mrr" } },
        { path: "arr", name: "arr", component: () => import("@/views/MetricView.vue"), props: { metric: "arr" } },
        { path: "movements", name: "movements", component: () => import("@/views/MovementsView.vue") },
        { path: "subscriptions", name: "subscriptions", component: () => import("@/views/MetricView.vue"), props: { metric: "subscriptions" } },
        { path: "customers-count", name: "customers-count", component: () => import("@/views/MetricView.vue"), props: { metric: "customers" } },
        { path: "arpa", name: "arpa", component: () => import("@/views/MetricView.vue"), props: { metric: "arpa" } },
        { path: "trials", name: "trials", component: () => import("@/views/MetricView.vue"), props: { metric: "trialing" } },
        { path: "payouts", name: "payouts", component: () => import("@/views/PayoutsView.vue") },
        { path: "platforms", name: "platforms", component: () => import("@/views/PlatformsView.vue") },
        { path: "churn", name: "churn", component: () => import("@/views/ChurnView.vue") },
        { path: "cancellations", name: "cancellations", component: () => import("@/views/CancellationsView.vue") },
        { path: "plans", name: "plans", component: () => import("@/views/PlansView.vue") },
        { path: "customers", name: "customers", component: () => import("@/views/CustomersView.vue") },
        { path: "customers/:id", name: "customer", component: () => import("@/views/CustomerView.vue"), props: true },
        { path: "connections", name: "connections", component: () => import("@/views/ConnectionsView.vue") },
        { path: "prompts", name: "prompts", component: () => import("@/views/PromptsView.vue") },
        { path: "report", name: "report", component: () => import("@/views/ReportView.vue") },
        { path: "compare-chartmogul", name: "compare-chartmogul", component: () => import("@/views/ChartMogulCompareView.vue") },
        { path: "compare", name: "compare", component: () => import("@/views/ReconcileView.vue") },
        { path: "sync", name: "sync", component: () => import("@/views/SyncLogView.vue") },
        { path: "settings", name: "settings", component: () => import("@/views/SettingsView.vue") },
      ],
    },
    { path: "/:pathMatch(.*)*", redirect: "/" },
  ],
});

router.beforeEach(async (to) => {
  const auth = useAuth();
  await auth.init();
  if (auth.needsSetup) return to.name === "setup" ? true : { name: "setup" };
  if (to.name === "setup") return { name: "login" };
  if (!to.meta.public && !auth.user) return { name: "login", query: to.fullPath !== "/" ? { next: to.fullPath } : {} };
  if (to.name === "login" && auth.user) return { name: "dashboard" };
  return true;
});

export default router;
