import { afterEach, expect, it, vi } from "vitest";
import type { AxiosResponse } from "axios";
import { apiClient } from "../api/client";
import { removeSoftwareComponent } from "../api/software";
import { loadRemovalDialogExtras } from "./componentRemoval";

const t = (key: string, params?: Record<string, unknown>) => `${key}${params ? JSON.stringify(params) : ""}`;
const ok = (data: unknown) => ({ data: { success: true, data } }) as AxiosResponse;
const impact = (patch: Record<string, unknown> = {}) => ({
  componentId: "mariadb-11", displayName: "MariaDB 11", holdsData: true, dataKind: "database",
  dataPaths: ["C:\\ProgramData\\AdaPanel\\runtimes\\mariadb\\11\\data"], externalDataPaths: [],
  confirmationName: "MariaDB 11", affectedDatabases: ["shop (example.com)"], affectedMailDomains: [], affectedMeasured: true, ...patch
});

afterEach(() => vi.restoreAllMocks());

it("tells where the data stays, what stops, and offers data deletion only as an unticked opt-in", async () => {
  vi.spyOn(apiClient, "get").mockResolvedValue(ok(impact()));

  const extras = await loadRemovalDialogExtras(t, "mariadb-11", "MariaDB 11");

  expect(extras.holdsData).toBe(true);
  expect(extras.checkbox?.value).toBe(false);
  expect(extras.impact.join("\n")).toContain("panel.software.removal.dataKept");
  expect(extras.impact.join("\n")).toContain("data");
  expect(extras.impact.join("\n")).toContain("panel.software.removal.databasesStop");
  expect(extras.impact.join("\n")).toContain("shop (example.com)");
  expect(extras.confirmationName).toBe("MariaDB 11");
});

it("says the affected list may be incomplete when it could not be measured", async () => {
  vi.spyOn(apiClient, "get").mockResolvedValue(ok(impact({ affectedDatabases: [], affectedMeasured: false })));
  const extras = await loadRemovalDialogExtras(t, "mariadb-11", "MariaDB 11");
  expect(extras.impact.join("\n")).toContain("panel.software.removal.affectedUnknown");
});

it("shows no data options for a component without data", async () => {
  vi.spyOn(apiClient, "get").mockResolvedValue(ok(impact({ componentId: "nginx", holdsData: false, dataPaths: [] })));
  const extras = await loadRemovalDialogExtras(t, "nginx", "Nginx");
  expect(extras.checkbox).toBeUndefined();
  expect(extras.impact).toEqual([]);
});

it("does not hide an unreadable impact: it says so and offers no deletion", async () => {
  vi.spyOn(apiClient, "get").mockRejectedValue(new Error("network"));
  const extras = await loadRemovalDialogExtras(t, "mariadb-11", "MariaDB 11");
  expect(extras.impact).toEqual(["panel.software.removal.impactUnavailable"]);
  expect(extras.checkbox).toBeUndefined();
});

it("sends the data-deletion request and the typed name only when explicitly asked", async () => {
  const del = vi.spyOn(apiClient, "delete").mockResolvedValue(ok({ componentId: "redis", warnings: [], dataDeleted: true }));

  const result = await removeSoftwareComponent("redis", { deleteData: true, confirmName: "Redis" });

  expect(del).toHaveBeenCalledWith("/software/redis", { params: { deleteData: true, confirmName: "Redis" } });
  expect(result.dataDeleted).toBe(true);
  del.mockClear();
  await removeSoftwareComponent("redis");
  expect(del).toHaveBeenCalledWith("/software/redis");
});
