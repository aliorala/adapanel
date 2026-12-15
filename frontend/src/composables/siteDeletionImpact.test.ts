import { beforeEach, describe, expect, it, vi } from "vitest";

const getSiteDeletionPlan = vi.fn();
vi.mock("../api/sites", () => ({ getSiteDeletionPlan: (...args: unknown[]) => getSiteDeletionPlan(...args) }));

import { confirmUnmeasuredDeletion, describeSiteDeletionPlan, loadSiteDeletionImpact } from "./siteDeletionImpact";

const t = (key: string) => key;
const plan = {
  siteName: "ornek",
  physicalPath: "C:\\sites\\ornek",
  applicationRootPath: "",
  hasDnsZone: true,
  mailDomains: ["ornek.com"],
  ftpUsers: ["ftp_ornek"],
  databases: ["ornek_db"],
  hasReverseProxy: false,
  hasDiskQuota: false,
  hasGitDeployment: false,
  hasAppRuntime: true,
  dockerContainers: ["ornek-web"],
  customerAssignments: 1,
  scheduledTasks: 2
};

/** Madde 21: site listesi ve site panosu AYNI gerçek silme listesini gösterir. */
describe("site deletion impact", () => {
  beforeEach(() => getSiteDeletionPlan.mockReset());

  it("posta, FTP, veritabanı, görev, sertifika, yedek, uygulama ortamı ve Docker etkisini listeler", () => {
    const text = describeSiteDeletionPlan(plan, t).join("\n");
    for (const needle of [
      "panel.sites.deletePlan.mail: ornek.com",
      "panel.sites.deletePlan.ftp: ftp_ornek",
      "panel.sites.deletePlan.databases: ornek_db",
      "panel.sites.deletePlan.scheduledTasks: 2",
      "panel.sites.deletePlan.certificate",
      "panel.sites.deletePlan.backups",
      "panel.sites.deletePlan.appRuntime",
      "panel.sites.deletePlan.docker: ornek-web",
      "panel.sites.deletePlan.files: C:\\sites\\ornek"
    ]) {
      expect(text).toContain(needle);
    }
  });

  it("okunamayan bölümler listede yazılır ve silme AYRI onay ister", async () => {
    getSiteDeletionPlan.mockResolvedValueOnce({ ...plan, mailDomains: [], unmeasuredSections: ["mail", "databases"] });
    const impact = await loadSiteDeletionImpact("ornek", t);
    expect(impact?.hasUnmeasured).toBe(true);
    expect(impact?.lines[0]).toContain("panel.sites.deletePlan.section.mail");
    expect(impact?.lines[0]).toContain("panel.sites.deletePlan.section.databases");

    const reddet = vi.fn().mockResolvedValue(false);
    expect(await confirmUnmeasuredDeletion(reddet, impact!, "ornek", t as never)).toBe(false);
    expect(reddet).toHaveBeenCalledTimes(1);

    const sormaz = vi.fn();
    expect(await confirmUnmeasuredDeletion(sormaz, { lines: [], hasUnmeasured: false }, "ornek", t as never)).toBe(true);
    expect(sormaz).not.toHaveBeenCalled();
  });

  it("plan okunamazsa null döner (onay açılmaz)", async () => {
    getSiteDeletionPlan.mockRejectedValueOnce(new Error("500"));
    expect(await loadSiteDeletionImpact("ornek", t)).toBeNull();
  });

  it("iki ekran da aynı modülü kullanır ve plan okunamazsa onayı açmaz", () => {
    const sources = import.meta.glob("../views/{SitesView,WebsiteWorkspaceView}.vue", { query: "?raw", import: "default", eager: true }) as Record<string, string>;
    expect(Object.keys(sources)).toHaveLength(2);
    for (const source of Object.values(sources)) {
      expect(source).toContain("loadSiteDeletionImpact");
      expect(source).toContain("confirmUnmeasuredDeletion");
      expect(source).toContain("panel.sites.deletePlan.unavailableBlocked");
    }
  });
});
