<template>
  <!-- Günlükte sc-bytes yok: bant genişliği/kota ölçülemiyor. "0 B" göstermek "trafik yok" demek olurdu. -->
  <p v-if="visible" class="notice page-notice error" role="alert" data-testid="traffic-log-notice">
    <span>{{ t("panel.hosting.statsBytesFieldMissing") }}</span>
    <button v-if="isAdmin" class="secondary compact" :disabled="busy" data-testid="traffic-log-repair" @click="repair">
      {{ busy ? t("panel.hosting.statsBytesFieldRepairing") : t("panel.hosting.statsBytesFieldRepair") }}
    </button>
  </p>
</template>

<script setup lang="ts">
import { ref } from "vue";
import { useI18n } from "vue-i18n";
import { repairTrafficLogging } from "../api/sites";
import { extractApiMessage } from "../stores/auth";

const props = defineProps<{ siteName: string; visible: boolean; isAdmin: boolean }>();
const emit = defineEmits<{ (event: "notify", message: string, isError: boolean): void; (event: "repaired"): void }>();

const { t } = useI18n();
const busy = ref(false);

async function repair() {
  busy.value = true;
  try {
    const result = await repairTrafficLogging(props.siteName);
    if (result.changed) {
      // Alan açıldı ama yalnız YENİ günlük satırlarında görünür: geçmiş satırlar sıfır kalır.
      emit("notify", t("panel.hosting.statsBytesFieldRepaired"), false);
      emit("repaired");
    } else {
      emit("notify", t(`panel.hosting.statsBytesFieldUnchanged.${result.stateBefore === "LoggingUnavailable" ? "loggingUnavailable" : "other"}`), true);
    }
  } catch (error) {
    const key = extractApiMessage(error);
    const translated = t(key);
    emit("notify", translated === key ? key : translated, true);
  } finally {
    busy.value = false;
  }
}
</script>
