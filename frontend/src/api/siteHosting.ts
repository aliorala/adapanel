import { apiClient } from "./client";

type ApiEnvelope<T> = { success: boolean; data: T; message: string; code: number };

// Durum koduna göre sitenin kendi hata belgesi (IIS httpErrors/error).
export type SiteErrorPage = {
  statusCode: number;
  path: string;
};

// Uzantı → MIME türü eşlemesi (IIS staticContent/mimeMap).
export type SiteMimeType = {
  extension: string;
  mimeType: string;
};

export type SiteHostingSettings = {
  /** Musteri cagrisinda bant genisligi/baglanti degerleri yok sayildi. */
  tenantLimitsIgnored?: boolean;
  siteName: string;
  maximumBandwidthBytesPerSecond: number;
  maximumConnections: number;
  deniedIpAddresses: string[];
  redirectUrl: string;
  directoryBrowsingEnabled: boolean;
  defaultDocuments: string[];
  detailedErrorsEnabled: boolean;
  staticCompressionEnabled: boolean;
  dynamicCompressionEnabled: boolean;
  maximumUploadBytes: number;
  /** İstek alanı: kullanıcı yükleme limitine dokunmadıysa true (sunucu mevcut değeri korur). */
  keepMaximumUploadBytes?: boolean;
  hotlinkProtectionEnabled: boolean;
  allowedReferrerHosts: string[];
  protectedExtensions: string[];
  customErrorPages: SiteErrorPage[];
  mimeTypes: SiteMimeType[];
  hstsEnabled: boolean;
  hstsMaxAgeSeconds: number;
  hstsIncludeSubDomains: boolean;
  hstsPreload: boolean;
  webConfigReadFailed?: boolean;
  ipAllowListMode?: boolean;
  allowedIpAddresses?: string[];
  webConfigVersion?: string;
  expectedWebConfigVersion?: string | null;
  webConfigReadDetail?: string;
  // web.config DISKE indi mi ve IIS onu okuyabildi mi? UC DEGERLI olcum.
  webConfigWrite?: {
    reparsed: boolean;
    matches: boolean;
    rolledBack: boolean;
    iisProbed: boolean;
    iisAccepted: boolean;
    detail: string;
    verified: boolean;
    failed: boolean;
    iisVerified: boolean;
    noticeKey: string;
  };
};

export async function getSiteHostingSettings(siteName: string) {
  const response = await apiClient.get<ApiEnvelope<SiteHostingSettings>>(`/sites/${encodeURIComponent(siteName)}/hosting-settings`);
  return response.data.data;
}

export async function updateSiteHostingSettings(siteName: string, payload: Omit<SiteHostingSettings, "siteName">) {
  const response = await apiClient.put<ApiEnvelope<SiteHostingSettings>>(`/sites/${encodeURIComponent(siteName)}/hosting-settings`, payload);
  return response.data.data;
}

export async function runComposerInstall(siteName: string) {
  const response = await apiClient.post<ApiEnvelope<{ exitCode: number; output: string; error: string }>>(
    `/sites/${encodeURIComponent(siteName)}/hosting-settings/composer-install`,
    {}
  );
  return response.data.data;
}

// profesyonel paneller gibi keyfi Composer komutu (update, require monolog/monolog, dump-autoload, vb.).
export async function runComposerCommand(siteName: string, command: string) {
  const response = await apiClient.post<ApiEnvelope<{ exitCode: number; output: string; error: string }>>(
    `/sites/${encodeURIComponent(siteName)}/hosting-settings/composer-command`,
    { command }
  );
  return response.data.data;
}

// Laravel Artisan komutu (migrate, cache:clear, key:generate, config:cache, route:list, vb.).
export async function runArtisanCommand(siteName: string, command: string) {
  const response = await apiClient.post<ApiEnvelope<{ exitCode: number; output: string; error: string }>>(
    `/sites/${encodeURIComponent(siteName)}/hosting-settings/artisan-command`,
    { command }
  );
  return response.data.data;
}

// Node.js komutu (npm install / npm run <script> vb.).
export async function runNodeCommand(siteName: string, command: string) {
  const response = await apiClient.post<ApiEnvelope<{ exitCode: number; output: string; error: string }>>(
    `/sites/${encodeURIComponent(siteName)}/hosting-settings/node-command`,
    { command }
  );
  return response.data.data;
}

// WP-CLI komutu (plugin/tema/çekirdek yönetimi, search-replace, cache flush, vb.).
export async function runWpCliCommand(siteName: string, command: string) {
  const response = await apiClient.post<ApiEnvelope<{ exitCode: number; output: string; error: string }>>(
    `/sites/${encodeURIComponent(siteName)}/hosting-settings/wpcli-command`,
    { command }
  );
  return response.data.data;
}

