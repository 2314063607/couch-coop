import { assetKey, cacheLimitLabel, cacheStats, ensureAsset, getCacheLimit, refreshCacheLimit, writeAsset } from "./assetCache";
import { PRECACHE_REQUEST_HEADER, PRECACHE_REQUEST_VALUE } from "./precacheRequest";
import { sha256Hex } from "../../../../godot-scenewire/render-stream/scripts/lib/sha256";

export type CatalogItem = { url: string; key: string; bytes: number };
export type Catalog = { scope: string; items: CatalogItem[]; totalBytes: number };
export type CacheRenderer = "classic" | "stream";
export type PrecachePlan = { items: number; bytes: number; totalItems: number; totalBytes: number; partial: boolean };
export type PrecacheOptions = {
  onPlan?: (plan: PrecachePlan) => void;
  pin?: boolean;
  limit?: number;
  /** Automatic drains may skip a corrupt/stale item and continue the rest of the batch. */
  isolateInvalid?: boolean;
};
export const PRECACHE_CONCURRENCY = 2;
export const PRECACHE_MAX_RETRIES = 2;
export const PRECACHE_IDLE_TIMEOUT_MS = 30_000;
export const PRECACHE_REQUEST_TIMEOUT_MS = 120_000;
export const PRECACHE_RETRY_BASE_DELAY_MS = 500;
export const PRECACHE_RETRY_MAX_DELAY_MS = 4000;

let manualRuns = 0;
const manualListeners = new Set<() => void>();
export function subscribeManualPrecache(listener: () => void): () => void {
  manualListeners.add(listener);
  return () => { manualListeners.delete(listener); };
}
function notifyManualPrecache(): void {
  for (const listener of manualListeners) {
    try { listener(); } catch { /* A gate subscriber must not break a download. */ }
  }
}
export function beginManualPrecache(): void {
  const before = manualRuns;
  manualRuns++;
  if (before === 0) notifyManualPrecache();
}
export function endManualPrecache(): void {
  const before = manualRuns;
  manualRuns = Math.max(0, manualRuns - 1);
  if (before > 0 && manualRuns === 0) notifyManualPrecache();
}
export function isManualPrecacheRunning(): boolean { return manualRuns > 0; }

class NonRetryableDownloadError extends Error {
  constructor(message: string, readonly status?: number) { super(message); }
}

class InvalidResourceError extends Error {}

function abortReason(signal: AbortSignal): unknown {
  return signal.reason ?? new DOMException("The operation was aborted.", "AbortError");
}

function retryDelayMs(retry: number): number {
  const ceiling = Math.min(PRECACHE_RETRY_MAX_DELAY_MS, PRECACHE_RETRY_BASE_DELAY_MS * 2 ** retry);
  return Math.round(ceiling * (0.5 + Math.random() * 0.5));
}

function waitForRetry(delayMs: number, signal: AbortSignal): Promise<void> {
  if (signal.aborted) return Promise.reject(abortReason(signal));
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => {
      signal.removeEventListener("abort", onAbort);
      resolve();
    }, delayMs);
    const onAbort = () => {
      clearTimeout(timer);
      signal.removeEventListener("abort", onAbort);
      reject(abortReason(signal));
    };
    signal.addEventListener("abort", onAbort, { once: true });
  });
}

function timeoutError(): DOMException {
  return new DOMException("Resource download timed out.", "TimeoutError");
}

function raceWithAbort<T>(operation: Promise<T>, signal: AbortSignal): Promise<T> {
  if (signal.aborted) return Promise.reject(abortReason(signal));
  return new Promise((resolve, reject) => {
    const onAbort = () => reject(abortReason(signal));
    signal.addEventListener("abort", onAbort, { once: true });
    operation.then(value => {
      signal.removeEventListener("abort", onAbort);
      resolve(value);
    }, error => {
      signal.removeEventListener("abort", onAbort);
      reject(error);
    });
  });
}

async function readResponseBody(response: Response, signal: AbortSignal,
  armTimeout: (delayMs: number) => void): Promise<ArrayBuffer> {
  const body = response.body;
  const reader = body && typeof body.getReader === "function" ? body.getReader() : null;
  if (!reader) {
    armTimeout(PRECACHE_REQUEST_TIMEOUT_MS);
    return raceWithAbort(response.arrayBuffer(), signal);
  }
  const chunks: Uint8Array[] = [];
  let byteLength = 0;
  try {
    while (true) {
      const { done, value } = await raceWithAbort(reader.read(), signal);
      if (done) break;
      if (!value?.byteLength) continue;
      chunks.push(value);
      byteLength += value.byteLength;
      armTimeout(PRECACHE_IDLE_TIMEOUT_MS);
    }
  } catch (error) {
    void reader.cancel(error).catch(() => {});
    throw error;
  }
  const bodyBytes = new Uint8Array(byteLength);
  let offset = 0;
  for (const chunk of chunks) {
    bodyBytes.set(chunk, offset);
    offset += chunk.byteLength;
  }
  return bodyBytes.buffer;
}

