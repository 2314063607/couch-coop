import { reactive } from "vue";
import { getMeasuredRttMs, subscribeRealtimeActivity } from "./network";

export const RTT_WINDOW_SIZE = 50;
export const RTT_WINDOW_MAX_AGE_MS = 60_000;
export const RTT_STALE_MS = 20_000;
export const RTT_HIGH_MS = 120;
export const MAX_VALID_RTT_MS = 30_000;

export interface RttSample {
  rttMs: number;
  at: number;
}

export interface RttSummary {
  currentMs: number | null;
  p50: number | null;
  p95: number | null;
  count: number;
  updatedAt: number;
  ageMs: number | null;
  stale: boolean;
}

/** Nearest-rank percentile over an already-sorted ascending array (matches mirrorClient latency buckets). */
export function percentileOfSorted(sorted: number[], p: number): number | null {
  if (sorted.length === 0) return null;
  const index = Math.min(sorted.length - 1, Math.max(0, Math.ceil((p / 100) * sorted.length) - 1));
  return sorted[index];
}

/**
 * Rolling window of network RTT samples on a single monotonic clock (`performance.now()` domain).
 * Values are elapsed durations computed by the caller; raw `t0` tokens are never treated as timestamps here,
 * so negative wake/idle probe tokens or foreign clocks cannot distort the result.
 */
export class RttWindow {
  private samples: RttSample[] = [];
  private lastSampleAt: number | null = null;

  constructor(
    private readonly windowSize = RTT_WINDOW_SIZE,
    private readonly maxAgeMs = RTT_WINDOW_MAX_AGE_MS
  ) {}

  record(rttMs: number, now: number): boolean {
    if (!Number.isFinite(now) || !Number.isFinite(rttMs) || rttMs < 0 || rttMs >= MAX_VALID_RTT_MS) return false;
    this.prune(now);
    this.samples.push({ rttMs, at: now });
    if (this.samples.length > this.windowSize) {
      this.samples.splice(0, this.samples.length - this.windowSize);
    }
    this.lastSampleAt = now;
    return true;
  }

  summary(now: number, staleMs = RTT_STALE_MS): RttSummary {
    this.prune(now);
    const sorted = this.samples.map(s => s.rttMs).sort((a, b) => a - b);
    const last = this.samples.at(-1);
    const ageMs = this.lastSampleAt === null ? null : Math.max(0, now - this.lastSampleAt);
    return {
      currentMs: last ? last.rttMs : null,
      p50: percentileOfSorted(sorted, 50),
      p95: percentileOfSorted(sorted, 95),
      count: sorted.length,
      updatedAt: this.lastSampleAt ?? 0,
      ageMs,
      stale: ageMs === null || ageMs > staleMs
    };
  }

  private prune(now: number): void {
    this.samples = this.samples.filter(s => now - s.at <= this.maxAgeMs);
  }
}

export interface WsRttMonitorDeps {
  readRtt: () => number | null;
  subscribe: (listener: () => void) => () => void;
  now?: () => number;
  windowSize?: number;
  maxAgeMs?: number;
  staleMs?: number;
}

/**
 * Bridges the passive RTT measurement in `./network` (which already matches pong `t0` against the local
 * `performance.now()` send time and skips `mainThread` game probes) into a reactive rolling summary.
 * Subscribes to realtime WS activity rather than polling, and only records when the measured value changes
 * so heavy scene traffic cannot stuff duplicate samples into the window.
 */
export function createWsRttMonitor(deps: WsRttMonitorDeps) {
  const now = deps.now ?? (() => performance.now());
  const staleMs = deps.staleMs ?? RTT_STALE_MS;
  const window = new RttWindow(deps.windowSize, deps.maxAgeMs);
  const state = reactive<RttSummary>(window.summary(now(), staleMs));
  let unsubscribe: (() => void) | undefined;
  let refCount = 0;
  let lastSeen: number | null = null;

  function sync(t: number): void {
    Object.assign(state, window.summary(t, staleMs));
  }

  function onActivity(): void {
    const value = deps.readRtt();
    if (value === null || value === lastSeen) return;
    lastSeen = value;
    const t = now();
    if (window.record(value, t)) sync(t);
  }

  return {
    state,
    onActivity,
    refresh(): void { sync(now()); },
    start(): void {
      refCount += 1;
      if (unsubscribe) return;
      unsubscribe = deps.subscribe(onActivity);
      onActivity();
    },
    stop(): void {
      if (refCount > 0) refCount -= 1;
      if (refCount === 0 && unsubscribe) {
        unsubscribe();
        unsubscribe = undefined;
      }
    }
  };
}

/** Shared page-lifetime monitor fed by existing WS ping/pong traffic (sends no probes of its own). */
export const sharedWsRtt = createWsRttMonitor({
  readRtt: getMeasuredRttMs,
  subscribe: subscribeRealtimeActivity
});

export function isZhLocale(lang = typeof document !== "undefined" ? document.documentElement.lang : ""): boolean {
  return lang.toLowerCase().startsWith("zh");
}

export interface RttDisplay {
  line: string;
  hint: string;
  high: boolean;
  stale: boolean;
}

export function buildRttDisplay(
  summary: Pick<RttSummary, "currentMs" | "p50" | "p95" | "stale">,
  zh = isZhLocale(),
  highMs = RTT_HIGH_MS
): RttDisplay {
  const { currentMs, p50, p95, stale } = summary;
  if (!stale && currentMs !== null && p50 !== null && p95 !== null) {
    const ms = (v: number) => `${Math.round(v)} ms`;
    const high = currentMs > highMs;
    return {
      high,
      stale: false,
      line: zh
        ? `WS RTT 当前 ${ms(currentMs)} · p50 ${ms(p50)} / p95 ${ms(p95)}`
        : `WS RTT ${ms(currentMs)} · p50 ${ms(p50)} / p95 ${ms(p95)}`,
      hint: high
        ? zh
          ? `网络延迟偏高（>${highMs}ms）。RTT 为 WebSocket 探测往返延迟。`
          : `High network latency (>${highMs}ms). RTT is WebSocket probe round-trip latency.`
        : zh
          ? `RTT 为 WebSocket 探测往返延迟（非本机帧率），>${highMs}ms 为偏高。`
          : `RTT is WebSocket probe round-trip latency (not local FPS); >${highMs}ms is high.`
    };
  }
  return {
    high: false,
    stale: true,
    line: zh ? "WS RTT 暂无实时数据" : "WS RTT not available yet",
    hint: zh
      ? `RTT 为 WebSocket 探测往返延迟。开启“延迟浮层”或设置面板可按 250ms 间隔探测（>${highMs}ms 为偏高）。`
      : `RTT is WebSocket probe round-trip latency. Turn on the latency overlay or settings panel for 250ms probes.`
  };
}
