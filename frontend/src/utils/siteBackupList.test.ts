import { describe, expect, it } from "vitest";
import type { BackupRecord } from "../api/backup";
import { backupBelongsToSite } from "./siteBackupList";

function record(type: string, source: string): BackupRecord {
  return { id: `${type}-${source}`, name: source, type, source } as BackupRecord;
}

describe("backupBelongsToSite (Dosyalar > Yedekler)", () => {
  const linked = [{ engine: "mariadb", name: "Shop_DB" }, { engine: "postgresql", name: "Crm" }];

  it("shows the site's own site backups and hides other sites'", () => {
    expect(backupBelongsToSite(record("site", "a.example.com"), "a.example.com", linked)).toBe(true);
    expect(backupBelongsToSite(record("site", "b.example.com"), "a.example.com", linked)).toBe(false);
  });

  it("shows database backups of the site's linked databases (was: never shown)", () => {
    expect(backupBelongsToSite(record("database", "mariadb:shop_db"), "a.example.com", linked)).toBe(true);
    expect(backupBelongsToSite(record("database", "postgres:Crm"), "a.example.com", linked)).toBe(true);
  });

  it("hides database backups of databases that are not linked to the site", () => {
    expect(backupBelongsToSite(record("database", "mariadb:other"), "a.example.com", linked)).toBe(false);
    expect(backupBelongsToSite(record("database", "postgresql:crm"), "a.example.com", linked)).toBe(false); // PostgreSQL adları büyük/küçük harfe duyarlı
  });

  it("keeps the engine-wide backup this screen's own button creates", () => {
    expect(backupBelongsToSite(record("database", "mariadb:"), "a.example.com", [])).toBe(true);
  });

  it("never shows panel or subscription backups in a site context", () => {
    expect(backupBelongsToSite(record("panel", "panel"), "a.example.com", linked)).toBe(false);
    expect(backupBelongsToSite(record("subscription", "x"), "a.example.com", linked)).toBe(false);
  });
});
