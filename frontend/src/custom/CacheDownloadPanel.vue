<script setup lang="ts">
import { ref, onUnmounted } from "vue";
import { cacheStats } from "./assetCache";
import { loadCatalog, precache, type CacheRenderer } from "./precache";
const status = ref("");
const busy = ref(false);
const stored = ref<number>();
let stop: AbortController | undefined;
const mb = (bytes: number) => (bytes / 1048576).toFixed(1);
async function download(renderer: CacheRenderer): Promise<void> {
  busy.value = true; stop = new AbortController();
  const label = renderer === "stream" ? "新渲染器" : "经典渲染器";
  status.value = `正在读取${label}资源目录…`;
  try {
    const catalog = await loadCatalog(stop.signal, renderer);
    if (!catalog.items.length) { status.value = `主机还没有可预下载的${label}资源`; return; }
    if (navigator.storage?.persist) await navigator.storage.persist().catch(() => false);
    await precache(catalog, stop.signal, (done, bytes) => { status.value = `${label}：已缓存 ${done}/${catalog.items.length}，${mb(bytes)} MiB`; });
    status.value = `${label}本次目录缓存完成；未来生成的资源仍需首次下载`;
  } catch (error) { status.value = stop.signal.aborted ? "已取消，已缓存部分保留，可再次点击继续" : error instanceof Error ? error.message : String(error); }
  finally { stop = undefined; busy.value = false; stored.value = (await cacheStats().catch(() => ({ bytes: 0 }))).bytes; }
}
onUnmounted(() => stop?.abort());
</script>
<template>
  <div class="cache-download" data-testid="join-cache-download">
    <p>建议在 Wi-Fi 下预下载，按要使用的渲染器选择，也可分别下载两种。</p>
    <div class="cache-actions">
      <button type="button" :disabled="busy" @click="download('classic')">预下载经典渲染器资源</button>
      <button type="button" :disabled="busy" @click="download('stream')">预下载新渲染器资源</button>
      <button v-if="busy" type="button" @click="stop?.abort()">取消下载</button>
    </div>
    <p>仅下载主机已有资源（含已准备的 Mod 资源）。新渲染器包含主机纹理缓存及已转发资源；未来场景资源和实时同步仍会产生流量。</p>
    <p v-if="stored !== undefined">网页缓存 {{ mb(stored) }} MiB / 2 GiB；浏览器实际配额可能更小。</p>
    <p role="status">{{ status }}</p>
  </div>
</template>
<style scoped>
button { color: inherit; background: #30394a; border: 0; padding: 8px; border-radius: 4px; cursor: pointer; }
button:disabled { opacity: .5; }
.cache-actions { display: flex; flex-wrap: wrap; gap: 8px; }
.cache-download { border-top: 1px solid #687080; margin-top: 12px; font-size: .85em; }
</style>
