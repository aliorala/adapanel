import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createPinia, setActivePinia } from "pinia";

const getMySubscription = vi.fn();
const getMySubscriptionStatus = vi.fn();
vi.mock("../api/subscriptions", () => ({
  getMySubscription: (...args: unknown[]) => getMySubscription(...args),
  getMySubscriptionStatus: (...args: unknown[]) => getMySubscriptionStatus(...args)
}));

import { isReadOnlyMode } from "../api/client";
import { SUBSCRIPTION_REFRESH_MS, useSubscriptionStore } from "./subscription";

const usage = (isSuspended: boolean) => ({ isSuspended, suspendReason: "manual" });
const status = (isSuspended: boolean) => ({ isSuspended, suspendReason: "manual", suspendedAtUtc: null, expiresAtUtc: null, isExpired: false });

/**
 * Madde 20: askı kaldırılınca/konunca müşteri ekranı sayfa yenilenmeden yetişir.
 */
describe("subscription store auto refresh", () => {
  beforeEach(() => {
    vi.useFakeTimers();
    // Test ortamı düğüm (jsdom yok): sekme olaylarını taklit eden en küçük pencere/belge.
    vi.stubGlobal("document", Object.assign(new EventTarget(), { hidden: false }));
    vi.stubGlobal("window", new EventTarget());
    setActivePinia(createPinia());
    getMySubscription.mockReset();
    getMySubscriptionStatus.mockReset();
  });
  afterEach(() => {
    useSubscriptionStore().reset();
    vi.useRealTimers();
    vi.unstubAllGlobals();
  });

  it("askı kalkınca 60 sn içinde ekran açılır, askı gelince kapanır", async () => {
    const store = useSubscriptionStore();
    getMySubscription.mockResolvedValueOnce(usage(true));
    await store.fetchMine();
    store.startAutoRefresh();
    expect(store.isSuspended).toBe(true);
    expect(isReadOnlyMode()).toBe(true);

    getMySubscriptionStatus.mockResolvedValueOnce(status(false));
    await vi.advanceTimersByTimeAsync(SUBSCRIPTION_REFRESH_MS);
    expect(store.isSuspended).toBe(false);
    expect(isReadOnlyMode()).toBe(false);

    getMySubscriptionStatus.mockResolvedValueOnce(status(true));
    await vi.advanceTimersByTimeAsync(SUBSCRIPTION_REFRESH_MS);
    expect(store.isSuspended).toBe(true);
    expect(isReadOnlyMode()).toBe(true);
    // Tazeleme AĞIR kullanım ucunu (trafik günlüğü + disk) bir daha çağırmaz: yalnız ilk yükleme çağırdı.
    expect(getMySubscription).toHaveBeenCalledTimes(1);
    expect(getMySubscriptionStatus).toHaveBeenCalledTimes(2);
  });

  it("okuma başarısız olursa son bilinen durum korunur", async () => {
    const store = useSubscriptionStore();
    getMySubscription.mockResolvedValueOnce(usage(true));
    await store.fetchMine();
    store.startAutoRefresh();

    getMySubscriptionStatus.mockRejectedValueOnce(new Error("ağ"));
    await vi.advanceTimersByTimeAsync(SUBSCRIPTION_REFRESH_MS);
    expect(store.isSuspended).toBe(true);
    expect(isReadOnlyMode()).toBe(true);
  });

  it("sekme yeniden odaklanınca tazeler", async () => {
    const store = useSubscriptionStore();
    getMySubscription.mockResolvedValueOnce(usage(true));
    await store.fetchMine();
    store.startAutoRefresh();
    await vi.advanceTimersByTimeAsync(15_000);

    getMySubscriptionStatus.mockResolvedValueOnce(status(false));
    window.dispatchEvent(new Event("focus"));
    await vi.advanceTimersByTimeAsync(0);
    expect(store.isSuspended).toBe(false);
  });

  it("reset zamanlayıcıyı durdurur (çıkıştan sonra istek atılmaz)", async () => {
    const store = useSubscriptionStore();
    getMySubscriptionStatus.mockResolvedValue(status(false));
    store.startAutoRefresh();
    store.reset();
    await vi.advanceTimersByTimeAsync(SUBSCRIPTION_REFRESH_MS * 3);
    expect(getMySubscription).not.toHaveBeenCalled();
    expect(getMySubscriptionStatus).not.toHaveBeenCalled();
  });

  it("ekran zamanlayıcıyı yalnız oturum hâlâ geçerliyken (current() denetiminden SONRA) başlatır", () => {
    const sources = import.meta.glob("../views/SetupWizardView.vue", { query: "?raw", import: "default", eager: true }) as Record<string, string>;
    const source = Object.values(sources)[0] ?? "";
    const start = source.indexOf("subscriptionStore.startAutoRefresh()");
    expect(start).toBeGreaterThan(0);
    const check = source.lastIndexOf("if (!current()) return false;", start);
    const fetch = source.lastIndexOf("await subscriptionStore.fetchMine();", start);
    expect(check).toBeGreaterThan(fetch);
  });
});