// H1-16: WordPress otomatik güncelleme. Genel WP-CLI ekranında "config" yasak; bu uç sunucuda sabit komutlar çalıştırır.
export type WpAutoUpdateStep = { name: string; exitCode: number; succeeded: boolean; output: string; error: string };
export type WpAutoUpdateResult = { enabled: boolean; steps: WpAutoUpdateStep[]; succeeded: boolean; partiallyApplied: boolean; messageKey: string };
export type WpAutoUpdateStatus = {
  coreValue: string; coreMeasured: boolean;
  pluginsTotal: number; pluginsOn: number; pluginsMeasured: boolean;
  themesTotal: number; themesOn: number; themesMeasured: boolean;
  allEnabled: boolean; allDisabled: boolean;
};

export async function getWpAutoUpdates(siteName: string) {
  const response = await apiClient.get<ApiEnvelope<WpAutoUpdateStatus>>(`/sites/${encodeURIComponent(siteName)}/hosting-settings/wp-auto-updates`);
  return response.data.data;
}

export async function setWpAutoUpdates(siteName: string, enabled: boolean) {
  const response = await apiClient.post<ApiEnvelope<WpAutoUpdateResult>>(
    `/sites/${encodeURIComponent(siteName)}/hosting-settings/wp-auto-updates`,
    { enabled }
  );
  return response.data.data;
}

// Site göçü: kaynak sitenin dosya arşivini (.zip URL) indirip bu siteye açar.
export async function importSiteArchive(siteName: string, archiveUrl: string, cleanFirst: boolean) {
  const response = await apiClient.post<ApiEnvelope<{ siteName: string; filesCopied: number }>>(
    `/sites/${encodeURIComponent(siteName)}/hosting-settings/import-archive`,
    { archiveUrl, cleanFirst }
  );
  return response.data.data;
}

export type RemoteFileMigrationPayload = {
  protocol: string; // ftp | ftps | sftp
  host: string;
  port: number;
  userName: string;
  password: string;
  remotePath: string;
};

export type RemoteFileMigrationResult = {
  siteName: string;
  protocol: string;
  filesDownloaded: number;
  bytesDownloaded: number;
  targetPath: string;
};

// profesyonel goc araci gibi (dosya tarafı): kaynak sunucudan FTP/FTPS/SFTP ile site dosyalarını çeker.
export async function migrateSiteFiles(siteName: string, payload: RemoteFileMigrationPayload) {
  const response = await apiClient.post<ApiEnvelope<RemoteFileMigrationResult>>(
    `/sites/${encodeURIComponent(siteName)}/hosting-settings/migrate-files`,
    payload
  );
  return response.data.data;
}

export type QueueWorkerStatus = {
  running: boolean;
  taskName: string;
  /** `running` OLCULDU mu, yoksa VARSAYILDI mi? */
  measured: boolean;
  detail: string;
  /** Bos ise olculdu ve yolunda; dolu ise gosterilecek uyari anahtari. */
  noticeKey: string;
};

export async function getQueueWorker(siteName: string) {
  const response = await apiClient.get<ApiEnvelope<QueueWorkerStatus>>(
    `/sites/${encodeURIComponent(siteName)}/hosting-settings/queue`
  );
  return response.data.data;
}

export async function startQueueWorker(siteName: string) {
  const response = await apiClient.post<ApiEnvelope<QueueWorkerStatus>>(
    `/sites/${encodeURIComponent(siteName)}/hosting-settings/queue/start`, {}
  );
  return response.data.data;
}

export async function stopQueueWorker(siteName: string) {
  const response = await apiClient.post<ApiEnvelope<QueueWorkerStatus>>(
    `/sites/${encodeURIComponent(siteName)}/hosting-settings/queue/stop`, {}
  );
  return response.data.data;
}

// Laravel scheduler (dakikalık schedule:run) — durum / başlat / durdur.
export async function getLaravelScheduler(siteName: string) {
  const response = await apiClient.get<ApiEnvelope<QueueWorkerStatus>>(
    `/sites/${encodeURIComponent(siteName)}/hosting-settings/scheduler`
  );
  return response.data.data;
}

export async function startLaravelScheduler(siteName: string) {
  const response = await apiClient.post<ApiEnvelope<QueueWorkerStatus>>(
    `/sites/${encodeURIComponent(siteName)}/hosting-settings/scheduler/start`, {}
  );
  return response.data.data;
}

export async function stopLaravelScheduler(siteName: string) {
  const response = await apiClient.post<ApiEnvelope<QueueWorkerStatus>>(
    `/sites/${encodeURIComponent(siteName)}/hosting-settings/scheduler/stop`, {}
  );
  return response.data.data;
}
