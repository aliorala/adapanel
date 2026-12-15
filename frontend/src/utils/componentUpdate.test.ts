import { expect, it } from "vitest";
import { restartsOnUpdate } from "./componentUpdate";

type ManifestEntry = { id: string; serviceName?: string };
const rawManifest = Object.values(import.meta.glob<string>("../../../components.json", { query: "?raw", import: "default", eager: true }))[0] ?? "";
const manifest = JSON.parse(rawManifest.replace(/^\uFEFF/, "")) as ManifestEntry[] | { components: ManifestEntry[] };
const entries = Array.isArray(manifest) ? manifest : manifest.components;

it("reads the real manifest", () => { expect(entries.length).toBeGreaterThan(10); });

it("asks for the restart confirmation for Docker, whose manifest id is docker-engine and not docker", () => {
  expect(entries.some((entry) => entry.id === "docker-engine")).toBe(true);
  expect(restartsOnUpdate({ id: "docker-engine", serviceName: "docker" })).toBe(true);
  // Kimlik listesi bir gün ayrışsa bile manifestte servisi olan her bileşen onay ister.
  expect(restartsOnUpdate({ id: "future-engine", serviceName: "AdaFuture" })).toBe(true);
});

it("every component the manifest gives a Windows service confirms before an update, and tool-only components do not", () => {
  for (const entry of entries.filter((item) => item.serviceName?.trim())) {
    expect(restartsOnUpdate(entry), entry.id).toBe(true);
  }
  expect(restartsOnUpdate({ id: "phpmyadmin", serviceName: "" })).toBe(false);
});
