import type { BackupRecord } from "../api/backup";

export type LinkedDatabase = { engine: string; name: string };

/** Sunucudaki `DatabaseResourceIdentity.NormalizeEngine` ile AYNI eşleme (kural iki yerde ayrışmasın). */
export function normalizeEngine(engine: string | null | undefined): string {
  const value = (engine ?? "").trim().toLowerCase();
  if (value === "postgres") return "postgresql";
  if (value === "sqlserver") return "mssql";
  return value;
}

function databaseKey(engine: string | null | undefined, name: string | null | undefined): string {
  const trimmed = (name ?? "").trim();
  return `${normalizeEngine(engine)}|${normalizeEngine(engine) === "postgresql" ? trimmed : trimmed.toLowerCase()}`;
}

/**
 * Bir sitenin içindeki Yedekler sekmesinde hangi kayıtlar görünür?
 *
 * - O sitenin site yedekleri (eskiden YALNIZ bunlardı: veritabanı yedeği hiç görünmüyordu, bu ekrandan
 *   "Veritabanı yedeği" alınınca bile kayıt listeden kayboluyordu);
 * - siteye BAĞLI veritabanlarının yedekleri (kaynak "motor:ad");
 * - motor genelinde alınmış (ad boş, "motor:") veritabanı yedekleri: bu ekranın kendi düğmesi bunu üretir
 *   ve içinde sitenin veritabanı da vardır.
 * Başka sitelerin / başka veritabanlarının yedekleri görünmez (geri yükleme yıkıcıdır; bağlam dışı satır riskli).
 */
export function backupBelongsToSite(record: BackupRecord, siteName: string, linked: readonly LinkedDatabase[]): boolean {
  if (record.type === "site") return record.source === siteName;
  if (record.type !== "database") return false;
  const separator = record.source.indexOf(":");
  if (separator <= 0) return false;
  const engine = record.source.slice(0, separator);
  const name = record.source.slice(separator + 1);
  if (name.trim() === "") return true;
  const key = databaseKey(engine, name);
  return linked.some((database) => databaseKey(database.engine, database.name) === key);
}
