import { ensureAsset, existingAssetKeys, refreshCacheLimit, requestCachePersistence } from "./assetCache";
import {
  isManualPrecacheRunning, loadCatalog, precache, subscribeManualPrecache,
  type CacheRenderer, type CatalogItem
} from "./precache";
import { getMeasuredRttMs, subscribeMeasuredRtt, subscribeRealtimeActivity } from "./network";
import { whenAssetVersion } from "@/join/assetVersion";

// Automatic background predownload paced by realtime-traffic quiet windows (one-shot debounce, never a poll).
export const AUTO_QUIET_MS = 4_000;
export const AUTO_BATCH_MAX_ITEMS = 2;
export const AUTO_BATCH_MAX_BYTES = 512 * 1024;
export const POST_ABORT_QUIET_MS = 6_000;
export const AUTO_MAX_RTT_MS = 120;
export const AUTO_MAX_FAILURE_DELAY_MS = 300_000;

export type AutoPrecacheDeps = {
  loadCatalog: typeof loadCatalog;
  precache: typeof precache;
  existingAssetKeys: (keys: readonly string[]) => Promise<Set<string>>;
  verifyAsset: (key: string) => Promise<boolean>;
  isManualRunning: () => boolean;
  persist: () => Promise<unknown>;
  subscribeActivity: (listener: () => void) => () => void;
  subscribeManual: (listener: () => void) => () => void;
  subscribeRtt: (listener: () => void) => () => void;
  getMeasuredRttMs: () => number | null;
  refreshLimit: () => Promise<unknown>;
};

const defaultDeps: AutoPrecacheDeps = {
  loadCatalog, precache, existingAssetKeys, isManualRunning: isManualPrecacheRunning, persist: requestCachePersistence,
  verifyAsset: key => ensureAsset(key, { pin: false, touch: false }),
  subscribeActivity: subscribeRealtimeActivity, subscribeManual: subscribeManualPrecache,
  subscribeRtt: subscribeMeasuredRtt, getMeasuredRttMs, refreshLimit: refreshCacheLimit
};

export function pickAutoBatch(items: CatalogItem[], maxItems = AUTO_BATCH_MAX_ITEMS,
  maxBytes = AUTO_BATCH_MAX_BYTES): CatalogItem[] {
  const batch: CatalogItem[] = [];
  let bytes = 0;
  for (const item of items) {
    if (batch.length >= maxItems) break;
    if (item.bytes > maxBytes || (batch.length > 0 && bytes + item.bytes > maxBytes)) continue;
    batch.push(item);
    bytes += item.bytes;
  }
  if (batch.length === 0 && items.length > 0) {
    // The byte cap is a small-batch pacing budget, not a filter. Once only larger items remain,
    // take the smallest one as a single-item batch so the directory can still reach 100%.
    let smallest = items[0]!;
    for (const item of items) if (item.bytes < smallest.bytes) smallest = item;
    return [smallest];
  }
  return batch;
}

