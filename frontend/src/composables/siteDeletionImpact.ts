import { getSiteDeletionPlan, type SiteDeletionPlan } from "../api/sites";

type Translate = (key: string) => string;

/**
 * Site silme onayında gösterilen "etkilenecekler" listesinin TEK KAYNAĞI.
 *
 * Neden ayrı bir modül: site listesi ve site panosu aynı silme ucunu çağırır; ama pano sabit üç
 * satır gösteriyor, gerçek listeyi (posta, FTP, veritabanı, zamanlanmış görev...) göstermiyordu.
 * İki ekranın iki ayrı liste kurması, biri güncellenince diğerinin sessizce eski kalması demektir.
 */
export function describeSiteDeletionPlan(plan: SiteDeletionPlan, t: Translate): string[] {
  const items: string[] = [];
  if (plan.mailDomains.length) {
    items.push(`${t("panel.sites.deletePlan.mail")}: ${plan.mailDomains.join(", ")}`);
  }
  if (plan.databases.length) {
    items.push(`${t("panel.sites.deletePlan.databases")}: ${plan.databases.join(", ")}`);
  }
  if (plan.ftpUsers.length) {
    items.push(`${t("panel.sites.deletePlan.ftp")}: ${plan.ftpUsers.join(", ")}`);
  }
  if (plan.hasDnsZone) {
    items.push(t("panel.sites.deletePlan.dns"));
  }
  if (plan.hasReverseProxy) {
    items.push(t("panel.sites.deletePlan.proxy"));
  }
  if (plan.hasDiskQuota) {
    items.push(t("panel.sites.deletePlan.quota"));
  }
  if (plan.hasGitDeployment) {
    items.push(t("panel.sites.deletePlan.git"));
  }
  if (plan.hasAppRuntime) {
    items.push(t("panel.sites.deletePlan.appRuntime"));
  }
  if (plan.dockerContainers?.length) {
    items.push(`${t("panel.sites.deletePlan.docker")}: ${plan.dockerContainers.join(", ")}`);
  }
  if (plan.customerAssignments > 0) {
    items.push(`${t("panel.sites.deletePlan.customers")}: ${plan.customerAssignments}`);
  }
  // Zamanlanmış görevler ayrıca yazılır: bunlar site silinse de tetiklenmeye devam eden
  // gerçek Windows görevleridir, yani kullanıcının en çok şaşıracağı kalem budur.
  if (plan.scheduledTasks > 0) {
    items.push(`${t("panel.sites.deletePlan.scheduledTasks")}: ${plan.scheduledTasks}`);
  }
  // Sunucu sertifika/yedek için plan alanı vermez; silme akışı ise HER sitede SSL kaydını ve
  // yenilemesini kaldırır ve yedek arşivlerine dokunmaz. Bu iki gerçek her zaman yazılır.
  items.push(t("panel.sites.deletePlan.certificate"));
  // OKUNAMAYAN bölümler: "yok" demek değildir, ayrıca ve açıkça yazılır.
  if (plan.unmeasuredSections?.length) {
    items.unshift(`${t("panel.sites.deletePlan.unmeasured")}: ${plan.unmeasuredSections.map(section => t(`panel.sites.deletePlan.section.${section}`)).join(", ")}`);
  }
  items.push(t("panel.sites.deletePlan.backups"));
  items.push(`${t("panel.sites.deletePlan.files")}: ${plan.applicationRootPath || plan.physicalPath}`);
  return items;
}

/**
 * Silme planını okur ve onay listesini kurar. Plan OKUNAMAZSA `null` döner: çağıran silme
 * onayını AÇMAZ. Boş ya da "okunamadı" yazan bir listeyle onay almak, kullanıcıya etkilenen
 * kaynak olmadığını sandırır; oysa silme veritabanlarını, posta alanlarını ve görevleri düşürür.
 */
export type SiteDeletionImpact = { lines: string[]; hasUnmeasured: boolean };

export async function loadSiteDeletionImpact(siteName: string, t: Translate): Promise<SiteDeletionImpact | null> {
  try {
    const plan = await getSiteDeletionPlan(siteName);
    return { lines: describeSiteDeletionPlan(plan, t), hasUnmeasured: (plan.unmeasuredSections?.length ?? 0) > 0 };
  } catch {
    return null;
  }
}

type ConfirmFn = (options: { title: string; message: string; confirmLabel?: string }) => Promise<unknown>;

/**
 * Plan'ın bazı bölümleri ölçülemediyse silme AYRI bir onay ister: kullanıcı listeyi eksik görüyor olabilir.
 * Ölçülemeyen bölüm yoksa true döner (ek onay yok).
 */
export async function confirmUnmeasuredDeletion(
  confirm: ConfirmFn, impact: SiteDeletionImpact, siteName: string, t: Translate & ((key: string, params: Record<string, unknown>) => string),
): Promise<boolean> {
  if (!impact.hasUnmeasured) return true;
  return Boolean(await confirm({
    title: t("panel.sites.deletePlan.unmeasuredTitle", { name: siteName }),
    message: t("panel.sites.deletePlan.unmeasuredMessage"),
    confirmLabel: t("panel.sites.deletePlan.unmeasuredConfirm"),
  }));
}
