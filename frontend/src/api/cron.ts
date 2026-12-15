import { apiClient } from "./client";

type ApiEnvelope<T> = {
  success: boolean;
  data: T;
  message: string;
  code: number;
};

export type ScheduledTask = {
  name: string;
  taskType: string;
  url: string;
  scheduleType: string;
  state: string;
  command: string;
  arguments: string;
  workingDirectory: string;
  nextRunTimeUtc: string | null;
  lastRunTimeUtc: string | null;
  lastTaskResult: number | null;
  // Çıktı yakalama eklenmeden önce kaydedilmiş görevlerde false olur.
  capturesOutput: boolean;
  // Eski curl --retry kalıbı: hata alınca adres 3 kez çağrılabilir; düzenleyip kaydetmek yeni biçime çevirir.
  legacyCurlRetry?: boolean;
  // Aşağıdakiler DÜZENLEME içindir: tabloda görünmezler ama okunmazlarsa düzenleme sırasında
  // sessizce varsayılana döner ve kullanıcı farkında olmadan görevi baştan tanımlamış olur.
  interval: number;
  repetitionInterval: string;
  // Tetikleyici panelin tanidigi bicimlerden hicbirine uymadi.
  scheduleUnknown: boolean;
  timeOfDay: string;
  phpVersion: string;
  runAs: string;
  // 0 = sinirsiz.
  timeLimitHours: number;
};

export async function getScheduledTasks() {
  const response = await apiClient.get<ApiEnvelope<ScheduledTask[]>>("/cron");
  return response.data.data;
}

export async function createScheduledTask(payload: {
  name: string;
  taskType: string;
  command: string;
  arguments: string;
  workingDirectory: string;
  url: string;
  phpVersion: string;
  // script tipi: doluysa "site betiği" modu (yol o sitenin kökünde kalmak zorunda), boşsa sunucu betiği.
  siteName?: string;
  // script tipi: "system" (varsayılan) veya "limited" (yönetici olmayan LOCAL SERVICE hesabı).
  runAs?: string;
  scheduleType: string;
  interval: number;
  timeOfDay: string;
  timeLimitHours: number;
  // false: aynı adlı görev varsa sunucu REDDEDER (yeni görev). true: düzenleme, üzerine yazılır.
  replaceExisting?: boolean;
}) {
  const response = await apiClient.post<ApiEnvelope<ScheduledTask>>("/cron", payload);
  return response.data.data;
}

export async function deleteScheduledTask(name: string) {
  await apiClient.delete<ApiEnvelope<object>>(`/cron/${encodeURIComponent(name)}`);
}

// Görevi beklemeden hemen tetikler — yeni kurulan cron'u anında test etmek için.
export async function runScheduledTask(name: string) {
  await apiClient.post<ApiEnvelope<object>>(`/cron/${encodeURIComponent(name)}/run`);
}

export type ScheduledTaskStatus = {
  name: string;
  state: string;
  isRunning: boolean;
  lastTaskResult: number | null;
  lastRunTimeUtc: string | null;
};

// Tek görevin anlık durumu — "Şimdi çalıştır"dan sonra canlı bilgi vermek için kısa aralıklarla
// okunur. Tüm listeyi tazelemek yerine tek görevi sorar: liste turu her görevi gezen bir
// PowerShell çalıştırması demek.
export async function getScheduledTaskStatus(name: string) {
  const response = await apiClient.get<ApiEnvelope<ScheduledTaskStatus>>(
    `/cron/${encodeURIComponent(name)}/status`
  );
  return response.data.data;
}

export type TaskEnvironment = {
  pythonInterpreters: string[];
  pythonOnPath: string;
  canRepairPython: boolean;
};

// Görevlerin çalışacağı ortam: SYSTEM hesabı Python'u görebiliyor mu.
export async function getTaskEnvironment() {
  const response = await apiClient.get<ApiEnvelope<TaskEnvironment>>("/cron/environment");
  return response.data.data;
}

// Bulunan Python'u makine PATH'ine ekler; kaç klasör eklendiğini döndürür (0 = zaten vardı).
export async function addPythonToMachinePath() {
  const response = await apiClient.post<ApiEnvelope<{ added: number }>>("/cron/environment/python-path");
  return response.data.data.added;
}

export type ScheduledTaskOutput = {
  name: string;
  available: boolean;
  truncated: boolean;
  writtenAtUtc: string | null;
  content: string;
};

// Görevin son çalışmasında ürettiği çıktı (stdout + stderr).
export async function getScheduledTaskOutput(name: string) {
  const response = await apiClient.get<ApiEnvelope<ScheduledTaskOutput>>(
    `/cron/${encodeURIComponent(name)}/output`
  );
  return response.data.data;
}

export type StopScheduledTaskResult = {
  // Ağacıyla birlikte GERÇEKTEN sonlandırıldığı ÖLÇÜLEN süreç sayısı. Bu alan eskiden DENEME
  // sayısıydı: taskkill'in çıkış kodu atılıyordu, erişim reddinde süreç yaşamaya devam ediyor
  // ama panel "N süreç ağacı sonlandırıldı" diyordu.
  killedProcesses: number;
  // Öldürme denenen süreç sayısı. killedProcesses'ten büyükse fark hayatta kalanlardır.
  attemptedProcesses: number;
  // Öldürülemeyenler ADIYLA (ad(pid)) — yöneticinin sunucuda arayacağı şey tam olarak budur.
  survivingProcesses: string[];
  // Durdurmadan sonra görev HÂLÂ çalışıyor görünüyorsa panel bunu söylemeli.
  stillRunning: boolean;
  // Denenen her süreç gerçekten öldü mü. false ise "durduruldu" DENMEMELİ.
  allKilled: boolean;
};

// Süren çalışmayı süreç ağacıyla birlikte sonlandırır. Görev silinmez; bir sonraki zamanında
// normal çalışır. Sonuç ölçülmüş olarak döner: "durduruldu" demek için gerçekten durduğunu görmek
// gerekir.
export async function stopScheduledTask(name: string) {
  const response = await apiClient.post<ApiEnvelope<StopScheduledTaskResult>>(
    `/cron/${encodeURIComponent(name)}/stop`
  );
  return response.data.data;
}

// Görevi silmeden aç/kapat.
export async function setScheduledTaskEnabled(name: string, enabled: boolean) {
  await apiClient.post<ApiEnvelope<object>>(`/cron/${encodeURIComponent(name)}/${enabled ? "enable" : "disable"}`);
}