async function downloadAttempt(url: string, signal: AbortSignal): Promise<{ body: ArrayBuffer; type: string }> {
  if (signal.aborted) throw abortReason(signal);
  const controller = new AbortController();
  let timedOut = false;
  const onAbort = () => controller.abort(abortReason(signal));
  signal.addEventListener("abort", onAbort, { once: true });
  let timer: ReturnType<typeof setTimeout> | null = null;
  const armTimeout = (delayMs: number) => {
    if (timer !== null) clearTimeout(timer);
    timer = setTimeout(() => {
      timedOut = true;
      controller.abort(timeoutError());
    }, delayMs);
  };
  armTimeout(PRECACHE_IDLE_TIMEOUT_MS);
  try {
    const response = await raceWithAbort(fetch(url, {
      signal: controller.signal,
      headers: { [PRECACHE_REQUEST_HEADER]: PRECACHE_REQUEST_VALUE }
    }), controller.signal);
    if (!response.ok) {
      throw new NonRetryableDownloadError(`资源下载失败（${response.status}），可再次点击继续`, response.status);
    }
    const body = await readResponseBody(response, controller.signal, armTimeout);
    return { body, type: response.headers.get("Content-Type") ?? "application/octet-stream" };
  } catch (error) {
    if (signal.aborted) throw abortReason(signal);
    if (timedOut) throw timeoutError();
    throw error;
  } finally {
    if (timer !== null) clearTimeout(timer);
    signal.removeEventListener("abort", onAbort);
  }
}

async function downloadWithRetries(url: string, signal: AbortSignal): Promise<{ body: ArrayBuffer; type: string }> {
  for (let retry = 0; ; retry++) {
    if (signal.aborted) throw abortReason(signal);
    try {
      return await downloadAttempt(url, signal);
    } catch (error) {
      if (signal.aborted) throw abortReason(signal);
      if (error instanceof NonRetryableDownloadError || retry >= PRECACHE_MAX_RETRIES) throw error;
      await waitForRetry(retryDelayMs(retry), signal);
    }
  }
}

export async function loadCatalog(signal?: AbortSignal, renderer: CacheRenderer = "classic"): Promise<Catalog> {
  const response = await fetch(`/custom/cache/catalog${renderer === "stream" ? "?renderer=stream" : ""}`, { cache: "no-store", signal });
  if (!response.ok) throw new Error("主机尚未启用资源目录，请安装新版主机 Mod 后重启游戏");
  const value = await response.json() as Catalog;
  if (value.scope !== (renderer === "stream" ? "host-cached-stream-resources" : "host-cached-resources") || !Array.isArray(value.items)) throw new Error("主机资源目录不可用");
  const seen = new Set<string>();
  const items = value.items.filter(item => {
    const url = new URL(item.url, location.href);
    const allowedCore = url.pathname.startsWith("/app/render-stream/") && url.searchParams.has("build");
    const allowedPath = allowedCore || (renderer === "stream"
      ? url.pathname.startsWith("/custom/cache/stream/")
      : url.pathname.startsWith("/custom/cache/res/") || (url.pathname.startsWith("/models/") && url.searchParams.has("b"))
        || (url.pathname.startsWith("/spines/") && url.searchParams.get("still") === "1" && url.searchParams.has("b")));
    if (url.origin !== location.origin || !allowedPath
      || assetKey(url) !== item.key || !Number.isSafeInteger(item.bytes) || item.bytes < 0) throw new Error("主机资源目录无效");
    if (seen.has(item.key)) return false;
    seen.add(item.key); return true;
  });
  return { ...value, items, totalBytes: items.reduce((sum, item) => sum + item.bytes, 0) };
}
export function selectCatalogItems(items: CatalogItem[], limit = getCacheLimit()): CatalogItem[] {
  const selected: CatalogItem[] = [];
  let bytes = 0;
  for (const item of items) {
    // Skip an oversized item but keep packing later items that still fit; a prefix break would discard them all.
    if (bytes + item.bytes > limit) continue;
    selected.push(item);
    bytes += item.bytes;
  }
  return selected;
}

