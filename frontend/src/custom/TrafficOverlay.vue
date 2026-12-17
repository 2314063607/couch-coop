<script setup lang="ts">
import { ref, onMounted, onUnmounted } from "vue";
import { traffic, resetTraffic } from "./traffic";
import { mirrorSettings } from "@/mirror/mirrorSettings";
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
function saveData(): void {
  Object.assign(mirrorSettings, { refreshRate: 12, freezeSpines: true, freezeParticles: true,
    freezeDecor: true, streamFreezeSpines: true, streamStillsPreference: true, streamClientDecor: true,
    streamShaderMode: "static", streamParticleMode: "static", streamStaticBg: true });
}
</script>
<template>
  <aside class="traffic-meter">
    <button @click="expanded = !expanded">流量约 {{ mb(total()) }} MiB · {{ (rate / 1024).toFixed(1) }} KiB/s</button>
    <div v-if="expanded">
      <p>HTTP {{ mb(traffic.http) }} MiB · WS ↓ {{ mb(traffic.received) }} / ↑ {{ mb(traffic.sent) }} MiB</p>
      <p>本地缓存命中 {{ traffic.hits }} 次，读取 {{ mb(traffic.saved) }} MiB</p>
      <p>统计不含运营商封装、重传及隧道开销。WS 为应用载荷。</p>
      <button @click="saveData">应用省流设置</button> <button @click="resetTraffic">重置统计</button>
    </div>
  </aside>
</template>
<style scoped>
.traffic-meter { position: fixed; right: 8px; top: 8px; z-index: 10000; max-width: 320px; padding: 6px; background: #171c25e8; color: white; font: 12px sans-serif; border-radius: 8px; }
button { color: inherit; background: #30394a; border: 0; padding: 6px; border-radius: 4px; cursor: pointer; }
</style>
