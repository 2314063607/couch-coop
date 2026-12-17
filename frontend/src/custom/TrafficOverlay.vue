<script setup lang="ts">
import { ref } from "vue";
import { traffic, resetTraffic } from "./traffic";
import { mirrorSettings } from "@/mirror/mirrorSettings";
const expanded = ref(false);
const mb = (bytes: number) => (bytes / 1048576).toFixed(2);
function saveData(): void {
  Object.assign(mirrorSettings, { refreshRate: 12, freezeSpines: true, freezeParticles: true,
    freezeDecor: true, streamStillsPreference: true, streamClientDecor: true,
    streamShaderMode: "static", streamParticleMode: "static", streamStaticBg: true });
}
</script>
<template>
  <aside class="traffic-meter">
    <button @click="expanded = !expanded">流量约 {{ mb(traffic.http + traffic.received + traffic.sent) }} MiB</button>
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
