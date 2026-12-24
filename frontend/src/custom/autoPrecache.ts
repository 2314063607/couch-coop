import { hasAsset, requestCachePersistence } from "./assetCache";
import { isManualPrecacheRunning, loadCatalog, precache, type CacheRenderer, type CatalogItem } from "./precache";
import { getMeasuredRttMs, subscribeRealtimeActivity } from "./network";
import { whenAssetVersion } from "@/join/assetVersion";

// Automatic background predownload paced by realtime-traffic quiet windows (one-shot debounce, never a poll).
export const AUTO_QUIET_MS = 4_000;
export const AUTO_BATCH_MAX_ITEMS = 2;
export const AUTO_BATCH_MAX_BYTES = 512 * 1024;
export const POST_ABORT_QUIET_MS = 6_000;
export const AUTO_MAX_RTT_MS = 120;

export type AutoPrecacheDeps = {
  loadCatalog: typeof loadCatalog;
  precache: typeof precache;
  hasAsset: (key: string) => Promise<boolean>;
  isManualRunning: () => boolean;
  persist: () => Promise<unknown>;
  subscribeActivity: (listener: () => void) => () => void;
  getMeasuredRttMs: () => number | null;
};

const defaultDeps: AutoPrecacheDeps = {
  loadCatalog, precache, hasAsset, isManualRunning: isManualPrecacheRunning, persist: requestCachePersistence,
  subscribeActivity: subscribeRealtimeActivity, getMeasuredRttMs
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
    const seen = new Set<string>();
    const missing: CatalogItem[] = [];
    for (const catalog of catalogs) {
      for (const item of catalog.items) {
        if (seen.has(item.key)) continue;
        seen.add(item.key);
        if (!await deps.hasAsset(item.key)) missing.push(item);
      }
    }
    return missing;
  }

  async function runBatch(): Promise<void> {
    if (running || blocked()) return;
    if (cooldownRemaining() > 0) { schedule(quietMs); return; }
    running = true;
    const controller = new AbortController();
    batchAbort = controller;
    try {
      const missing = await loadMissing(controller.signal);
      if (stopped || controller.signal.aborted) return;
      const batch = pickAutoBatch(missing);
      if (batch.length === 0) { satisfied = true; return; }
      const firstUrl = batch[0]!.url;
      const renderer: CacheRenderer = firstUrl.startsWith("/custom/cache/stream/") ? "stream" : "classic";
      const scope = renderer === "stream" ? "host-cached-stream-resources" : "host-cached-resources";
      // pin=false keeps the 5 GiB budget from becoming permanently locked by background fills; manual pins win.
      await deps.precache({ scope, items: batch, totalBytes: batch.reduce((sum, i) => sum + i.bytes, 0) },
        controller.signal, () => { }, { pin: false });
    } catch {
      // Aborts (realtime traffic, hidden tab, offline, manual predownload) or transient errors retry after quiet.
    } finally {
      if (batchAbort === controller) batchAbort = undefined;
      running = false;
      if (!stopped && !satisfied) schedule(quietMs);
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
  whenAssetVersion(() => { satisfied = false; schedule(quietMs); });
  schedule();

  return () => {
    stopped = true;
    clearTimer();
    batchAbort?.abort();
    unsubscribeActivity();
    win.removeEventListener("offline", onOffline);
    win.removeEventListener("online", onOnline);
    doc.removeEventListener("visibilitychange", onVisibility);
    win.removeEventListener("pointerdown", onUserGesture);
    win.removeEventListener("keydown", onUserGesture);
    connection?.removeEventListener?.("change", onConnectionChange);
  };
}
