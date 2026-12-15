import { expect, it } from "vitest";
import { expiryDay, expiryStoredValue } from "./subscriptionExpiry";

// Sunucudaki SubscriptionExpiry ile aynı uç değer davranışı: istisna yok, tarih alanına yazılabilir biçim.
it("9999 sonu +3 saat yıl 10000'e taşsa da gün 9999-12-31 kalır", () => {
  expect(expiryDay("9999-12-31T23:59:59.000Z")).toBe("9999-12-31");
  expect(expiryDay("9999-12-31T00:00:00.000Z")).toBe("9999-12-31");
});

it("0001 başı sınırda gün geçerli biçimdedir", () => {
  expect(expiryDay("0001-01-01T00:00:00.000Z")).toBe("0001-01-01");
});

it("en büyük gün kayıt biçimine istisnasız çevrilir ve geri okunur", () => {
  const kayit = expiryStoredValue("9999-12-31");
  expect(kayit).toBe("9999-12-31T00:00:00.000Z");
  expect(expiryDay(kayit)).toBe("9999-12-31");
});
