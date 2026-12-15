import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { createPinia } from "pinia";
import { createRenderer, h, nextTick, ssrContextKey, type App, type Component } from "vue";
import type { AxiosResponse, InternalAxiosRequestConfig } from "axios";
import UsersView from "./UsersView.vue";
import SubscriptionCard from "../components/SubscriptionCard.vue";
import { apiClient, invalidateSessionRequests } from "../api/client";
import { useAuthStore, type ManagedUser } from "../stores/auth";

// GERÇEKTEN mount eden sınama (kaynak metni aramak değil): kart plan bağını değiştirince kullanıcı kaydı sunucudan
// tazelenir ve form yeni (plansız) değerleri gösterir; plana bağlı müşteride limit alanları istekten çıkarılır.
vi.mock("vue-i18n", () => ({ useI18n: () => ({ t: (key: string) => key }) }));
vi.mock("../components/ConfirmDialog.vue", () => ({ useConfirm: () => ({ confirm: vi.fn(async () => true) }) }));

const originalAdapter = apiClient.defaults.adapter;
let app: App | undefined;
let calls: InternalAxiosRequestConfig[];
let serverUsers: ManagedUser[];
let usage: Record<string, unknown>;
let failPlan = false;

const customer = (patch: Partial<ManagedUser>): ManagedUser => ({
  id: "c1", userName: "musteri", email: "m@example.test", role: "Customer", preferredLanguage: "tr", isActive: true,
  assignedSites: [], maxSites: 0, maxDiskMb: 0, maxDatabases: 0, maxMailboxes: 0, maxScheduledTasks: 0,
  ...patch
} as ManagedUser);

function envelope(config: InternalAxiosRequestConfig, data: unknown): AxiosResponse {
  return { config, data: { success: true, data }, headers: {}, status: 200, statusText: "OK" };
}

async function flush() { for (let i = 0; i < 40; i++) await nextTick(); }

function mountComponent(component: Component, props: Record<string, unknown>) {
  const pinia = createPinia();
  const auth = useAuthStore(pinia);
  auth.session = { isAuthenticated: true, requiresSetupWizard: false, user: { id: "admin", userName: "admin", email: "a@example.test", role: "Administrator", preferredLanguage: "tr", isTwoFactorEnabled: false, isActive: true, lastLoginAtUtc: null } } as never;
  const renderer = createRenderer<object, object>({
    createElement: () => ({}), createText: () => ({}), createComment: () => ({}), insert() {}, remove() {}, setText() {},
    setElementText() {}, patchProp() {}, parentNode: () => null, nextSibling: () => null
  });
  app = renderer.createApp({ ...component, render: () => h("section") } as Component, props).use(pinia);
  app.provide(ssrContextKey, {});
  return { setup: (app.mount({}).$ as unknown as { setupState: Record<string, any> }).setupState, auth };
}

beforeEach(() => {
  calls = [];
  failPlan = false;
  serverUsers = [customer({ planId: "p1", planName: "Paket", maxSites: 3, maxDiskMb: 300 })];
  usage = { userId: "c1", planId: "p1", planName: "Paket", expiresAtUtc: null, isExpired: false };
  invalidateSessionRequests();
  vi.stubGlobal("window", { location: { pathname: "/panel" } });
  vi.stubGlobal("fetch", vi.fn(async () => new Response(JSON.stringify({ success: true, data: { requestToken: "fixture-token" } }), { status: 200 })));
  apiClient.defaults.adapter = async (config) => {
    calls.push(config);
    if (config.method !== "get" && config.url?.includes("/subscriptions/") && failPlan) {
      throw Object.assign(new Error("boom"), { isAxiosError: true, config, response: { status: 409, data: { success: false, message: "x" }, config, headers: {}, statusText: "" } });
    }
    if (config.url === "/users") return envelope(config, serverUsers);
    if (config.url?.startsWith("/subscriptions/") && config.method === "put") { usage = { ...usage, planId: "", planName: "" }; return envelope(config, usage); }
    if (config.url?.startsWith("/subscriptions/")) return envelope(config, usage);
    return envelope(config, []);
  };
});

afterEach(() => { app?.unmount(); app = undefined; apiClient.defaults.adapter = originalAdapter; vi.unstubAllGlobals(); vi.restoreAllMocks(); });

it("kartta plan bağı çözülünce kart 'changed' bildirir ve başarısızlıkta bildirmez", async () => {
  const changed = vi.fn();
  const { setup } = mountComponent(SubscriptionCard, { userId: "c1", manageable: true, onChanged: changed });
  await flush();
  setup.selectedPlanId = "";
  await setup.savePlan();
  await flush();
  expect(changed).toHaveBeenCalledTimes(1);

  failPlan = true;
  await setup.savePlan();
  await flush();
  expect(changed).toHaveBeenCalledTimes(1);
});

it("kullanıcı ekranı kart değişikliğinde kaydı sunucudan tazeler: plansız olunca limit alanı yeni değeri gösterir", async () => {
  const { setup, auth } = mountComponent(UsersView, {});
  await flush();
  setup.selectUser(auth.users[0]);
  expect(setup.selectedPlanName).toBe("Paket");
  expect(setup.selectedUserForm.maxSites).toBe(3);

  // başka yerde (kart) bağ çözüldü, kayıt: plansız ve 7 site
  serverUsers = [customer({ planId: "", planName: "", maxSites: 7, maxDiskMb: 300 })];
  await setup.onSubscriptionChanged();
  await flush();

  expect(setup.selectedPlanName).toBe("");
  expect(setup.selectedUserForm.maxSites).toBe(7);
});

it("plana bağlı müşteride güncelleme isteği limit alanlarını GÖNDERMEZ; plansızda gönderir", async () => {
  const { setup, auth } = mountComponent(UsersView, {});
  await flush();
  setup.selectUser(auth.users[0]);
  const planli = setup.updatePayload();
  expect(planli).not.toHaveProperty("maxSites");
  expect(planli).not.toHaveProperty("maxDiskMb");

  serverUsers = [customer({ planId: "", planName: "", maxSites: 7 })];
  await setup.onSubscriptionChanged();
  await flush();
  expect(setup.updatePayload()).toHaveProperty("maxSites", 7);
});
