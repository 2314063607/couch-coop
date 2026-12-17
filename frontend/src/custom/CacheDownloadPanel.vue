<script setup lang="ts">
import { ref, onUnmounted } from "vue";
import { cacheStats } from "./assetCache";
import { loadCatalog, precache, type Catalog } from "./precache";
const catalog = ref<Catalog>();
const status = ref("");
const busy = ref(false);
const stored = ref(0);
let stop: AbortController | undefined;
const mb = (bytes: number) => (bytes / 1048576).toFixed(1);
async function inspect(): Promise<void> {
  busy.value = true;
  catalog.value = undefined;
  try { catalog.value = await loadCatalog(); stored.value = (await cacheStats()).bytes; status.value = catalog.value.items.length ? "目录已就绪" : "主机还没有可批量缓存的资源"; }
  catch (error) { status.value = error instanceof Error ? error.message : String(error); }
  finally { busy.value = false; }
}
async function download(): Promise<void> {
  if (!catalog.value) return;
  busy.value = true; stop = new AbortController();
  try {
    // Browsers may decline persistence; ordinary IndexedDB remains usable on plain HTTP.
    if (navigator.storage?.persist) await navigator.storage.persist().catch(() => false);
    await precache(catalog.value, stop.signal, (done, bytes) => { status.value = `已处理 ${done}/${catalog.value!.items.length}，${mb(bytes)} MiB`; });
    status.value = "本次目录缓存完成；新场景生成的资源仍需下载";
  } catch (error) { status.value = stop.signal.aborted ? "已取消，已缓存部分保留" : error instanceof Error ? error.message : String(error); }
  finally { stop = undefined; busy.value = false; stored.value = (await cacheStats().catch(() => ({ bytes: 0 }))).bytes; }
}
onUnmounted(() => stop?.abort());
</script>
<template>
  <div class="cache-download">
    <p>网页资源缓存 {{ mb(stored) }} MiB / 2 GiB。浏览器实际配额可能更小。</p>
    <button :disabled="busy" @click="inspect">查看可下载资源</button>
    <template v-if="catalog">
      <p>主机已有资源 {{ catalog.items.length }} 个，{{ mb(catalog.totalBytes) }} MiB。</p>
      <p>建议在 Wi-Fi 下批量缓存。目录包含主机已缓存的经典资源，含已加载的 Mod；新渲染器未来生成的资源和实时 WS 同步不在此目录内。</p>
      <button :disabled="busy || !catalog.items.length" @click="download">批量下载并缓存</button>
    </template>
    <button v-if="busy && stop" @click="stop?.abort()">取消下载</button>
    <p role="status">{{ status }}</p>
  </div>
</template>
<style scoped>
button { color: inherit; background: #30394a; border: 0; padding: 6px; border-radius: 4px; cursor: pointer; }
button:disabled { opacity: .5; }
.cache-download { border-top: 1px solid #687080; margin-top: 8px; }
</style>
