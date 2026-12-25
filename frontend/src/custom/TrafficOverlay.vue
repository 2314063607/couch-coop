<script setup lang="ts">
import { ref, computed, onMounted, onUnmounted } from "vue";
import { traffic, resetTraffic } from "./traffic";
import { sharedWsRtt, buildRttDisplay } from "./trafficRtt";
import { mirrorSettings } from "@/mirror/mirrorSettings";
const expanded = ref(false);
const panel = ref<HTMLElement>();
const position = ref<{ x: number; y: number }>();
const dragging = ref(false);
const positionKey = "couchcoop-traffic-position";
let drag: { id: number; x: number; y: number; left: number; top: number } | undefined;
let resizeObserver: ResizeObserver | undefined;
function clampPosition(): void {
  if (!panel.value || !position.value) return;
  const bounds = panel.value.getBoundingClientRect();
  position.value = {
    x: Math.max(8, Math.min(position.value.x, Math.max(8, window.innerWidth - bounds.width - 8))),
    y: Math.max(8, Math.min(position.value.y, Math.max(8, window.innerHeight - bounds.height - 8)))
  };
}
function rememberPosition(): void {
  try { localStorage.setItem(positionKey, JSON.stringify(position.value)); } catch {}
}
function startDrag(event: PointerEvent): void {
  if (event.button !== 0 || drag || !panel.value) return;
  const bounds = panel.value.getBoundingClientRect();
  drag = { id: event.pointerId, x: event.clientX, y: event.clientY, left: bounds.left, top: bounds.top };
  dragging.value = true;
  (event.currentTarget as HTMLElement).setPointerCapture(event.pointerId);
}
function moveDrag(event: PointerEvent): void {
  if (!drag || event.pointerId !== drag.id) return;
  position.value = { x: drag.left + event.clientX - drag.x, y: drag.top + event.clientY - drag.y };
  clampPosition();
}
function stopDrag(event: PointerEvent): void {
  if (!drag || event.pointerId !== drag.id) return;
  drag = undefined; dragging.value = false; rememberPosition();
}
function resetPosition(): void {
  if (!panel.value) return;
  position.value = { x: window.innerWidth - panel.value.getBoundingClientRect().width - 8, y: 8 };
  clampPosition(); rememberPosition();
}
onMounted(() => {
  try {
    const stored = JSON.parse(localStorage.getItem(positionKey) ?? "null");
    if (stored && Number.isFinite(stored.x) && Number.isFinite(stored.y)) position.value = stored;
  } catch {}
  clampPosition();
  window.addEventListener("resize", clampPosition);
  if (typeof ResizeObserver !== "undefined") {
    resizeObserver = new ResizeObserver(clampPosition);
    if (panel.value) resizeObserver.observe(panel.value);
  }
  sharedWsRtt.start();
});
onUnmounted(() => { window.removeEventListener("resize", clampPosition); resizeObserver?.disconnect(); sharedWsRtt.stop(); });
const mb = (bytes: number) => (bytes / 1048576).toFixed(2);
const rate = ref(0);
const rttDisplay = computed(() => {
  // Depend on rate so the existing 1s tick also refreshes staleness and locale text.
  void rate.value;
  return buildRttDisplay(sharedWsRtt.state);
});
function toggleExpanded(): void {
  expanded.value = !expanded.value;
  if (expanded.value) sharedWsRtt.refresh();
}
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
    sharedWsRtt.refresh();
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
  <aside ref="panel" class="traffic-meter" :style="position ? { left: `${position.x}px`, top: `${position.y}px`, right: 'auto' } : undefined"
    @pointerdown.stop @pointermove.stop @pointerup.stop @click.stop @wheel.stop>
    <div class="traffic-title">
      <button class="drag-handle" :class="{ dragging }" aria-label="拖动流量面板" title="按住拖动"
        @pointerdown.stop.prevent="startDrag" @pointermove.stop.prevent="moveDrag"
        @pointerup.stop="stopDrag" @pointercancel.stop="stopDrag" @lostpointercapture="stopDrag">⠿</button>
      <button @click="toggleExpanded">{{ traffic.compressed ? '应用数据约' : '流量约' }} {{ mb(total()) }} MiB · {{ (rate / 1024).toFixed(1) }} KiB/s</button>
    </div>
    <div v-if="expanded">
      <p>HTTP {{ mb(traffic.http) }} MiB · WS ↓ {{ mb(traffic.received) }} / ↑ {{ mb(traffic.sent) }} MiB</p>
      <p class="ws-rtt" :class="{ 'ws-rtt-high': rttDisplay.high }" data-testid="ws-rtt">{{ rttDisplay.line }}</p>
      <p class="ws-rtt-hint" data-testid="ws-rtt-hint">{{ rttDisplay.hint }}</p>
      <p>本地缓存命中 {{ traffic.hits }} 次，读取 {{ mb(traffic.saved) }} MiB</p>
      <p>统计不含运营商封装、重传及隧道开销。WS 为应用载荷。</p>
      <p v-if="traffic.compressed">已协商 WS 压缩。上述 WS 字节为解压后数据，实际传输量通常更小。</p>
      <button @click="saveData()">应用省流设置</button> <button @click="saveData(4)">更省流（4 FPS）</button>
      <button @click="resetTraffic">重置统计</button>
      <button @click="resetPosition">面板归位</button>
    </div>
  </aside>
</template>
<style scoped>
.traffic-meter { position: fixed; right: 8px; top: 8px; z-index: 10000; max-width: min(320px, calc(100vw - 28px)); max-height: calc(100dvh - 28px); overflow-y: auto; padding: 6px; background: #171c25e8; color: white; font: 12px sans-serif; border-radius: 8px; }
.traffic-title { display: flex; align-items: center; gap: 4px; }
.drag-handle { touch-action: none; user-select: none; min-width: 36px; min-height: 36px; cursor: grab; }
.drag-handle.dragging { cursor: grabbing; }
button { color: inherit; background: #30394a; border: 0; padding: 6px; border-radius: 4px; cursor: pointer; }
.ws-rtt { font-weight: 600; color: #8ce99a; margin: 4px 0 2px; }
.ws-rtt.ws-rtt-high { color: #ffa8a8; }
.ws-rtt-hint { font-size: 11px; opacity: 0.85; margin: 0 0 4px; }
</style>
