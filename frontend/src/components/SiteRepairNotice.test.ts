import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { createRenderer, h, nextTick, ssrContextKey, type App, type Component } from "vue";
import SiteRepairNotice from "./SiteRepairNotice.vue";

const api = vi.hoisted(() => ({ inspectSiteRepair: vi.fn(), repairSite: vi.fn() }));
const auth = vi.hoisted(() => ({ role: "Administrator" }));
vi.mock("../api/siteHealth", () => api);
vi.mock("../composables/useSubscriptionGate", () => ({ useSubscriptionGate: () => ({ writeGate: () => ({}) }) }));
vi.mock("vue-i18n", () => ({ useI18n: () => ({ t: (key: string) => key }) }));
vi.mock("../stores/auth", async importOriginal => ({
  ...(await importOriginal<typeof import("../stores/auth")>()),
  useAuthStore: () => ({ session: { user: { role: auth.role } } })
}));

type State = { canRepair: boolean; runRepair(): Promise<void>; findings: unknown[] };
const finding = { key: "repair.site_stopped", severity: "fail", repaired: false, needsConfirmation: false, detail: "" };
let app: App | undefined;
const notices: Array<[string, boolean]> = [];

async function mount(role: string) {
  auth.role = role;
  const renderer = createRenderer<object, object>({ createElement: () => ({}), createText: () => ({}),
    createComment: () => ({}), insert() {}, remove() {}, setText() {}, setElementText() {}, patchProp() {},
    parentNode: () => null, nextSibling: () => null });
  app = renderer.createApp({ ...SiteRepairNotice, render: () => h("section") } as Component,
    { siteName: "a.test", onNotify: (message: string, isError: boolean) => notices.push([message, isError]) });
  app.provide(ssrContextKey, {});
  const state = (app.mount({}).$ as unknown as { setupState: State }).setupState;
  for (let i = 0; i < 8; i++) await nextTick();
  return state;
}

beforeEach(() => {
  vi.clearAllMocks();
  notices.length = 0;
  api.inspectSiteRepair.mockResolvedValue({ findings: [finding] });
});
afterEach(() => { app?.unmount(); app = undefined; });

it.each([["Customer", false], ["Administrator", true], ["Reseller", true]])(
  "%s: repair button offered = %s (the server answers 403 to customers; they still see the findings)",
  async (role, offered) => {
    const state = await mount(role);
    expect(state.canRepair).toBe(offered);
    expect(state.findings).toHaveLength(1);
  });

it("reports the real error instead of the bare word 'Onar' when the repair fails", async () => {
  api.repairSite.mockRejectedValue({ response: { data: { message: "repair.forbidden_example" } } });
  const state = await mount("Administrator");
  await state.runRepair();
  const [message, isError] = notices[notices.length - 1]!;
  expect(isError).toBe(true);
  expect(message).toContain("repair.forbidden_example");
  expect(message).not.toBe("panel.health.siteRepair");
});