export async function precache(catalog: Catalog, signal: AbortSignal,
  progress: (done: number, bytes: number) => void, options: PrecacheOptions = {}): Promise<PrecachePlan> {
  const limit = options.limit ?? await refreshCacheLimit();
  const pin = options.pin ?? true;
  const selected = selectCatalogItems(catalog.items, limit);
  if (selected.length === 0 && catalog.items.length > 0)
    throw new Error(`这份资源目录超过 ${limit === getCacheLimit() ? cacheLimitLabel : `${limit} 字节`} 缓存上限，无法保留任何资源`);
  const totalBytes = catalog.items.reduce((sum, item) => sum + item.bytes, 0);
  const selectedBytes = selected.reduce((sum, item) => sum + item.bytes, 0);
  const plan: PrecachePlan = { items: selected.length, bytes: selectedBytes,
    totalItems: catalog.items.length, totalBytes, partial: selected.length < catalog.items.length };
  options.onPlan?.(plan);
  const beforeStats = await cacheStats(); // Storage must actually be available before starting a download.
  let done = 0, bytes = 0;
  const present = new Set<string>();
  for (const item of selected) {
    signal.throwIfAborted();
    // Touch and pin every surviving item before new downloads can evict anything.
    if (await ensureAsset(item.key, { pin })) { present.add(item.key); done++; bytes += item.bytes; }
  }
  progress(done, bytes);
  const missing = selected.filter(item => !present.has(item.key));
  const skipped = new Set<string>();
  const missingBytes = missing.reduce((sum, item) => sum + item.bytes, 0);
  if (navigator.storage?.estimate && missingBytes > 0) {
    const estimate = await navigator.storage.estimate();
    if (estimate.quota !== undefined && estimate.usage !== undefined) {
      // Our own cache bytes are reclaimable; only the non-cache usage is fixed. Comparing raw quota-usage
      // rejected every refresh once the cache limit itself was full.
      const fixedUsage = Math.max(0, estimate.usage - beforeStats.bytes);
      if (fixedUsage + bytes + missingBytes > estimate.quota) throw new Error("浏览器剩余存储不足，请腾出空间后再下载");
    }
  }
  if (missing.length > 0) {
    const downloads = new AbortController();
    const onAbort = () => downloads.abort(abortReason(signal));
    if (signal.aborted) downloads.abort(abortReason(signal));
    else signal.addEventListener("abort", onAbort, { once: true });
    let next = 0;
    const worker = async () => {
      while (true) {
        if (downloads.signal.aborted) throw abortReason(downloads.signal);
        const item = missing[next++];
        if (!item) return;
        try {
          const { body, type } = await downloadWithRetries(item.url, downloads.signal);
          if (body.byteLength !== item.bytes) throw new InvalidResourceError("主机资源已变化，请刷新资源目录");
          if (item.key.startsWith("sha256/") && sha256Hex(new Uint8Array(body)) !== item.key.slice(7))
            throw new InvalidResourceError("新渲染器资源校验失败，请重新下载");
          await writeAsset(item.key, { bytes: body, type, used: Date.now() }, true, pin, limit);
        } catch (error) {
          // A catalog item evicted on the host (404/410) must not abort unrelated items in the same pack.
          if (error instanceof NonRetryableDownloadError && (error.status === 404 || error.status === 410)) {
            skipped.add(item.key);
            continue;
          }
          // Automatic drains isolate a stale/corrupt item; manual runs still surface the error to the user.
          if (error instanceof InvalidResourceError && options.isolateInvalid) {
            skipped.add(item.key);
            continue;
          }
          throw error;
        }
        done++; bytes += item.bytes; progress(done, bytes);
      }
    };
    try {
      await Promise.all(Array.from({ length: Math.min(PRECACHE_CONCURRENCY, missing.length) }, () => worker()));
    } catch (error) {
      downloads.abort(error);
      throw error;
    } finally {
      signal.removeEventListener("abort", onAbort);
    }
  }
  const kept: CatalogItem[] = [];
  for (const item of selected) {
    if (skipped.has(item.key)) continue;
    signal.throwIfAborted();
    if (await ensureAsset(item.key, { pin, touch: false })) kept.push(item);
    else throw new Error("部分缓存未能保留，请检查浏览器空间后重试");
  }
  if (kept.length === plan.items && !plan.partial) return plan;
  return { items: kept.length, bytes: kept.reduce((sum, item) => sum + item.bytes, 0),
    totalItems: plan.totalItems, totalBytes: plan.totalBytes, partial: true };
}
