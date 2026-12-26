<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref } from "vue";
import { cacheLimitLabel, cachePersistenceState, cacheStats, clearAssetCache, refreshCacheLimit, requestCachePersistence, subscribeCacheLimit, subscribeCacheStats, type CachePersistenceState } from "./assetCache";
import { beginManualPrecache, endManualPrecache, loadCatalog, precache, type CacheRenderer } from "./precache";
const status = ref("");
const busy = ref(false);
const stored = ref<number>();
const limitLabel = ref(cacheLimitLabel);
const persistence = ref<CachePersistenceState | "checking">("checking");
const confirmingClear = ref(false);
const clearing = ref(false);
let stop: AbortController | undefined;
let stopStats: (() => void) | undefined;
const mb = (bytes: number) => (bytes / 1048576).toFixed(1);
const persistenceMessage = computed(() => persistence.value === "persistent"
  ? "网页资源缓存已启用持久存储保护。"
  : persistence.value === "best-effort"
    ? "浏览器尚未授予持久存储保护；预下载时会再次申请，磁盘不足或清理站点数据时仍可能清除。"
    : persistence.value === "unavailable"
      ? "当前页面无法使用持久存储接口；资源保存在本机 IndexedDB，清理站点数据或磁盘不足时可能被移除。"
      : "");
async function download(renderer: CacheRenderer): Promise<void> {
  busy.value = true; stop = new AbortController();
  beginManualPrecache();
  const label = renderer === "stream" ? "新渲染器" : "经典渲染器";
  // Start the persistence request directly from the click, before a catalog round trip can consume user activation.
  const requestingPersistence = Promise.all([requestCachePersistence(), refreshCacheLimit()]).then(([granted]) => granted);
  status.value = `正在读取${label}资源目录…`;
  try {
    const [catalog, granted] = await Promise.all([loadCatalog(stop.signal, renderer), requestingPersistence]);
    persistence.value = granted;
    if (!catalog.items.length) { status.value = `主机还没有可预下载的${label}资源`; return; }
    let plan = { items: catalog.items.length, bytes: catalog.totalBytes,
      totalItems: catalog.items.length, totalBytes: catalog.totalBytes, partial: false };
    const result = await precache(catalog, stop.signal, (done, bytes) => {
      status.value = `${label}：已缓存 ${done}/${plan.items}（${mb(bytes)} / ${mb(plan.bytes)} MiB）`;
    }, { onPlan: value => { plan = value; } });
    if (result) plan = result;
    status.value = plan.partial
      ? `${label}：目录共 ${mb(plan.totalBytes)} MiB，超过 ${limitLabel.value} 缓存上限；已保留前 ${plan.items}/${plan.totalItems} 项（${mb(plan.bytes)} MiB）`
      : `${label}本次目录缓存完成；未来生成的资源仍需首次下载`;
  } catch (error) {
    status.value = stop.signal.aborted ? "已取消，已缓存部分保留，可再次点击继续"
      : error instanceof DOMException && error.name === "QuotaExceededError" ? "浏览器存储空间不足，缓存未完成；请腾出空间后重试"
        : error instanceof Error ? error.message : String(error);
  }
  finally {
    endManualPrecache();
    stop = undefined; busy.value = false;
    stored.value = (await cacheStats().catch(() => ({ bytes: 0 }))).bytes;
  }
}
async function clearCache(): Promise<void> {
  if (clearing.value || busy.value) return;
  clearing.value = true;
  status.value = "正在清空网页资源缓存…";
  try {
    await clearAssetCache();
    stored.value = 0;
    confirmingClear.value = false;
    status.value = "网页资源缓存已清空；下次进入需要重新下载资源。";
  } catch (error) {
    status.value = error instanceof Error ? error.message : String(error);
  } finally { clearing.value = false; }
}
onMounted(() => {
  stopStats = subscribeCacheStats(stats => { stored.value = stats.bytes; });
  const stopLimit = subscribeCacheLimit(() => { limitLabel.value = cacheLimitLabel; });
  const stopExisting = stopStats;
  stopStats = () => { stopExisting?.(); stopLimit(); };
  void cacheStats().then(value => { stored.value = value.bytes; }).catch(() => { stored.value = 0; });
  void cachePersistenceState().then(value => { if (persistence.value === "checking") persistence.value = value; });
  void refreshCacheLimit();
});
onUnmounted(() => { stopStats?.(); stop?.abort(); });
</script>
<template>
  <div class="cache-download" data-testid="join-cache-download">
    <p>建议在 Wi-Fi 下预下载，按要使用的渲染器选择，也可分别下载两种。</p>
    <div class="cache-actions">
      <button type="button" :disabled="busy" @click="download('classic')">预下载经典渲染器资源</button>
      <button type="button" :disabled="busy" @click="download('stream')">预下载新渲染器资源</button>
      <button v-if="busy" type="button" @click="stop?.abort()">取消下载</button>
      <button v-if="!confirmingClear" type="button" class="danger" data-testid="clear-cache"
        :disabled="busy || clearing || stored === 0" @click="confirmingClear = true">清空网页资源缓存</button>
    </div>
    <div v-if="confirmingClear" class="clear-confirm" role="alertdialog" aria-label="确认清空网页资源缓存">
      <p>确认清空本页面保存的全部资源缓存吗？预下载资源和游戏过程中自动缓存的资源都会被删除，之后需要重新下载；主机缓存、Mod 和存档不受影响。</p>
      <div class="cache-actions">
        <button type="button" class="danger" data-testid="confirm-clear" :disabled="clearing" @click="clearCache">
          {{ clearing ? "正在清空…" : "确认清空" }}
        </button>
        <button type="button" data-testid="cancel-clear" :disabled="clearing" @click="confirmingClear = false">取消</button>
      </div>
    </div>
    <p>仅下载主机已有资源（含已准备的 Mod 资源）。新渲染器包含主机纹理缓存及已转发资源；未来场景资源和实时同步仍会产生流量。</p>
    <p v-if="stored !== undefined">网页缓存 {{ mb(stored) }} MiB / {{ limitLabel }}（随浏览器可用配额动态调整）。</p>
    <p v-if="persistenceMessage" data-testid="cache-persistence">{{ persistenceMessage }}</p>
    <p role="status">{{ status }}</p>
  </div>
</template>
<style scoped>
button { color: inherit; background: #30394a; border: 0; padding: 8px; border-radius: 4px; cursor: pointer; }
button:disabled { opacity: .5; }
button.danger { background: #6b343b; }
.cache-actions { display: flex; flex-wrap: wrap; gap: 8px; }
.clear-confirm { margin-top: 10px; padding: 10px; border: 1px solid #8e5158; border-radius: 6px; background: #342a30; }
.clear-confirm p { margin-top: 0; }
.cache-download { border-top: 1px solid #687080; margin-top: 12px; font-size: .85em; }
</style>
