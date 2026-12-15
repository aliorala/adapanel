import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createPinia, setActivePinia } from "pinia";

const getMySubscription = vi.fn();
vi.mock("../api/subscriptions", () => ({ getMySubscription: (...args: unknown[]) => getMySubscription(...args) }));

import { isReadOnlyMode } from "../api/client";
import { SUBSCRIPTION_REFRESH_MS, useSubscriptionStore } from "./subscription";

const usage = (isSuspended: boolean) => ({ isSuspended, suspendReason: "manual" });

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

    getMySubscription.mockResolvedValueOnce(usage(false));
    await vi.advanceTimersByTimeAsync(SUBSCRIPTION_REFRESH_MS);
    expect(store.isSuspended).toBe(false);
    expect(isReadOnlyMode()).toBe(false);

    getMySubscription.mockResolvedValueOnce(usage(true));
    await vi.advanceTimersByTimeAsync(SUBSCRIPTION_REFRESH_MS);
    expect(store.isSuspended).toBe(true);
    expect(isReadOnlyMode()).toBe(true);
  });

  it("okuma başarısız olursa son bilinen durum korunur", async () => {
    const store = useSubscriptionStore();
    getMySubscription.mockResolvedValueOnce(usage(true));
    await store.fetchMine();
    store.startAutoRefresh();

    getMySubscription.mockRejectedValueOnce(new Error("ağ"));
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

    getMySubscription.mockResolvedValueOnce(usage(false));
    window.dispatchEvent(new Event("focus"));
    await vi.advanceTimersByTimeAsync(0);
    expect(store.isSuspended).toBe(false);
  });

  it("reset zamanlayıcıyı durdurur (çıkıştan sonra istek atılmaz)", async () => {
    const store = useSubscriptionStore();
    getMySubscription.mockResolvedValue(usage(false));
    store.startAutoRefresh();
    store.reset();
    await vi.advanceTimersByTimeAsync(SUBSCRIPTION_REFRESH_MS * 3);
    expect(getMySubscription).not.toHaveBeenCalled();
  });
});
