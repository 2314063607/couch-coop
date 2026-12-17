<script setup lang="ts">
import { ref, onMounted, onUnmounted } from "vue";
import { traffic, resetTraffic } from "./traffic";
import { mirrorSettings } from "@/mirror/mirrorSettings";
import CacheDownloadPanel from "./CacheDownloadPanel.vue";
const expanded = ref(false);
const mb = (bytes: number) => (bytes / 1048576).toFixed(2);
const rate = ref(0);
const total = () => traffic.http + traffic.received + traffic.sent;
let samples: { time: number; bytes: number }[] = [];
let timer: ReturnType<typeof setInterval> | undefined;
onMounted(() => {
  samples = [{ time: performance.now(), bytes: total() }];
  timer = setInterval(() => {
    const now = { time: performance.now(), bytes: total() };
    if (now.bytes < samples.at(-1)!.bytes) samples = [now];
    samples.push(now);
    while (samples.length > 2 && samples[1].time <= now.time - 3000) samples.shift();
    const first = samples[0];
    rate.value = now.time > first.time ? Math.max(0, now.bytes - first.bytes) * 1000 / (now.time - first.time) : 0;
  }, 1000);
});
onUnmounted(() => clearInterval(timer));
function saveData(refreshRate = 12): void {
  Object.assign(mirrorSettings, { refreshRate, freezeSpines: true, freezeParticles: true,
    freezeDecor: true, streamFreezeSpines: true, streamStillsPreference: true, streamClientDecor: true,
    streamShaderMode: "static", streamParticleMode: "static", streamStaticBg: true });
}
</script>
<template>
  <aside class="traffic-meter">
    <button @click="expanded = !expanded">{{ traffic.compressed ? '应用数据约' : '流量约' }} {{ mb(total()) }} MiB · {{ (rate / 1024).toFixed(1) }} KiB/s</button>
    <div v-if="expanded">
      <p>HTTP {{ mb(traffic.http) }} MiB · WS ↓ {{ mb(traffic.received) }} / ↑ {{ mb(traffic.sent) }} MiB</p>
      <p>本地缓存命中 {{ traffic.hits }} 次，读取 {{ mb(traffic.saved) }} MiB</p>
      <p>统计不含运营商封装、重传及隧道开销。WS 为应用载荷。</p>
      <p v-if="traffic.compressed">已协商 WS 压缩。上述 WS 字节为解压后数据，实际传输量通常更小。</p>
      <button @click="saveData()">应用省流设置</button> <button @click="saveData(4)">更省流（4 FPS）</button>
      <button @click="resetTraffic">重置统计</button>
      <CacheDownloadPanel />
    </div>
  </aside>
</template>
<style scoped>
.traffic-meter { position: fixed; right: 8px; top: 8px; z-index: 10000; max-width: 320px; max-height: calc(100dvh - 16px); overflow-y: auto; padding: 6px; background: #171c25e8; color: white; font: 12px sans-serif; border-radius: 8px; }
button { color: inherit; background: #30394a; border: 0; padding: 6px; border-radius: 4px; cursor: pointer; }
</style>
