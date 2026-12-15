import { AxiosError } from "axios";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { createPinia, setActivePinia } from "pinia";
import { createRenderer, h, nextTick, ssrContextKey, type App, type Component } from "vue";
import SoftwareView from "./SoftwareView.vue";
import ConfirmDialog, { closeConfirmDialog, dialogState } from "../components/ConfirmDialog.vue";
import { useSoftwareStore, type ComponentManifestItem, type InstalledComponent, type ComponentInstallResult } from "../stores/software";
import { useSubscriptionStore } from "../stores/subscription";
import type { OperationProgress } from "../stores/setup";
import { getSoftwareRunningJobs } from "../api/software";
import { useAuthStore } from "../stores/auth";
const shared = vi.hoisted(() => ({ epoch: 0, confirm: vi.fn() }));
vi.mock("../api/client", () => ({ apiClient: { get: vi.fn(), post: vi.fn(), delete: vi.fn() }, getSessionEpoch: () => shared.epoch, setReadOnlyMode: vi.fn() }));
vi.mock("../api/software", () => ({ getSoftwareRunningJobs: vi.fn(async () => ({ running: [], interrupted: [], serverTimeUtc: "2026-01-01T00:00:00Z" })) }));
vi.mock("../stores/auth", async original => ({ ...await original<object>(), extractApiMessage: (error: Error) => error.message, extractApiDetails: () => "fixture details" }));
vi.mock("../composables/useScrollLock", () => ({ useScrollLock: () => undefined }));
vi.mock("./AppStoreView.vue", () => ({ default: { render: () => null } }));
vi.mock("vue-i18n", () => ({ useI18n: () => ({ t: (key: string, args?: object) => key + (args ? JSON.stringify(args) : "") }) }));
type Row = ComponentManifestItem & { installed: InstalledComponent | null };
type State = { activeWorkspace: string; notice: string; noticeError: boolean; noticeDetails: string; manifestRows: Row[]; liveProgress: OperationProgress | null;
  installationResult: { results: ComponentInstallResult[] } | null;
  refreshCatalog(): Promise<void>; checkForUpdates(): Promise<void>; installComponent(id: string): Promise<void>; updateComponent(item: Row): Promise<void>; installDefaultStack(): Promise<void>; removeComponent(id: string): Promise<void>; showInstallButton(item: Row): boolean };
let app: App | undefined;
let dialogApp: App | undefined;
const manifest = (id: string): ComponentManifestItem => ({ id, displayName: id, version: "2.0", type: "zip", downloadUrl: "", sha256: "", installDir: `fixture/${id}`, postInstall: [], dependencies: [], serviceName: "", silentArgs: "", note: "", default: id === "php-8.3" });
const installed = (id: string): InstalledComponent => ({ id: `${id}-record`, componentId: id, displayName: id, version: "1.0", type: "Zip", installDir: `fixture/${id}`, serviceName: "fixture", status: "Installed", lastError: "", generatedPassword: "", isSystemDetected: false, detectionSource: "", availableVersion: "2.0", updateAvailable: true, versionCheckSupported: true, versionCheckFailed: false, installedAtUtc: "2026-01-01T00:00:00Z" });
const result = (id: string, status = "Installed"): ComponentInstallResult => ({ componentId: id, displayName: id, version: "2.0", status, installDir: `fixture/${id}`, serviceName: "", generatedPassword: "", message: status === "Failed" ? "fixture.failed" : "fixture.completed" });
const progress = (): OperationProgress => ({ title: "fixture", running: true, completed: false, failed: false, error: "", steps: [], startedAtUtc: "2026-01-01T00:00:00Z" });
function deferred<T>() { let resolve!: (value: T) => void; let reject!: (error: unknown) => void; const promise = new Promise<T>((yes, no) => { resolve = yes; reject = no; }); return { promise, resolve, reject }; }
async function flush() { for (let i = 0; i < 20; i++) await nextTick(); }
async function finish(work: Promise<void>) { await flush(); await vi.advanceTimersByTimeAsync(2000); await work; }
beforeEach(() => { vi.useFakeTimers(); shared.epoch = 0; vi.stubGlobal("document", { activeElement: null, body: { style: {} } }); vi.stubGlobal("HTMLElement", class {}); });
afterEach(() => { dialogApp?.unmount(); dialogApp = undefined; closeConfirmDialog(); vi.unstubAllGlobals(); app?.unmount(); app = undefined; vi.clearAllTimers(); vi.useRealTimers(); vi.restoreAllMocks(); vi.resetAllMocks(); });
async function mount() {
  const pinia = createPinia(); setActivePinia(pinia); const store = useSoftwareStore();
  useAuthStore().session = { isAuthenticated: true, requiresSetupWizard: false, user: { id: "admin", userName: "admin", email: "admin@example.test", role: "Administrator", preferredLanguage: "en", isTwoFactorEnabled: false, isActive: true, lastLoginAtUtc: null } };
  store.catalog = { manifest: [manifest("php-8.3"), manifest("mysql-8"), manifest("nginx"), manifest("adminer")], defaults: [manifest("php-8.3")], installed: [installed("mysql-8"), installed("nginx"), installed("adminer")] }; store.loaded = true;
  vi.spyOn(store, "fetchCatalog").mockImplementation(async () => { store.loaded = true; return store.catalog!; });
  vi.spyOn(store, "checkForUpdates").mockImplementation(async () => { store.loaded = true; return store.catalog!; });
  vi.spyOn(store, "fetchOperationProgress").mockResolvedValue(progress());
  vi.spyOn(store, "installComponent").mockImplementation(async id => { store.catalog!.installed = [...store.catalog!.installed.filter(item => item.componentId !== id), { ...installed(id), version: "2.0", updateAvailable: false }]; return result(id); });
  vi.spyOn(store, "installDefaultStack").mockImplementation(async () => { store.catalog!.installed.push({ ...installed("php-8.3"), version: "2.0" }); return [result("php-8.3")]; });
  vi.spyOn(store, "removeComponent").mockImplementation(async id => { store.catalog!.installed = store.catalog!.installed.filter(item => item.componentId !== id); return { componentId: id, warnings: [] }; });
  const renderer = createRenderer<object, object>({ createElement: () => ({}), createText: () => ({}), createComment: () => ({}), insert() {}, remove() {}, setText() {}, setElementText() {}, patchProp() {}, parentNode: () => null, nextSibling: () => null });
  app = renderer.createApp({ ...SoftwareView, render: () => h("section") } as Component).use(pinia); app.provide(ssrContextKey, {});
  const state = (app.mount({}).$ as unknown as { setupState: State }).setupState; state.activeWorkspace = "components"; await flush(); return { state, store };
}

