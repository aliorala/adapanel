import { describe, expect, it } from "vitest";
import { expiryDay, expiryStoredValue } from "./subscriptionExpiry";

describe("abonelik bitiş günü", () => {
  it("eski kayıt (00:00 UTC) aynı Türkiye gününe çözülür", () => {
    expect(expiryDay("2026-12-20T00:00:00.000Z")).toBe("2026-12-20");
  });

  it("Türkiye gününe düşen başka bir an, o günün tarihini verir", () => {
    // 20 Aralık 22:00 UTC = 21 Aralık 01:00 Türkiye
    expect(expiryDay("2026-12-20T22:00:00.000Z")).toBe("2026-12-21");
  });

  it("tarih alanı değeri kayıt biçimine gidiş-dönüş yapar", () => {
    const stored = expiryStoredValue("2026-12-20");
    expect(stored).toBe("2026-12-20T00:00:00.000Z");
    expect(expiryDay(stored)).toBe("2026-12-20");
  });

  it("boş ve geçersiz değerlerde boş sonuç verir", () => {
    expect(expiryDay(null)).toBe("");
    expect(expiryDay("bozuk")).toBe("");
    expect(expiryStoredValue("")).toBeNull();
  });
});
