import { getComponentRemovalImpact } from "../api/software";

type Translate = (key: string, params?: Record<string, unknown>) => string;

export type RemovalDialogExtras = {
  /** Onay penceresinin "etkilenenler" listesine eklenecek satırlar. */
  impact: string[];
  /** Veriyi de silmek için AÇIK onay kutusu (varsayılan kapalı). Veri tutmayan bileşenlerde yok. */
  checkbox?: { label: string; hint: string; value: boolean };
  /** Sunucunun veri silme onayı için beklediği ad. */
  confirmationName: string;
  holdsData: boolean;
};

/**
 * Kaldırma penceresi için veri bilgisi: veri nerede KALIR, hangi veritabanı/posta alanlarının hizmeti DURUR.
 * Bilgi okunamazsa pencere bunu söyler; varsayılan yine "veri korunur"dur (sunucu kuralı), kullanıcı yanılmaz.
 */
export async function loadRemovalDialogExtras(t: Translate, componentId: string, displayName: string): Promise<RemovalDialogExtras> {
  try {
    const info = await getComponentRemovalImpact(componentId);
    if (!info.holdsData) return { impact: [], confirmationName: displayName, holdsData: false };
    const impact: string[] = [];
    if (info.dataPaths.length) impact.push(t("panel.software.removal.dataKept", { paths: info.dataPaths.join("; ") }));
    for (const path of info.externalDataPaths) impact.push(t("panel.software.removal.externalData", { path }));
    if (info.affectedDatabases.length) {
      impact.push(t("panel.software.removal.databasesStop", { count: info.affectedDatabases.length, names: info.affectedDatabases.join(", ") }));
    }
    if (info.affectedMailDomains.length) {
      impact.push(t("panel.software.removal.mailStop", { count: info.affectedMailDomains.length, names: info.affectedMailDomains.join(", ") }));
    }
    if (!info.affectedMeasured) impact.push(t("panel.software.removal.affectedUnknown"));
    impact.push(t("panel.software.removal.reinstallReuse"));
    return {
      impact,
      confirmationName: info.confirmationName,
      holdsData: true,
      checkbox: {
        label: t("panel.software.removal.deleteDataLabel"),
        hint: t("panel.software.removal.deleteDataHint", { name: info.confirmationName }),
        value: false
      }
    };
  } catch {
    return {
      impact: [t("panel.software.removal.impactUnavailable")],
      confirmationName: displayName,
      holdsData: false
    };
  }
}
