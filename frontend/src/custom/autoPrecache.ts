import { watch } from "vue";
import { hasAsset, requestCachePersistence } from "./assetCache";
import { isManualPrecacheRunning, loadCatalog, precache, type CacheRenderer, type CatalogItem } from "./precache";
import { traffic } from "./traffic";
import { whenAssetVersion } from "@/join/assetVersion";

// Automatic background predownload paced by network quiet windows (event-driven debounce, never a poll).
export const AUTO_QUIET_MS = 4_000;
export const AUTO_BATCH_MAX_ITEMS = 4;
export const AUTO_BATCH_MAX_BYTES = 24 * 1024 * 1024;
export const AUTO_POST_BATCH_SETTLE_MS = 1_500;

export type AutoPrecacheDeps = {
  loadCatalog: typeof loadCatalog;
  precache: typeof precache;
  hasAsset: (key: string) => Promise<boolean>;
  isManualRunning: () => boolean;
  persist: () => Promise<unknown>;
};

const defaultDeps: AutoPrecacheDeps = {
  loadCatalog, precache, hasAsset, isManualRunning: isManualPrecacheRunning, persist: requestCachePersistence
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

export function installAutoPrecache(overrides: Partial<AutoPrecacheDeps> & { quietMs?: number } = {}): () => void {
  const deps: AutoPrecacheDeps = { ...defaultDeps, ...overrides };
  const quietMs = overrides.quietMs ?? AUTO_QUIET_MS;
  const doc = typeof document !== "undefined" ? document : undefined;
  const win = typeof window !== "undefined" ? window : undefined;
  if (!win || !doc) return () => { };
  let stopped = false;
  let timer: ReturnType<typeof setTimeout> | undefined;
  let postBatchTimer: ReturnType<typeof setTimeout> | undefined;
  let batchAbort: AbortController | undefined;
  let running = false;
  let suppressTraffic = 0;
  let satisfied = false;
  let offline = typeof navigator !== "undefined" && navigator.onLine === false;
  let connection: { saveData?: boolean; effectiveType?: string; addEventListener?: Function; removeEventListener?: Function } | undefined;
  try { connection = (navigator as Navigator & { connection?: typeof connection }).connection; } catch { }

  const constrainedNetwork = (): boolean =>
    connection?.saveData === true || /(^|-)2g$/.test(connection?.effectiveType ?? "");

  const isHidden = (): boolean => doc?.hidden === true;

  function schedule(delay = quietMs): void {
    if (stopped || offline || isHidden() || constrainedNetwork() || deps.isManualRunning()) return;
    if (timer !== undefined) clearTimeout(timer);
    timer = setTimeout(() => { timer = undefined; void runBatch(); }, delay);
  }

  async function loadMissing(): Promise<CatalogItem[]> {
    const catalogs = await Promise.all([
      deps.loadCatalog(undefined, "classic"),
      deps.loadCatalog(undefined, "stream")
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
    if (stopped || running || offline || isHidden() || constrainedNetwork() || deps.isManualRunning()) return;
    running = true;
    suppressTraffic++;
    const controller = new AbortController();
    batchAbort = controller;
    try {
      const missing = await loadMissing();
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
      // Aborts (hidden tab, offline, manual predownload) or transient network errors simply retry on a later quiet window.
    } finally {
      if (batchAbort === controller) batchAbort = undefined;
      running = false;
      if (postBatchTimer !== undefined) clearTimeout(postBatchTimer);
      postBatchTimer = setTimeout(() => {
        postBatchTimer = undefined;
        suppressTraffic = Math.max(0, suppressTraffic - 1);
        if (!stopped && !satisfied) schedule();
      }, AUTO_POST_BATCH_SETTLE_MS);
    }
  }

  const onOffline = () => {
    offline = true;
    if (timer !== undefined) { clearTimeout(timer); timer = undefined; }
    batchAbort?.abort();
  };
  const onOnline = () => { offline = false; schedule(quietMs / 2); };
  const onVisibility = () => {
    if (doc.hidden) {
      if (timer !== undefined) { clearTimeout(timer); timer = undefined; }
      batchAbort?.abort();
    } else {
      satisfied = false;
      schedule(quietMs / 2);
    }
  };
  const onConnectionChange = () => {
    if (constrainedNetwork()) batchAbort?.abort();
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
  const stopWatch = watch(() => [traffic.http, traffic.received, traffic.sent], () => {
    if (suppressTraffic === 0) schedule();
  });
  whenAssetVersion(() => { satisfied = false; schedule(quietMs); });
  schedule();

  return () => {
    stopped = true;
    if (timer !== undefined) clearTimeout(timer);
    if (postBatchTimer !== undefined) clearTimeout(postBatchTimer);
    batchAbort?.abort();
    stopWatch();
    win.removeEventListener("offline", onOffline);
    win.removeEventListener("online", onOnline);
    doc.removeEventListener("visibilitychange", onVisibility);
    win.removeEventListener("pointerdown", onUserGesture);
    win.removeEventListener("keydown", onUserGesture);
    connection?.removeEventListener?.("change", onConnectionChange);
  };
}
