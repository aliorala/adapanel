/**
 * Güncelleme sırasında servisi DURAN bileşenler. TEK KAYNAK: SoftwareView onay penceresini buradan karar verir.
 *
 * ESKİ HAL: görünüm kendi içinde bileşen KİMLİKLERİNİN elle yazılmış bir listesini tutuyordu ve listede "docker" yazıyordu;
 * manifestteki kimlik "docker-engine" (docker yalnız servis adı). İki ad uyuşmadığı için Docker güncellemesi onay
 * penceresini ATLIYOR, kullanıcıya haber verilmeden servis duruyordu.
 */
const RESTARTING_COMPONENT_IDS = new Set([
  "mysql-8", "mariadb-11", "postgresql-16", "stalwart-mail", "redis", "memcached", "docker-engine", "nginx"
]);

/** Kimlik listesinde olan YA DA manifestte bir Windows servisi tanımlı bileşen güncellenirken kısa süre durur. */
export function restartsOnUpdate(component: { id: string; serviceName?: string | null }): boolean {
  return RESTARTING_COMPONENT_IDS.has(component.id.trim().toLowerCase()) || !!component.serviceName?.trim();
}
