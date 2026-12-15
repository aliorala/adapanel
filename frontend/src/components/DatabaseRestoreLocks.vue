<template>
  <section v-if="unreadable || locks.length > 0" class="form-surface restore-locks" role="alert">
    <h4>{{ t("panel.database.restoreLocks.title") }}</h4>
    <p class="meta">{{ t("panel.database.restoreLocks.intro") }}</p>
    <p v-if="unreadable" class="notice error">{{ t("panel.database.restoreLocks.unreadable") }}</p>
    <p v-if="error" class="notice error">{{ error }}</p>
    <ul class="lock-list">
      <li v-for="lock in locks" :key="lock.id" class="lock-item">
        <div class="lock-main">
          <strong>{{ lock.engine }} / {{ lock.databaseName || t("panel.database.restoreLocks.wholeEngine") }}</strong>
          <span class="meta">{{ t("panel.database.restoreLocks.started", { time: formatTime(lock.startedAtUtc) }) }}</span>
          <span class="meta">{{ t(`panel.database.restoreLocks.reason.${reasonKey(lock.reason)}`) }}</span>
          <span v-if="lock.detail" class="meta"><code>{{ lock.detail }}</code></span>
          <span v-if="lock.failedAtUtc" class="meta">{{ t("panel.database.restoreLocks.failedAt", { time: formatTime(lock.failedAtUtc) }) }}</span>
        </div>
        <button class="secondary compact" :disabled="busy" @click="release(lock)">
          {{ t("panel.database.restoreLocks.release") }}
        </button>
      </li>
    </ul>
  </section>
</template>

<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref } from "vue";
import { useI18n } from "vue-i18n";
import { getDatabaseRestoreLocks, releaseDatabaseRestoreLock, type DatabaseRestoreLock } from "../api/databases";
import { getSessionEpoch } from "../api/client";
import { extractApiMessage } from "../stores/auth";
import { useConfirm } from "./ConfirmDialog.vue";

const { t } = useI18n();
const { confirm } = useConfirm();
const locks = ref<DatabaseRestoreLock[]>([]);
const unreadable = ref(false);
const error = ref("");
const busy = ref(false);
let disposed = false;
const session = getSessionEpoch();
const isCurrent = () => !disposed && getSessionEpoch() === session;
onBeforeUnmount(() => { disposed = true; });
onMounted(load);

const KNOWN_REASONS = ["running", "sql_failed", "unconfirmed", "cancelled", "post_import_failed"];
function reasonKey(reason: string) {
  return KNOWN_REASONS.includes(reason) ? reason : "legacy";
}

function formatTime(value: string) {
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? value : date.toLocaleString();
}

function message(failure: unknown) {
  const key = extractApiMessage(failure);
  const translated = t(key);
  return translated === key ? key : translated;
}

async function load() {
  if (!isCurrent()) return;
  try {
    const data = await getDatabaseRestoreLocks();
    if (!isCurrent()) return;
    locks.value = data.locks;
    unreadable.value = data.unreadable;
    error.value = "";
  } catch (failure) {
    // Okunamayan kilit listesi "kilit yok" demek değildir.
    if (isCurrent()) error.value = message(failure);
  }
}

async function release(lock: DatabaseRestoreLock) {
  if (busy.value) return;
  const name = lock.databaseName || lock.engine;
  await confirm({
    title: t("panel.database.restoreLocks.confirmTitle", { name }),
    message: t("panel.database.restoreLocks.confirmMessage", { name }),
    impact: [t("panel.database.restoreLocks.confirmImpact")],
    confirmLabel: t("panel.database.restoreLocks.confirmButton"),
    tone: "neutral",
    busyLabel: t("panel.database.restoreLocks.releasing"),
    action: async () => {
      busy.value = true;
      try {
        await releaseDatabaseRestoreLock(lock.id);
        await load();
      } catch (failure) {
        if (isCurrent()) error.value = message(failure);
      } finally {
        busy.value = false;
      }
    }
  });
}
</script>

<style scoped>
.restore-locks { margin-bottom: 14px; border-left: 4px solid var(--warn, #d97706); }
.lock-list { list-style: none; margin: 10px 0 0; padding: 0; display: grid; gap: 10px; }
.lock-item { display: flex; justify-content: space-between; align-items: flex-start; gap: 12px; flex-wrap: wrap; }
.lock-main { display: grid; gap: 2px; min-width: 0; overflow-wrap: anywhere; }
</style>