export function installAutoPrecache(overrides: Partial<AutoPrecacheDeps> & {
  quietMs?: number;
  postAbortQuietMs?: number;
} = {}): () => void {
  const deps: AutoPrecacheDeps = { ...defaultDeps, ...overrides };
  const quietMs = overrides.quietMs ?? AUTO_QUIET_MS;
  const postAbortQuietMs = overrides.postAbortQuietMs ?? POST_ABORT_QUIET_MS;
  const doc = typeof document !== "undefined" ? document : undefined;
  const win = typeof window !== "undefined" ? window : undefined;
  if (!win || !doc) return () => { };
  let stopped = false;
  let timer: ReturnType<typeof setTimeout> | undefined;
  let batchAbort: AbortController | undefined;
  let running = false;
  let satisfied = false;
  // The missing list is loaded once per idle drain instead of re-downloading both catalogs (2.7 MB)
  // for every two items. It is cleared on a fresh idle run so host-generated additions are seen.
  let pending: CatalogItem[] | undefined;
  // Items skipped by a partial catalog plan wait here and are retried singly after active work drains.
  let deferred: CatalogItem[] = [];
  let failures = 0;
  let lastAbortAt = Number.NEGATIVE_INFINITY;
  let offline = typeof navigator !== "undefined" && navigator.onLine === false;
  let connection: { saveData?: boolean; effectiveType?: string; addEventListener?: Function; removeEventListener?: Function } | undefined;
  try { connection = (navigator as Navigator & { connection?: typeof connection }).connection; } catch { }

  const constrainedNetwork = (): boolean =>
    connection?.saveData === true || /(^|-)2g$/.test(connection?.effectiveType ?? "");

  const isHidden = (): boolean => doc?.hidden === true;
  // No measured RTT (null/undefined/<=0) does not block by itself: only a real measurement above the cap does.
  const highRtt = (): boolean => {
    const rtt = deps.getMeasuredRttMs();
    return typeof rtt === "number" && Number.isFinite(rtt) && rtt > AUTO_MAX_RTT_MS;
  };
  const blocked = (): boolean =>
    stopped || offline || isHidden() || constrainedNetwork() || deps.isManualRunning() || highRtt();
  const cooldownRemaining = (): number =>
    Math.max(0, lastAbortAt + postAbortQuietMs - Date.now());
  const failureDelay = (): number => Math.min(AUTO_MAX_FAILURE_DELAY_MS,
    quietMs * 2 ** Math.min(6, Math.max(0, failures - 1)));
  let gateBlocked = deps.isManualRunning() || highRtt();

  function clearTimer(): void {
    if (timer !== undefined) { clearTimeout(timer); timer = undefined; }
  }

  function schedule(delay = quietMs): void {
    clearTimer();
    if (blocked()) return;
    timer = setTimeout(() => { timer = undefined; void runBatch(); }, Math.max(delay, cooldownRemaining()));
  }

  async function loadMissing(signal: AbortSignal): Promise<CatalogItem[]> {
    const catalogs = await Promise.all([
      deps.loadCatalog(signal, "classic"),
      deps.loadCatalog(signal, "stream")
    ]);
    signal.throwIfAborted();
    const seen = new Set<string>();
    const unique: CatalogItem[] = [];
    for (const catalog of catalogs) {
      for (const item of catalog.items) {
        if (seen.has(item.key)) continue;
        seen.add(item.key);
        unique.push(item);
      }
    }
    const present = await deps.existingAssetKeys(unique.map(item => item.key));
    signal.throwIfAborted();
    return unique.filter(item => !present.has(item.key));
  }

  async function runBatch(): Promise<void> {
    if (running || blocked()) return;
    if (cooldownRemaining() > 0) { schedule(quietMs); return; }
    running = true;
    const controller = new AbortController();
    batchAbort = controller;
    let succeeded = false;
    let attempted: CatalogItem[] = [];
    let attemptedFromDeferred = false;
    try {
      if (pending === undefined) {
        await deps.refreshLimit();
        pending = await loadMissing(controller.signal);
        deferred = [];
      }
      if (stopped || controller.signal.aborted) return;
      if (pending.length === 0 && deferred.length === 0) { satisfied = true; succeeded = true; return; }
      attemptedFromDeferred = pending.length === 0;
      const batch = attemptedFromDeferred ? [deferred[0]!] : pickAutoBatch(pending);
      attempted = batch;
      if (batch.length === 0) {
        if (deferred.length === 0) { satisfied = true; succeeded = true; }
        return;
      }
      const firstUrl = batch[0]!.url;
      const renderer: CacheRenderer = firstUrl.startsWith("/custom/cache/stream/") ? "stream" : "classic";
      const scope = renderer === "stream" ? "host-cached-stream-resources" : "host-cached-resources";
      // pin=false keeps the 5 GiB budget from becoming permanently locked by background fills; manual pins win.
      const plan = await deps.precache({ scope, items: batch, totalBytes: batch.reduce((sum, i) => sum + i.bytes, 0) },
        controller.signal, () => { }, { pin: false, isolateInvalid: true });
      controller.signal.throwIfAborted();
      if (plan.partial) {
        const present = new Set<string>();
        for (const item of batch) if (await deps.verifyAsset(item.key)) present.add(item.key);
        controller.signal.throwIfAborted();
        const absent = batch.filter(item => !present.has(item.key));
        removeAttempted(batch, attemptedFromDeferred);
        defer(absent);
        if (absent.length > 0) {
          failures += 1;
          if (pending!.length > 0) succeeded = true;
          return;
        }
      } else {
        removeAttempted(batch, attemptedFromDeferred);
      }
      failures = 0;
      if (pending!.length === 0 && deferred.length === 0) { satisfied = true; succeeded = true; }
      else if (pending!.length > 0 || attemptedFromDeferred) succeeded = true;
    } catch {
      // Aborts (realtime traffic, hidden tab, offline, manual predownload) or transient errors keep
      // the pending queue for the next idle run and back off instead of hot-looping every 4 s.
      if (!controller.signal.aborted) {
        failures += 1;
        // A failed deferred retry rotates behind its peers; active failures keep whole-batch backoff
        // so a global quota/storage outage cannot sweep the whole catalog item by item.
        if (attemptedFromDeferred && attempted.length > 0) {
          removeAttempted(attempted, true);
          defer(attempted);
        }
      }
    } finally {
      if (batchAbort === controller) batchAbort = undefined;
      running = false;
      if (!stopped && !satisfied) {
        if (succeeded) schedule(0);
        else if (controller.signal.aborted) schedule(quietMs);
        else schedule(failureDelay());
      }
    }
  }

  const onGateChange = () => {
    if (stopped) return;
    const nowBlocked = deps.isManualRunning() || highRtt();
    if (nowBlocked === gateBlocked) return;
    gateBlocked = nowBlocked;
    if (nowBlocked) {
      clearTimer();
      batchAbort?.abort();
      return;
    }
    if (!satisfied) schedule(quietMs / 2);
  };

  function removeAttempted(batch: CatalogItem[], fromDeferred: boolean): void {
    const keys = new Set(batch.map(item => item.key));
    const queue = fromDeferred ? deferred : pending;
    if (!queue) return;
    for (let index = queue.length - 1; index >= 0; index--) {
      if (keys.has(queue[index]!.key)) queue.splice(index, 1);
    }
  }

  function defer(items: CatalogItem[]): void {
    const queued = new Set(deferred.map(item => item.key));
    for (const item of items) {
      if (queued.has(item.key)) continue;
      deferred.push(item);
      queued.add(item.key);
    }
  }

  const onRealtimeActivity = () => {
    if (stopped) return;
    if (running) {
      lastAbortAt = Date.now();
      batchAbort?.abort();
      schedule(postAbortQuietMs);
      return;
    }
    if (satisfied) return;
    schedule(quietMs);
  };

  const onOffline = () => {
    offline = true;
    clearTimer();
    batchAbort?.abort();
  };
  const onOnline = () => { offline = false; schedule(quietMs / 2); };
  const onVisibility = () => {
    if (doc.hidden) {
      clearTimer();
      batchAbort?.abort();
    } else {
      satisfied = false;
      pending = undefined;
      deferred = [];
      schedule(quietMs / 2);
    }
  };
  const onConnectionChange = () => {
    if (constrainedNetwork()) { clearTimer(); batchAbort?.abort(); }
    else schedule(quietMs / 2);
  };
  let persistedRequested = false;
  const onUserGesture = () => {
    if (persistedRequested) return;
    persistedRequested = true;
    void deps.persist();
  };

  win.addEventListener("offline", onOffline);
  win.addEventListener("online", onOnline);
  doc.addEventListener("visibilitychange", onVisibility);
  win.addEventListener("pointerdown", onUserGesture, { once: true, passive: true, capture: true });
  win.addEventListener("keydown", onUserGesture, { once: true, passive: true, capture: true });
  connection?.addEventListener?.("change", onConnectionChange);
  const unsubscribeActivity = deps.subscribeActivity(onRealtimeActivity);
  const unsubscribeManual = deps.subscribeManual(onGateChange);
  const unsubscribeRtt = deps.subscribeRtt(onGateChange);
  whenAssetVersion(() => { satisfied = false; pending = undefined; deferred = []; schedule(quietMs); });
  schedule();

  return () => {
    stopped = true;
    clearTimer();
    batchAbort?.abort();
    unsubscribeActivity();
    unsubscribeManual();
    unsubscribeRtt();
    win.removeEventListener("offline", onOffline);
    win.removeEventListener("online", onOnline);
    doc.removeEventListener("visibilitychange", onVisibility);
    win.removeEventListener("pointerdown", onUserGesture);
    win.removeEventListener("keydown", onUserGesture);
    connection?.removeEventListener?.("change", onConnectionChange);
  };
}
