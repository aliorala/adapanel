import { apiClient } from "./client";

type ApiEnvelope<T> = {
  success: boolean;
  data: T;
  message: string;
  code: number;
};

export type StatBucket = {
  key: string;
  count: number;
};

export type WebStatistics = {
  siteName: string;
  periodDays: number;
  generatedAtUtc: string;
  logPath: string;
  hasData: boolean;
  logDirectoryMissing?: boolean;
  scanLimitReached?: boolean;
  /** Okunamayan günlük dosyası sayısı: >0 ise sayılar o günleri eksik içerir. */
  unreadableFiles?: number;
  /** Günlükte sc-bytes alanı yok: totalBytes sıfır ama "trafik yok" demek değil. */
  bytesFieldMissing?: boolean;
  totalRequests: number;
  uniqueVisitors: number;
  /** true ise sayı üst sınıra dayandı ve gerçek sayının ALTINDA; ekranda "+" ile gösterilir. */
  uniqueVisitorsApproximate: boolean;
  /** true ise istekler önde duran vekilden geldi; ziyaretçi sayısı ölçülemiyor (0 değil). */
  visitorsBehindProxy?: boolean;
  totalBytes: number;
  status2xx: number;
  status3xx: number;
  status4xx: number;
  status5xx: number;
  topPages: StatBucket[];
  topReferrers: StatBucket[];
  dailyHits: StatBucket[];
};

export async function getSiteStatistics(siteName: string, days = 7) {
  const response = await apiClient.get<ApiEnvelope<WebStatistics>>(
    `/sites/${encodeURIComponent(siteName)}/statistics`,
    { params: { days } }
  );
  return response.data.data;
}
