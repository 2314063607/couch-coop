import { assetKey, readAsset, writeAsset } from "./assetCache";
import { hasPrecacheRequestMarker } from "./precacheRequest";

export type TrafficDelta = { http?: number; received?: number; sent?: number; saved?: number; hits?: number; compressed?: number };
export const NETWORK_MAX_RETRIES = 2;
export const NETWORK_RETRY_BASE_DELAY_MS = 200;
export const NETWORK_RETRY_MAX_DELAY_MS = 800;

const RETRYABLE_STATUSES = new Set([502, 503, 504]);
// Keepalive and telemetry envelopes share the seat socket but carry no scene/stream work. Treating
// them as realtime activity makes the 4 s auto-precache quiet window unreachable (the 5 s RTT ping
// alone resets it forever); only actual sync payloads should yield the idle download slot.
const NON_SYNC_MESSAGE_TYPES = new Set([
  "ping", "pong", "network-report", "client-vitals", "client-diag", "host-access", "session"
]);

const realtimeListeners = new Set<() => void>();
const measuredRttListeners = new Set<() => void>();
const pendingPings = new Map<number, number>();
let lastMeasuredRttMs: number | null = null;

/** Subscribe to realtime (non-precache) traffic: WebSocket inbound frames and non-precache cache misses. */
export function subscribeRealtimeActivity(listener: () => void): () => void {
  realtimeListeners.add(listener);
  return () => { realtimeListeners.delete(listener); };
}

/** Subscribe to changed RTT samples without treating the pong that carried them as realtime work. */
export function subscribeMeasuredRtt(listener: () => void): () => void {
  measuredRttListeners.add(listener);
  return () => { measuredRttListeners.delete(listener); };
}

/** Latest network RTT passively observed from existing ping/pong frames (never sends a probe itself). */
export function getMeasuredRttMs(): number | null {
  return lastMeasuredRttMs;
}

function notifyRealtimeActivity(): void {
  for (const listener of realtimeListeners) {
    try { listener(); } catch { /* A subscriber failure must never disrupt network delivery. */ }
  }
}

function notifyMeasuredRtt(): void {
  for (const listener of measuredRttListeners) {
    try { listener(); } catch { /* A gate subscriber must not disrupt ping/pong handling. */ }
  }
}

function trackSentPing(data: unknown): void {
  if (typeof data !== "string" || data.length > 160 || !data.startsWith('{"type":"ping"')) return;
  try {
    const ping = JSON.parse(data) as { t0?: unknown };
    if (typeof ping.t0 !== "number" || !Number.isFinite(ping.t0)) return;
    if (pendingPings.size >= 32) pendingPings.clear();
    pendingPings.set(ping.t0, performance.now());
  } catch { /* Ignore non-JSON control payloads. */ }
}

function observePongRtt(data: unknown): void {
  if (typeof data !== "string" || data.length > 256 || !data.startsWith('{"type":"pong"')) return;
  try {
    const pong = JSON.parse(data) as { t0?: unknown; mainThread?: unknown };
    if (typeof pong.t0 !== "number") return;
    const sentAt = pendingPings.get(pong.t0);
    if (sentAt === undefined) return;
    pendingPings.delete(pong.t0);
    if (pong.mainThread !== true) {
      const rtt = performance.now() - sentAt;
      if (rtt >= 0 && rtt < 30_000 && rtt !== lastMeasuredRttMs) {
        lastMeasuredRttMs = rtt;
        notifyMeasuredRtt();
      }
    }
  } catch { /* Ignore non-JSON control payloads. */ }
}

/** True for scene/stream work on a realtime socket; false for keepalive and telemetry envelopes. */
export function isRealtimeSyncMessage(data: unknown): boolean {
  if (typeof data !== "string") return true;
  const text = data.trim();
  if (!text) return false;
  if (text.length <= 512 && text.startsWith("{")) {
    try {
      const type = (JSON.parse(text) as { type?: unknown }).type;
      if (typeof type === "string" && NON_SYNC_MESSAGE_TYPES.has(type)) return false;
    } catch { /* Not an envelope; a malformed payload still counts as realtime work. */ }
  }
  return true;
}

