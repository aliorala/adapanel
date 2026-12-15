import { defineStore } from "pinia";

import { getSessionEpoch, setReadOnlyMode } from "../api/client";
import { getMySubscription, getMySubscriptionStatus, type SubscriptionUsage } from "../api/subscriptions";

/**
 * Oturum açan kiracının kendi aboneliği — ASKI DURUMUNUN TEK KAYNAĞI.
 *
 * NEDEN: abonelik askıya alındığında sunucu bütün durum değiştiren istekleri
 * `403 subscription.suspended_readonly` ile reddediyor. Banner ve salt okunur mod aynı bayrağı
 * okumazsa panel iki farklı gerçeği anlatır: üstte "her şey yolunda", düğmede kırmızı hata.
 *
 * Bayrak set edilirken `setReadOnlyMode` ile API kapısına da yazılır (bkz. `api/client.ts`):
 * böylece askıdaki kullanıcının yazma isteği ağa hiç çıkmaz ve ekranlar sunucudan gelmiş gibi
 * çevrilebilir bir mesaj görür.
 */
/** Askı durumu sunucudan en sık bu aralıkla (ms) yeniden okunur. */
export const SUBSCRIPTION_REFRESH_MS = 60_000;
/** Sekme yeniden odaklanınca yapılan okumalar arasındaki en kısa süre (ms). */
const FOCUS_REFRESH_MIN_GAP_MS = 10_000;

let refreshTimer: ReturnType<typeof setInterval> | null = null;
let focusListening = false;
let refreshing = false;
let lastRefreshAt = 0;
let stopFocusListening: () => void = () => undefined;

export const useSubscriptionStore = defineStore("subscription", {
  state: () => ({
    usage: null as SubscriptionUsage | null,
    /** Ölçüm YAPILDI mı. false iken "askıda değil" demek, ölçmeden karar vermek olurdu. */
    loaded: false
  }),
  getters: {
    isSuspended: (state): boolean => state.usage?.isSuspended === true,
    /** "traffic" | "expired" | "manual" — arayüz `panel.subscription.reason.*` ile çevirir. */
    suspendReason: (state): string => state.usage?.suspendReason || "manual"
  },
  actions: {
    /**
     * Kendi aboneliğini çeker. Yönetici askıya takılmadığı için ÇAĞRILMAZ; uç zaten
     * yöneticide anlamlı bir kayıt döndürmez.
     */
    async fetchMine() {
      const epoch = getSessionEpoch();
      try {
        this.usage = await getMySubscription();
      } catch {
        if (epoch !== getSessionEpoch()) return;
        // Abonelik kaydı yoksa/okunamadıysa kısıt UYDURMAYIZ: sunucu son sözü zaten söylüyor.
        this.usage = null;
      } finally {
        if (epoch === getSessionEpoch()) {
          this.loaded = true;
          this.applyReadOnly();
        }
      }
    },
    /**
     * Askı durumunu SESSİZCE tazeler (ilk yüklemeden sonra). Okuma BAŞARISIZ olursa son bilinen durum
     * korunur: geçici bir ağ hatası askıdaki kullanıcının ekranını yanlışlıkla açmamalı (ya da tersi).
     * Asıl denetim sunucuda kalır; burada yalnız ekranın gerçeğe yetişmesi sağlanır.
     */
    async refresh() {
      if (refreshing) return;
      const epoch = getSessionEpoch();
      refreshing = true;
      try {
        // HAFİF uç: yalnız askı/süre durumu. Tam kullanım (trafik günlüğü, disk) burada ÖLÇÜLMEZ.
        const status = await getMySubscriptionStatus();
        if (epoch !== getSessionEpoch()) return;
        if (this.usage) {
          this.usage = {
            ...this.usage,
            isSuspended: status.isSuspended,
            suspendReason: status.suspendReason ?? "",
            suspendedAtUtc: status.suspendedAtUtc,
            expiresAtUtc: status.expiresAtUtc,
            isExpired: status.isExpired
          } as SubscriptionUsage;
        } else {
          this.usage = {
            isSuspended: status.isSuspended,
            suspendReason: status.suspendReason ?? "",
            suspendedAtUtc: status.suspendedAtUtc,
            expiresAtUtc: status.expiresAtUtc,
            isExpired: status.isExpired
          } as SubscriptionUsage;
        }
        this.loaded = true;
        this.applyReadOnly();
      } catch {
        // Son bilinen durum korunur; bir sonraki turda yeniden denenir.
      } finally {
        refreshing = false;
        lastRefreshAt = Date.now();
      }
    },
    /**
     * Kiracı oturumu için otomatik tazelemeyi başlatır: en sık 60 sn'de bir ve sekme yeniden
     * odaklanınca. Sekme arka plandayken zamanlayıcı boşa çalışmaz. Çağrı tekrarlanabilir.
     */
    startAutoRefresh() {
      if (refreshTimer === null) {
        refreshTimer = setInterval(() => {
          if (typeof document === "undefined" || !document.hidden) void this.refresh();
        }, SUBSCRIPTION_REFRESH_MS);
      }
      if (!focusListening && typeof document !== "undefined" && typeof window !== "undefined") {
        focusListening = true;
        const onFocus = () => {
          if (refreshTimer === null) return;
          if (document.hidden) return;
          if (Date.now() - lastRefreshAt < FOCUS_REFRESH_MIN_GAP_MS) return;
          void this.refresh();
        };
        document.addEventListener("visibilitychange", onFocus);
        window.addEventListener("focus", onFocus);
        stopFocusListening = () => {
          document.removeEventListener("visibilitychange", onFocus);
          window.removeEventListener("focus", onFocus);
          focusListening = false;
        };
      }
    },
    stopAutoRefresh() {
      if (refreshTimer !== null) {
        clearInterval(refreshTimer);
        refreshTimer = null;
      }
      stopFocusListening();
      lastRefreshAt = 0;
    },
    /** Oturum kapanınca: bayrak bir sonraki kullanıcıya sızmamalı. */
    reset() {
      this.stopAutoRefresh();
      this.usage = null;
      this.loaded = false;
      this.applyReadOnly();
    },
    applyReadOnly() {
      setReadOnlyMode(this.isSuspended ? "subscription.suspended_readonly" : "");
    }
  }
});