// GERCEK useConfirm + GERCEK ConfirmDialog (sahte confirm yok): ConfirmDialog ayni anda tek pencere acar; icerden ikinci confirm() sessizce false doner.
type DialogState = { accept(): Promise<void>; dismiss(): void };
function mountDialog() {
  const renderer = createRenderer<object, object>({ createElement: () => ({}), createText: () => ({}), createComment: () => ({}), insert() {}, remove() {}, setText() {}, setElementText() {}, patchProp() {}, parentNode: () => null, nextSibling: () => null });
  dialogApp = renderer.createApp({ ...ConfirmDialog, render: () => h("section") } as Component); dialogApp.provide(ssrContextKey, {});
  return (dialogApp.mount({}).$ as unknown as { setupState: DialogState }).setupState;
}
const majorRefusal = () => new AxiosError("software.major_upgrade_confirmation_required", "ERR_BAD_REQUEST", undefined, undefined, { status: 409, statusText: "Conflict", headers: {}, config: {} as never, data: { success: false, message: "software.major_upgrade_confirmation_required" } });
async function until(condition: () => boolean) { for (let i = 0; i < 200 && !condition(); i++) await vi.advanceTimersByTimeAsync(10); }

it("a service component asks the major version question AFTER the first dialog closed, and resends with the explicit approval", async () => {
  const { state, store } = await mount(); const dialog = mountDialog();
  vi.mocked(store.installComponent).mockRejectedValueOnce(majorRefusal());
  const work = state.updateComponent(state.manifestRows[1]);
  await until(() => dialogState.open); expect(dialogState.options?.title).toBe("panel.software.updateConfirmTitle");
  await dialog.accept();
  await until(() => dialogState.open); expect(dialogState.options?.title).toBe("panel.software.majorUpdateConfirmTitle");
  await dialog.accept(); await finish(work);
  expect(store.installComponent).toHaveBeenNthCalledWith(1, "mysql-8", true);
  expect(store.installComponent).toHaveBeenNthCalledWith(2, "mysql-8", true, true);
});

it("declining the major version question sends nothing and says the component was not updated", async () => {
  const { state, store } = await mount(); const dialog = mountDialog();
  vi.mocked(store.installComponent).mockRejectedValueOnce(majorRefusal());
  const work = state.updateComponent(state.manifestRows[1]);
  await until(() => dialogState.open); await dialog.accept();
  await until(() => dialogState.open); expect(dialogState.options?.title).toBe("panel.software.majorUpdateConfirmTitle");
  dialog.dismiss(); await finish(work);
  expect(store.installComponent).toHaveBeenCalledTimes(1);
  expect(state.notice).toBe("panel.software.majorUpdateDeclined"); expect(state.noticeError).toBe(false);
});
