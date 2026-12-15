/**
 * Abonelik bitiş günü kuralı — sunucudaki `SubscriptionExpiry` ile AYNI kural.
 *
 * Kayıtlı değer bir GÜNDÜR: abonelik, o günün Türkiye saatiyle (UTC+3, yaz saati yok) sonuna
 * kadar açık kalır. Gün, tarayıcının saat diliminden DEĞİL, Türkiye takviminden okunur; yoksa
 * aynı kayıt farklı bölgelerde farklı günü gösterirdi.
 */
const TURKEY_OFFSET_MS = 3 * 60 * 60 * 1000;

/** `yyyy-MM-dd` (Türkiye günü). Geçersiz değerde boş dizge. */
export function expiryDay(iso: string | null | undefined): string {
  if (!iso) return "";
  const at = new Date(iso);
  if (Number.isNaN(at.getTime())) return "";
  const shifted = new Date(at.getTime() + TURKEY_OFFSET_MS);
  // Uç değerler (sunucudaki Min/Max ile aynı): yıl 9999'u aşan/0001'in altına inen gün sınıra sıkıştırılır;
  // aksi hâlde toISOString "+010000-..." gibi tarih alanına yazılamayan bir biçim üretir.
  if (Number.isNaN(shifted.getTime()) || shifted.getUTCFullYear() > 9999) return "9999-12-31";
  if (shifted.getUTCFullYear() < 1) return "0001-01-01";
  return shifted.toISOString().slice(0, 10);
}

/** `<input type="date">` değerinden kayıt biçimi: günün 00:00 UTC'si (sunucunun eski kayıtlarıyla aynı). */
export function expiryStoredValue(day: string): string | null {
  if (!day) return null;
  const at = new Date(`${day}T00:00:00.000Z`);
  return Number.isNaN(at.getTime()) ? null : at.toISOString();
}
