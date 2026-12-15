<template>
  <section class="panel module-shell firewall-panel">
    <div class="module-head">
      <div>
        <!-- h3 -> h2: sayfa basligi (bkz. ServerHealthView'deki merdiven notu). -->
        <h2>{{ t("panel.firewall.title") }}</h2>
        <p class="meta">{{ t("panel.firewall.subtitle") }}</p>
      </div>
      <!-- "KURAL EKLE" BURADAN INDI (asagida, kendi bolumunun basligina).
           OLCULDU (kurulu panel, 1395x955 pencere): dugmeye basildiginda acilan form belgede
           1420px'te basliyordu, dugme ise 275px'te -- arasinda 1145px, yani gorunur alandan
           190px DAHA fazla. Kullanici "Kural ekle"ye basiyor, ekranda HICBIR SEY degismiyordu;
           acilan form 15 satirlik port tablosunun altinda, katlamanin otesinde kaliyordu.
           Bu, SecurityView'de "Yenile" dugmesi icin verilmis kararin aynisi: bir dugme,
           uzerinde calistigi seyin yaninda durur.
           "Kurallari yenile" ust satirda KALIYOR cunku ikisini de (portlar + kurallar)
           tazeliyor; tek bir bolume ait degil. -->
      <div class="row-actions">
        <button class="secondary compact" :disabled="loading || loadingPorts" @click="refreshAll">{{ t("panel.firewall.refresh") }}</button>
      </div>
    </div>

    <p v-if="notice" :class="['notice', 'page-notice', { error: noticeError }]" :role="noticeError ? 'alert' : 'status'">{{ notice }}</p>

    <div class="ports-block">
      <!-- `.ports-head` SILINDI, `.section-head` KULLANILIYOR: base.css'te tanimli ortak bolum
           basligi bununla BIREBIR ayni dort ozelligi yaziyordu (flex + space-between +
           flex-start + wrap), tek fark araligin 12 yerine 12 olmasiydi -- yani fark yoktu.
           Ayni ekranda hem kopya hem asli bulunmasi, iki basligin zamanla birbirinden
           ayrilmasinin tek sebebi. -->
      <div class="section-head">
        <div>
          <h3>{{ t("panel.firewall.ports.title") }}</h3>
          <p class="meta">{{ t("panel.firewall.ports.hint") }}</p>
        </div>
        <div class="row-actions">
          <!-- "0/0 GEREKLI PORT HAZIR" YAZMIYOR ARTIK.
               CANLI OLCULDU (kurulu panel, sekme acilir acilmaz): ozet satiri kosulsuz
               ciziliyordu ve liste gelene kadar "0/0 gerekli port hazir" yaziyordu; olcum
               bitince "2/6" oluyordu. Iki ayri yalan birden: (a) yuklenirken sayi UYDURULMUS
               oluyordu, (b) istek BASARISIZ olursa dizi bos kaldigi icin cumle sonsuza kadar
               "0/0" -- yani "gerekli port yok, her sey yolunda" gibi okunan bir kapanis
               raporu. Guvenlik ekraninda bu, kapali bir portu "sorun yok" saymak demektir.
               `portsLoaded` kalibi bu depoda kanitli (SiteBackupView.listLoaded,
               SecurityView.firewallLoaded): `loading` hata halinde de false'a doner, o yuzden
               "bir kez BASARIYLA okundu mu" ayri tutulur. -->
          <span v-if="portsLoaded" class="ports-summary">{{ t("panel.firewall.ports.summary", { open: requiredOpenCount, total: requiredTotalCount }) }}</span>
          <button v-if="portsLoaded && missingRequired.length > 0" class="compact" :disabled="busy" @click="openAllMissing">
            {{ t("panel.firewall.ports.openAllMissing") }}
          </button>
        </div>
      </div>

      <!-- Kapsamli `.cloud-note` kutusu SILINDI: kendi 12px yazisi, 3px sol seridi ve 6px
           yaricapiyla panelde baska hicbir yerde bulunmayan besinci uyari kutusu desenidir.
           base.css'in paylasilan `.notice.warn-banner`i AYNI isi yapiyor; gorunur farki
           metnin de kehribara donmesi (eskiden zemin kehribar, yazi duz govde rengiydi). -->
      <p class="notice warn-banner">{{ t("panel.firewall.ports.cloudNote") }}</p>

      <div class="data-table ports-list">
        <div class="data-row table-head port-row">
          <span>{{ t("panel.firewall.ports.service") }}</span>
          <span>{{ t("panel.sites.port") }}</span>
          <span>{{ t("panel.firewall.ports.listening") }}</span>
          <span>{{ t("panel.firewall.ports.firewall") }}</span>
          <span>{{ t("panel.firewall.ports.statusColumn") }}</span>
        </div>
        <div v-for="p in portStatus" :key="`${p.serviceKey}:${p.port}`" class="data-row port-row">
          <div class="svc">
            <strong>{{ serviceName(p.serviceKey) }}</strong>
            <span class="tags">
              <span class="chip">{{ t(`panel.firewall.ports.category.${p.category}`) }}</span>
              <span :class="['chip', p.required ? 'req' : 'opt']">
                {{ p.required ? t("panel.firewall.ports.required") : t("panel.firewall.ports.optional") }}
              </span>
            </span>
          </div>
          <!-- Deger "80/TCP" ya da "50000-50100": SAYI DEGIL, tasiyicisi olan bir kimlik.
               Bu yuzden saga hizalanmiyor (birimden kopardigi icin okunmuyor), ama
               `tabular-nums` kaliyor: basamaklar satirdan satira ayni sutunda dursun. -->
          <span class="mono">{{ portLabel(p) }}</span>
          <span :class="['cell', listenClass(p)]">{{ listenLabel(p) }}</span>
          <span :class="['cell', p.firewallMeasured === false ? 'warn' : isBlocked(p) ? 'bad' : p.firewallAllowed ? 'ok' : 'bad']">
            {{ p.firewallMeasured === false ? t("panel.security.unmeasured") : isBlocked(p) ? t("panel.firewall.ports.blocked") : p.firewallAllowed ? t("panel.firewall.ports.allowed") : t("panel.firewall.ports.missing") }}
          </span>
          <span class="cell action-cell">
            <span :class="['dot', rowStatus(p)]"></span>
            <span class="status-text">{{ t(`panel.firewall.ports.status.${rowStatus(p)}`) }}</span>
            <!-- `.micro` SILINDI. OLCULDU: sinif yalniz `padding: 2px 12px` ve `font-size: 12px`
                 yaziyordu, ama base.css'in `button { min-height: 34px }` kurali dolguyu zaten
                 eziyordu -- yani dugme KUCULMUYOR, sadece yazisi olcek disi bir boya
                 dusuyordu. Panelin gercek kucuk dugmesi `.compact` (30px). Ton da `secondary`
                 oldu: ServerHealth ("Yeniden baslat"), Cluster ("Test/Ac/Duzenle") ve bu satir
                 ayni rutbede satir eylemi; ucu de artik ayni gorunuyor. -->
            <button v-if="p.firewallMeasured !== false && (!p.firewallAllowed || isBlocked(p))" class="secondary compact row-button" :disabled="busy" @click="openPort(p)">
              {{ t("panel.firewall.ports.open") }}
            </button>
          </span>
        </div>
        <!-- "Yukleniyor" ile "kayit yok" AYRI cumleler: eskiden olcum surerken tablo yalnizca
             baslik satirindan ibaret kaliyordu ve bos bir tablo "hic port yok" gibi okunuyordu. -->
        <p v-if="loadingPorts && portStatus.length === 0" class="empty-state" role="status" aria-live="polite">
          {{ t("panel.common.loading") }}
        </p>
        <p v-else-if="!loadingPorts && portStatus.length === 0" class="empty-state">{{ t("panel.firewall.ports.empty") }}</p>
      </div>
    </div>

    <!-- BOLUM BASLIGI EKLENDI. OLCULDU (kurulu panel, `document.querySelectorAll('.panel h2,.panel h3')`):
         bu ekranda YALNIZ IKI baslik vardi -- h2 "Windows Firewall" ve h3 "Servis portlari".
         Ikinci tablo (16 satirlik kural listesi) hicbir basligin altinda degildi: port tablosu
         bitiyor, altinda adsiz ikinci bir tablo basliyordu. Sayfanin alt basligi bu listeyi
         anlatiyordu ama o metin ~1400px yukarida duruyor ve baslikla gezinen bir okuyucu
         (ekran okuyucu dahil) bolume hic ulasamiyordu. Sayfa alt basligi artik SAYFAYI,
         bu baslik da KURAL LISTESINI anlatiyor. -->
    <div class="section-head rules-head">
      <div>
        <h3>{{ t("panel.firewall.rulesTitle") }}</h3>
        <p class="meta">{{ t("panel.firewall.rulesHint") }}</p>
      </div>
      <button class="secondary compact" @click="showRuleForm = !showRuleForm">
        {{ showRuleForm ? t("panel.common.cancel") : t("panel.firewall.newRule") }}
      </button>
    </div>

    <form v-if="showRuleForm" class="form-surface rule-form" @submit.prevent="saveRule('allow')">
      <!-- Etiketler ORTAK `.field-label` sinifina alindi: bu formun uc etiketi ciplak `<span>`
           idi ve panelin geri kalanindaki (SecurityView, MigrationView, FilesView...) alan
           etiketlerinden farkli boy/agirlikta ciziliyordu. Ayni ekranin iki formu -- yukaridaki
           port satirlari ve bu -- ayni dilde konussun. -->
      <label>
        <span class="field-label">{{ t("panel.firewall.ruleName") }}</span>
        <input v-model="form.ruleName" maxlength="128" :placeholder="t('panel.firewall.ruleNameHint')" />
      </label>
      <label>
        <span class="field-label">{{ t("panel.sites.port") }}</span>
        <input v-model.number="form.port" type="number" min="1" max="65535" required />
      </label>
      <label>
        <span class="field-label">{{ t("panel.firewall.protocol") }}</span>
        <select v-model="form.protocol">
          <option value="TCP">TCP</option>
          <option value="UDP">UDP</option>
        </select>
      </label>
      <div class="form-actions">
        <button type="submit" :disabled="busy">{{ t("panel.firewall.allow") }}</button>
        <button type="button" class="danger" :disabled="busy" @click="saveRule('block')">
          {{ t("panel.firewall.block") }}
        </button>
      </div>
    </form>

    <div class="data-table rule-list">
      <div class="data-row table-head rule-row">
        <span>{{ t("panel.firewall.ruleName") }}</span>
        <span>{{ t("panel.firewall.protocol") }}</span>
        <span class="port-number">{{ t("panel.sites.port") }}</span>
        <span>{{ t("panel.firewall.action") }}</span>
        <span>{{ t("panel.sites.state") }}</span>
      </div>
      <div v-for="rule in rules" :key="`${rule.displayName}:${rule.protocol}:${rule.localPort}`" class="data-row rule-row">
        <strong>{{ rule.displayName }}</strong>
        <span>{{ rule.protocol }}</span>
        <!-- Bu sutun SAF SAYI (kural portu): saga hizali + `tabular-nums`. Baslik hucresi de
             ayni hizada (asagidaki `.rule-row > :nth-child(3)`), yoksa baslik sola, deger
             saga kayip sutun ikiye bolunmus gorunuyordu. -->
        <span class="port-number">{{ rule.localPort || "-" }}</span>
        <!-- HAM "Allow" / "Block" EKRANDAN KALKTI.
             CANLI SAYILDI (kurulu panel): 16 kural satirinin 16'sinda Windows'un dondurdugu
             Ingilizce deger Turkce panelde oldugu gibi basiliyordu -- ustelik hemen yukaridaki
             formda AYNI iki eylemin dugmeleri "Izin ver" / "Engelle" yaziyordu. Ayni kavram tek
             ekranda iki dilde goruluyordu. SecurityView bunu bir tur once cozmustu; kural artik
             ikisinin de kullandigi tek kaynakta (utils/firewallAction.ts).
             RENK DE DUZELDI: `.status` varsayilani YESILDI ve yalnizca `.block` kirmizi
             yaziyordu, yani Windows tanimadigimiz bir eylem donduren bir kural verse ekran onu
             "izin verildi" yesiliyle cizerdi. Simdi yesil YALNIZ "allow"a ait. -->
        <span :class="['status', actionKind(rule.action)]">{{ actionLabel(rule.action) }}</span>
        <span>{{ rule.enabled ? t("panel.status.enabled") : t("panel.status.disabled") }}</span>
      </div>
      <p v-if="loading && rules.length === 0" class="empty-state" role="status" aria-live="polite">
        {{ t("panel.common.loading") }}
      </p>
      <p v-else-if="!loading && rules.length === 0" class="empty-state">{{ t("panel.firewall.empty") }}</p>
    </div>

    <FirewallIpBlocks :disabled="busy" />
  </section>
</template>

<script setup lang="ts">
import { computed, onBeforeUnmount, reactive, ref, watch } from "vue";
import { useI18n } from "vue-i18n";
import { allowPort, blockPort, getFirewallRules, getPortStatus, type FirewallRule, type PortStatus } from "../api/firewall";
import { useConfirm } from "../components/ConfirmDialog.vue";
import FirewallIpBlocks from "../components/FirewallIpBlocks.vue";
import { extractApiMessage, useAuthStore } from "../stores/auth";
import { getSessionEpoch } from "../api/client";
// Eylem sözcüğü İKİ ekranda çiziliyor; kural tek kaynakta (bkz. utils/firewallAction.ts).
import { firewallActionLabel, normalizeFirewallAction } from "../utils/firewallAction";

const { t } = useI18n();
const { confirm } = useConfirm();
const auth = useAuthStore();
const rules = ref<FirewallRule[]>([]);
const portStatus = ref<PortStatus[]>([]);
const loading = ref(false);
const loadingPorts = ref(false);
// Port kataloğu BİR KEZ başarıyla okundu mu. `loadingPorts` hata durumunda da false olur ve
// boş dizi "0/0 gerekli port hazır" diye okunuyordu — gerekçe şablonda, özet satırında.
const portsLoaded = ref(false);
const busy = ref(false);
const notice = ref("");
const noticeError = ref(false);
const showRuleForm = ref(false);
const form = reactive({ ruleName: "", port: 80, protocol: "TCP" });

const requiredTotalCount = computed(() => portStatus.value.filter((p) => p.required).length);
const requiredOpenCount = computed(
  () => portStatus.value.filter((p) => p.required && p.listeningMeasured !== false && p.firewallMeasured !== false && p.listening && p.firewallAllowed).length
);
const missingRequired = computed(() => portStatus.value.filter((p) => p.required && p.firewallMeasured !== false && (!p.firewallAllowed || isBlocked(p))));

/**
 * PANELİN KENDİ PORTU — TAHMİN DEĞİL, ÖLÇÜM.
 *
 * `/firewall/ports` kataloğunda "panel" anahtarlı satırın portu sunucuda HttpContext'ten
 * doldurulur (FirewallService.BuildCatalog), yani panelin GERÇEKTEN dinlediği porttur. Ayrı bir
 * ayar okumak (panel-settings.preferredHttpsPort) yanıltıcı olurdu: orası "tercih edilen" portu
 * tutar, yeniden başlatılmamış bir panelde çalışan porttan farklı olabilir.
 *
 * Satır okunamadıysa 0 döner: o durumda panel portunu BİLMEDİĞİMİZİ kabul eder, uydurmayız —
 * sunucudaki koruma (EnsurePortIsNotSelfLocking) son sözü zaten söyler.
 */
const panelPort = computed(() => portStatus.value.find((p) => p.serviceKey === "panel")?.port ?? 0);

// Sunucunun reddettiği portlarla AYNI liste: uzak masaüstü + 80/443 + panelin kendi portu.
const REMOTE_DESKTOP_PORT = 3389;

function protectedPortReasonKey(port: number): string {
  if (panelPort.value > 0 && port === panelPort.value) {
    return "panel.firewall.protectedReason.panel";
  }
  if (port === REMOTE_DESKTOP_PORT) {
    return "panel.firewall.protectedReason.rdp";
  }
  if (port === 80 || port === 443) {
    return "panel.firewall.protectedReason.web";
  }
  return "";
}

let disposed = false, generation = 0, ruleRead = 0, portRead = 0;
function captureContext() {
  const session = auth.session, id = session?.user?.id, role = session?.user?.role, epoch = getSessionEpoch(), captured = generation;
  return { current: () => !disposed && generation === captured && epoch === getSessionEpoch() && auth.session === session &&
    session?.isAuthenticated === true && session.user?.id === id && session.user?.role === role };
}
function beginMutation() {
  generation++; loading.value = false; loadingPorts.value = false;
  return captureContext();
}
onBeforeUnmount(() => { disposed = true; generation++; });
watch(() => [auth.session, auth.session?.isAuthenticated, auth.session?.user?.id, auth.session?.user?.role], () => {
  generation++; rules.value = []; portStatus.value = []; portsLoaded.value = false;
  loading.value = false; loadingPorts.value = false; busy.value = false; notice.value = "";
  void refreshAll();
}, { immediate: true, flush: "sync" });

async function refreshAll() {
  const outcomes = await Promise.all([refresh(), refreshPorts()]);
  return outcomes.every(Boolean);
}

async function refresh() {
  const context = captureContext(), request = ++ruleRead;
  const current = () => context.current() && request === ruleRead;
  if (!current()) return false;
  loading.value = true;
  try {
    const result = await getFirewallRules();
    if (!current()) return false;
    rules.value = result;
    return true;
  } catch (error) {
    if (current()) showNotice(resolveApiMessage(error), true);
    return false;
  } finally {
    if (current()) loading.value = false;
  }
}

async function refreshPorts() {
  const context = captureContext(), request = ++portRead;
  const current = () => context.current() && request === portRead;
  if (!current()) return false;
  loadingPorts.value = true;
  try {
    const result = await getPortStatus();
    if (!current()) return false;
    portStatus.value = result;
    portsLoaded.value = true;
    return true;
  } catch (error) {
    if (current()) { portsLoaded.value = false; showNotice(resolveApiMessage(error), true); }
    return false;
  } finally {
    if (current()) loadingPorts.value = false;
  }
}

/** Kural eyleminin sözcüğü — kural `utils/firewallAction.ts`te, burada yalnız `t` bağlanır. */
function actionLabel(action: string) {
  return firewallActionLabel(t, action);
}

/** Renk sınıfı: yalnız tanınan iki eylem renk alır, tanınmayan NÖTR kalır (gerekçe şablonda). */
function actionKind(action: string) {
  return normalizeFirewallAction(action);
}

function serviceName(key: string) {
  const fullKey = `panel.firewall.ports.services.${key}`;
  const translated = t(fullKey);
  return translated === fullKey ? key : translated;
}

function portLabel(p: PortStatus) {
  return p.rangeEnd > 0 ? `${p.port}-${p.rangeEnd}` : `${p.port}/${p.protocol}`;
}

function listenLabel(p: PortStatus) {
  if (p.listeningMeasured === false) return t("panel.security.unmeasured");
  if (p.rangeEnd > 0) {
    return t("panel.firewall.ports.listen.onDemand");
  }
  if (!p.listening) {
    return t("panel.firewall.ports.listen.no");
  }
  return p.listenScope === "loopback"
    ? t("panel.firewall.ports.listen.loopback")
    : t("panel.firewall.ports.listen.all");
}

function listenClass(p: PortStatus) {
  if (p.listeningMeasured === false) return "warn";
  if (p.rangeEnd > 0) {
    return "muted";
  }
  if (!p.listening) {
    return p.required ? "bad" : "muted";
  }
  return p.listenScope === "loopback" ? "warn" : "ok";
}

// Windows'ta Block, Allow'u ezer: etkin bir Block kuralı varsa port "izinli" DEĞİLDİR (okunamadıysa bilinmez, engel sayılmaz).
function isBlocked(p: PortStatus): boolean {
  return p.firewallBlockMeasured !== false && p.firewallBlocked === true;
}

function rowStatus(p: PortStatus): "ok" | "warn" | "problem" | "unused" {
  if (p.firewallMeasured === false || p.listeningMeasured === false) return "warn";
  if (isBlocked(p)) return "problem";
  // Aralık (FTP pasif): dinleme istek anında olur; durum yalnızca firewall'a bakar.
  if (p.rangeEnd > 0) {
    return p.firewallAllowed ? "ok" : "warn";
  }
  if (p.required) {
    if (!p.listening || !p.firewallAllowed) {
      return "problem";
    }
    return p.listenScope === "loopback" ? "warn" : "ok";
  }
  if (!p.listening) {
    return "unused";
  }
  return p.firewallAllowed ? "ok" : "warn";
}

async function openPort(p: PortStatus) {
  if (busy.value || !captureContext().current()) return;
  const context = beginMutation();
  busy.value = true;
  try {
    const result = await allowPort(p.port, p.protocol || "TCP", `AdaPanel ${serviceName(p.serviceKey)} ${p.port}`);
    if (!context.current()) return;
    if (!result.verified) { showNotice(t("panel.firewall.savedUnverified"), true); return; }
    if (result.stillBlocked === true) { await refreshAll(); if (context.current()) showNotice(t("panel.firewall.ports.stillBlocked"), true); return; }
    if (await refreshAll() && context.current()) showNotice(t("panel.firewall.ports.opened"), false);
  } catch (error) {
    if (context.current()) showNotice(resolveApiMessage(error), true);
  } finally {
    if (context.current()) busy.value = false;
  }
}

async function openAllMissing() {
  if (busy.value || !captureContext().current()) return;
  const ports = missingRequired.value.map(port => ({ ...port }));
  const context = beginMutation();
  busy.value = true;
  try {
    for (const p of ports) {
      if (!context.current()) return;
      const result = await allowPort(p.port, p.protocol || "TCP", `AdaPanel ${serviceName(p.serviceKey)} ${p.port}`);
      if (!context.current()) return;
      if (!result.verified) { showNotice(t("panel.firewall.savedUnverified"), true); return; }
      if (result.stillBlocked === true) { await refreshAll(); if (context.current()) showNotice(t("panel.firewall.ports.stillBlocked"), true); return; }
    }
    if (await refreshAll() && context.current()) showNotice(t("panel.firewall.ports.opened"), false);
  } catch (error) {
    if (context.current()) showNotice(resolveApiMessage(error), true);
  } finally {
    if (context.current()) busy.value = false;
  }
}

/**
 * ENGELLEME ONAYSIZ YAPILMAZ.
 *
 * "Engelle" düğmesi formun hemen yanındaydı ve tek tıkla uygulanıyordu. Windows'ta engelleme
 * kuralı izin kuralını EZER: yanlış porta basmak yönetim panelini ya da uzak masaüstünü kendine
 * kapatmak demektir ve panelden geri alınamaz. Onay metni HANGİ PORT ve HANGİ PROTOKOL için
 * kural kurulacağını açıkça yazar; korumalı bir portta ayrıca uyarır ve port numarasının
 * birebir yazılmasını ister (refleksle onaylanamasın).
 *
 * "İzin ver" onaysız kalır: kapıyı açmak geri alınabilir bir işlemdir.
 */
async function saveRule(action: "allow" | "block") {
  if (busy.value) return;
  const confirmation = captureContext(), submitted = { ...form };
  if (!confirmation.current()) return;
  if (action === "block") {
    const port = submitted.port;
    const protocol = submitted.protocol;
    const reasonKey = protectedPortReasonKey(port);
    const impact = [
      t("panel.firewall.confirmBlockTarget", { port, protocol }),
      t("panel.firewall.confirmBlockRuleName", { name: submitted.ruleName.trim() || t("panel.firewall.ruleNameAuto") })
    ];
    if (reasonKey) {
      impact.push(t(reasonKey, { port }));
      impact.push(t("panel.firewall.confirmBlockServerRefuses"));
    }

    const onay = await confirm({
      title: t("panel.firewall.confirmBlockTitle", { port, protocol }),
      message: t("panel.firewall.confirmBlockMessage", { port, protocol }),
      impact,
      // Korumalı port: sunucu zaten reddeder, ama kullanıcı NE yaptığını bilerek ilerlesin.
      requireText: reasonKey ? String(port) : undefined,
      confirmLabel: t("panel.firewall.block")
    });
    if (!onay || !confirmation.current() || busy.value) {
      return;
    }
  }

  const context = beginMutation();
  busy.value = true;
  try {
    const operation = action === "allow" ? allowPort : blockPort;
    const kural = await operation(submitted.port, submitted.protocol, submitted.ruleName);
    if (!context.current()) return;
    if (form.port === submitted.port && form.protocol === submitted.protocol && form.ruleName === submitted.ruleName) {
      form.ruleName = "";
      showRuleForm.value = false;
    }

    // SABIT YESIL "kaydedildi" KALKTI. Sunucu kurali yazdiktan sonra guvenlik duvarindan GERI
    // OKUYOR; okuyamadiysa `verified` false doner ve o durumda "kaydedildi" demek, olcmedigimiz
    // bir seyi soylemek olurdu. Kural yazilip da ORTADA YOKSA sunucu zaten hata firlatiyor
    // (firewall.rule_not_applied) ve asagidaki catch onu gosteriyor.
    if (!kural.verified) {
      // Bilerek refreshAll'dan ONCE: liste okumasi da ayni sebeple duser ve daha genel
      // "kurallar okunamadi" mesaji, buradaki daha bilgilendirici cumleyi ezerdi.
      showNotice(t("panel.firewall.savedUnverified"), true);
      return;
    }

    if (await refreshAll() && context.current()) showNotice(t("panel.firewall.saved"), false);
  } catch (error) {
    if (context.current()) showNotice(resolveApiMessage(error), true);
  } finally {
    if (context.current()) busy.value = false;
  }
}

function resolveApiMessage(error: unknown) {
  const key = extractApiMessage(error);
  const translated = t(key);
  return translated === key ? key : translated;
}

function showNotice(message: string, isError: boolean) {
  notice.value = message;
  noticeError.value = isError;
}
</script>

<style scoped>
.firewall-panel,
.rule-list {
  display: grid;
  gap: var(--sp-12);
}

/* YIKICI EYLEM AYRI VE SABIT KONUMDA (ProxyView `.action-row .danger` ile ayni recete):
   "Izin ver" solda kendi boyunda, "Engelle" satirin karsi ucunda. `space-between` zaten bunu
   yapiyordu; `margin-left: auto` ile YAZILDI ki tek dugme kaldiginda (ileride) engelleme
   dugmesi sola kaymasin -- konum icerige gore degismesin. */
.form-actions {
  display: flex;
  gap: var(--sp-12);
  align-items: flex-start;
  flex-wrap: wrap;
}

.form-actions .danger {
  margin-left: auto;
}

.module-head button,
.form-actions button {
  width: auto;
}

.rule-form {
  grid-template-columns: minmax(220px, 1fr) 130px 120px auto;
  align-items: end;
}

/* Onay kutusu satirlari DISARIDA: bunlar iki satirlik bir izgara degil, yan yana duran
   kutu+etikettir. Kapsamli `label` kurali element duzeyinde oldugu icin global
   `.check-field` kuralini eziyor, onay kutusu hucreyi kaplayip etiketi alt satira dusuruyordu.
   `:where()` KULLANILIYOR, duz `:not()` DEGIL: `:not(.x)` argumaninin ozgullugunu kurala EKLER
   ((0,1,1) -> (0,2,1)) ve boylece bilesenlerin kendi `.checkbox-field[data-v]` (0,2,0) kurallarini
   ezer -- SiteAliases'in onay kutulari tam olarak boyle bozulmustu. `:where()` her zaman SIFIR
   ozgullukte oldugu icin dislama yapar ama kurali guclendirmez. */
label:not(:where(.check-field, .checkbox-field, .checkbox-row)) {
  display: grid;
  /* 6px -> `--sp-6`: ayni deger, ama olcekten. `.stacked-field` ve `.form-grid label`
     (base.css) de etiket-alan araligini bu adimla veriyor. */
  gap: var(--sp-6);
}

.rule-row {
  grid-template-columns: minmax(220px, 1.5fr) 0.6fr 0.6fr 0.7fr 0.7fr;
}

/* SAF SAYI SUTUNU: saga hizali + esit genislikli basamak. Kuralda "3389" ile "80" alt alta
   geldiginde sola hizali sutunda basamaklar kayiyor ve goz portlari karsilastiramiyordu. */
.port-number {
  text-align: right;
  font-variant-numeric: tabular-nums;
}

/* KURAL EYLEMI: "Allow" mavi degil YESIL.
   OLCULDU: bu ekranda `--accent-1` ayni anda uc ayri sey demekti -- birincil dugme dolgusu,
   "zorunlu" etiketi ve "izin verildi" durumu. Panelin geri kalaninda olumlu durum `--ok-*`
   ile yaziliyor (`.status-pill.ok`, ServerHealth, Cluster). Tek ekranin kendi renk sozlugu
   olmasin diye izin/engel ciftine panelin yesil/kirmizi ciftini veriyoruz.
   VARSAYILAN ARTIK NOTR: once `.status`in KENDISI yesildi ve yalnizca `.block` kirmiziya
   donuyordu -- yani Windows tanimadigimiz bir eylem donderirse ("Allow"/"Block" disinda bir
   deger) o satir "izin verildi" yesiliyle cizilirdi. Renk, sozcugun bilmedigi bir seyi iddia
   ediyordu. Yesil artik YALNIZ `allow`a ait. */
.status {
  color: var(--text-muted);
  font-weight: 700;
}

.status.allow {
  color: var(--ok-text);
}

.status.block {
  color: var(--danger-text);
}

/* Kural bolumunun basligi ile ust bolumun tablosu arasinda nefes: `.ports-block` kendi alt
   cizgisini ve boslugunu tasiyor, kural basligi ise dogrudan `.module-shell` izgarasinda
   duruyor. Ayrica dugmenin basligin ustune degil YANINA gelmesi icin hizalama tepeden. */
.rules-head {
  align-items: flex-start;
}

.ports-block {
  display: grid;
  gap: var(--sp-10);
  padding-bottom: var(--sp-16);
  margin-bottom: var(--sp-4);
  border-bottom: 1px solid var(--panel-border);
}

.ports-summary {
  font-weight: 600;
  font-variant-numeric: tabular-nums;
}

.port-row {
  grid-template-columns: minmax(200px, 1.6fr) 0.8fr 1fr 0.9fr 1.2fr;
  align-items: center;
}

.svc {
  display: grid;
  gap: var(--sp-4);
}

.tags {
  display: flex;
  gap: var(--sp-6);
  flex-wrap: wrap;
}

/* SABIT RENK SILINDI: zemin `rgba(255,255,255,0.06)` idi, yani BEYAZ. Koyu temada ise
   yariyordu ama ACIK temada beyaz zemin uzerine %6 beyaz = pratikte GORUNMEZ bir kutucuk
   (olculdu: 1.02:1 zemin farki). Etiketin kutucuk oldugu bilgisi tek temada kayboluyordu.
   `--ring-track` iki temada da tanimli notr dolgu belirteci: koyu tema acik gri, acik tema
   koyu gri -- yani ton temayla birlikte DONER.
   11px -> `--fs-2xs`: 11px yazi olceginde yok; en yakin adim. */
.chip {
  font-size: var(--fs-2xs);
  padding: var(--sp-2) var(--sp-8);
  border-radius: 999px;
  background: var(--ring-track);
}

.chip.req {
  color: var(--accent-1);
}

.chip.opt {
  color: var(--text-muted);
}

.mono {
  font-variant-numeric: tabular-nums;
}

.cell.ok {
  color: var(--ok-text);
  font-weight: 600;
}

.cell.bad {
  color: var(--danger-text);
  font-weight: 600;
}

.cell.warn {
  color: var(--warn-text);
  font-weight: 600;
}

.cell.muted {
  color: var(--text-muted);
}

.action-cell {
  display: flex;
  align-items: center;
  gap: var(--sp-8);
}

.dot {
  width: 9px;
  height: 9px;
  border-radius: 50%;
  flex: none;
}

/* Nokta rengi durum METNININ yanindadir, tek basina anlam tasimaz (renk tek kanal olmasin):
   her satirda `panel.firewall.ports.status.*` yazisi da basiliyor. */
.dot.ok {
  background: var(--ok-1);
}

.dot.warn {
  background: var(--warn-1);
}

.dot.problem {
  background: var(--danger-1);
}

/* `opacity: 0.55` SILINDI: opaklik noktayi zemine dogru soldurup ayirt edilmesini
   zorlastiriyordu (base.css'te olculmus ders). Kullanilmayan port zaten `--text-muted`
   ile en sonik notr renkte. */
.dot.unused {
  background: var(--text-muted);
}

/* SUTUN COKERTMESI SILINDI (eskiden 900px'te `.rule-row` ve `.port-row` tek sutuna dusuyordu).
   OLCULDU ve kural HICBIR ISE YARAMIYORDU, hatta zarar veriyordu: her iki satir da
   `.data-row` (base.css `min-width: 720px`) ve kapsayicilari `.data-table`
   (`overflow-x: auto`). Yani satir 720px'in altina zaten INMIYOR; tek sutuna dusurmek
   genisligi degistirmiyor, sadece bes hucreyi alt alta diziyor ve baslik satirindaki bes
   etiketle olan HIZAYI yok ediyordu -- "Dinliyor mu / Guvenlik duvari / Durum" degerleri
   hangi sutuna ait oldugu belirsiz bir yigina donusuyordu. Simdi tablo panelin geri
   kalaniyla ayni davraniyor: baslik satiri hep gorunur, dar ekranda yatay kaydirilir.
   Form BILEREK kaliyor: o bir izgara formu, `min-width` kisiti yok, tek sutun dogru. */
@media (max-width: 900px) {
  .rule-form {
    grid-template-columns: 1fr;
  }
}
</style>