export function installNetwork(report: (delta: TrafficDelta) => void): void {
  const originalFetch = globalThis.fetch.bind(globalThis);
  type SharedRequest = { controller: AbortController; waiters: number; promise: Promise<Response> };
  const inFlight = new Map<string, SharedRequest>();

  function abortReason(signal: AbortSignal): unknown {
    return signal.reason ?? new DOMException("The operation was aborted.", "AbortError");
  }

  function isAbortError(error: unknown): boolean {
    return typeof error === "object" && error !== null && "name" in error
      && (error as { name?: unknown }).name === "AbortError";
  }

  function retryDelayMs(retry: number): number {
    const ceiling = Math.min(NETWORK_RETRY_MAX_DELAY_MS, NETWORK_RETRY_BASE_DELAY_MS * 2 ** retry);
    return Math.round(ceiling * (0.5 + Math.random() * 0.5));
  }

  function waitForRetry(retry: number, signal: AbortSignal): Promise<void> {
    if (signal.aborted) return Promise.reject(abortReason(signal));
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        signal.removeEventListener("abort", onAbort);
        resolve();
      }, retryDelayMs(retry));
      const onAbort = () => {
        clearTimeout(timer);
        signal.removeEventListener("abort", onAbort);
        reject(abortReason(signal));
      };
      signal.addEventListener("abort", onAbort, { once: true });
    });
  }

  async function fetchShared(request: Request, controller: AbortController): Promise<Response> {
    for (let retry = 0; ; retry++) {
      if (controller.signal.aborted) throw abortReason(controller.signal);
      let response: Response;
      try {
        response = await originalFetch(new Request(request, { signal: controller.signal }));
      } catch (error) {
        if (controller.signal.aborted) throw abortReason(controller.signal);
        if (isAbortError(error) || retry >= NETWORK_MAX_RETRIES) throw error;
        await waitForRetry(retry, controller.signal);
        continue;
      }
      if (!RETRYABLE_STATUSES.has(response.status) || retry >= NETWORK_MAX_RETRIES) return response;
      try {
        void response.body?.cancel().catch(() => {});
      } catch {
        // The response is being discarded; releasing its body is best-effort.
      }
      await waitForRetry(retry, controller.signal);
    }
  }

  function waitForShared(key: string, shared: SharedRequest, signal: AbortSignal): Promise<Response> {
    if (signal.aborted) return Promise.reject(abortReason(signal));
    shared.waiters += 1;
    return new Promise((resolve, reject) => {
      let active = true;
      const release = () => {
        if (!active) return false;
        active = false;
        signal.removeEventListener("abort", onAbort);
        shared.waiters -= 1;
        return true;
      };
      const onAbort = () => {
        if (!release()) return;
        if (shared.waiters === 0) {
          if (inFlight.get(key) === shared) inFlight.delete(key);
          shared.controller.abort(abortReason(signal));
        }
        reject(abortReason(signal));
      };
      signal.addEventListener("abort", onAbort, { once: true });
      shared.promise.then(response => {
        if (!release()) return;
        try {
          resolve(response.clone());
        } catch (error) {
          reject(error);
        }
      }, error => {
        if (!release()) return;
        reject(error);
      });
    });
  }

  globalThis.fetch = async (input, init) => {
    const request = new Request(input, init);
    const url = new URL(request.url);
    const key = request.method === "GET" && !request.headers.has("Range") ? assetKey(url) : null;
    if (key) {
      request.signal.throwIfAborted();
      const cached = await readAsset(key) ?? (url.pathname.startsWith("/res/") ? await readAsset(url.pathname + url.search) : undefined);
      request.signal.throwIfAborted();
      if (cached) {
        report({ saved: cached.bytes.byteLength, hits: 1 });
        return new Response(cached.bytes, {
          status: 200,
          headers: { "Content-Type": cached.type, "Content-Length": String(cached.bytes.byteLength) }
        });
      }
    }
    if (!key) return originalFetch(request);

    let shared = inFlight.get(key);
    if (!shared) {
      // Catalog downloads belong to precache: they are not realtime demand, and precache writes only after
      // validating length/hash. Marked requests cover /models and other catalog URLs outside /custom/cache/.
      const precacheOwned = url.pathname.startsWith("/custom/cache/") || hasPrecacheRequestMarker(request);
      if (!precacheOwned) notifyRealtimeActivity();
      const controller = new AbortController();
      const entry: SharedRequest = { controller, waiters: 0, promise: Promise.resolve(new Response()) };
      entry.promise = Promise.resolve().then(() => fetchShared(request, controller)).then(response => {
        const cacheControl = response.headers.get("Cache-Control") ?? "";
        const degraded = response.headers.get("X-Spine-Degraded");
        // Honor no-store and never persist a degraded single-frame stand-in as a real asset.
        if (!precacheOwned && response.status === 200 && !cacheControl.toLowerCase().includes("no-store") &&
          !(degraded !== null && degraded !== "" && degraded !== "0")) {
          const copy = response.clone();
          void copy.arrayBuffer().then(bytes => writeAsset(key, {
            bytes, type: response.headers.get("Content-Type") ?? "application/octet-stream", used: Date.now()
          })).catch(() => {});
        }
        return response;
      }).finally(() => {
        if (inFlight.get(key) === entry) inFlight.delete(key);
      });
      inFlight.set(key, entry);
      shared = entry;
    }
    return waitForShared(key, shared, request.signal);
  };
  const NativeSocket = globalThis.WebSocket;
  // Workers can install the fetch/IndexedDB cache wrapper without a WebSocket implementation.
  if (typeof NativeSocket === "function") {
    globalThis.WebSocket = class extends NativeSocket {
      constructor(url: string | URL, protocols?: string | string[]) {
        super(url, protocols);
        this.addEventListener("message", event => {
          report({ received: size(event.data) });
          observePongRtt(event.data);
          if (isRealtimeSyncMessage(event.data)) notifyRealtimeActivity();
        });
        this.addEventListener("open", () => { if (this.extensions.includes("permessage-deflate")) report({ compressed: 1 }); });
      }
      override send(data: string | Blob | BufferSource): void {
        super.send(data);
        report({ sent: size(data) });
        trackSentPing(data);
      }
    };
  }
  if (typeof PerformanceObserver !== "undefined") {
    new PerformanceObserver(list => {
      for (const entry of list.getEntries() as PerformanceResourceTiming[]) {
        if (!/^https?:/.test(entry.name)) continue;
        report({ http: entry.transferSize });
      }
    }).observe({ type: "resource", buffered: true });
  }
}
function size(data: unknown): number {
  if (typeof data === "string") return new TextEncoder().encode(data).byteLength;
  if (data instanceof Blob) return data.size;
  if (data instanceof ArrayBuffer || ArrayBuffer.isView(data)) return data.byteLength;
  return 0;
}
