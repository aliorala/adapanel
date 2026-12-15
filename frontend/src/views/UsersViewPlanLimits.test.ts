import { describe, expect, it } from "vitest";

// UsersView.vue kaynağı üzerinde yapı sınaması: plana bağlı müşterinin limit alanları plandan gelir, ekran
// bunu söyler ve etkisiz alanı düzenlenebilir bırakmaz; müşteri oluştururken seçilen plan sunucuya GİDER.
const sources = import.meta.glob("./UsersView.vue", { query: "?raw", import: "default", eager: true }) as Record<string, string>;
const source = Object.values(sources)[0] ?? "";

const LIMIT_ALANLARI = ["maxSites", "maxDiskMb", "maxDatabases", "maxMailboxes", "maxScheduledTasks"];

describe("UsersView plan limitleri", () => {
  it("kaynak okunabilir", () => {
    expect(source.length).toBeGreaterThan(1000);
  });

  it.each(LIMIT_ALANLARI)("düzenleme formunda %s alanı plana bağlı müşteride kilitlenir", (alan) => {
    expect(source).toContain(`v-model.number="selectedUserForm.${alan}" type="number" min="0" :disabled="!!selectedPlanName"`);
  });

  it.each(LIMIT_ALANLARI)("oluşturma formunda %s alanı plan seçilince kilitlenir", (alan) => {
    expect(source).toContain(`v-model.number="createUserForm.${alan}" type="number" min="0" :disabled="!!createPlanId"`);
  });

  it("plana bağlı müşteri için nedeni söyleyen not gösterilir", () => {
    expect(source).toContain('data-testid="limits-from-plan"');
    expect(source).toContain('t("panel.users.limitsFromPlan", { plan: selectedPlanName })');
  });

  it("seçilen plan müşteri oluşturma isteğinde planId olarak gönderilir", () => {
    expect(source).toMatch(/planId:\s*createUserForm\.role === "Customer" && !createUserForm\.parentUserId \? createPlanId\.value \|\| null : null/);
  });
});
