// Content-addressed resources can survive changes to the seat route on plain HTTP.
import { sha256Hex } from "../../../../godot-scenewire/render-stream/scripts/lib/sha256";
export function assetKey(url: URL): string | null {
  const hash = /\/resources\/sha256\/([a-f0-9]{64})$/.exec(url.pathname)?.[1];
  if (hash) return `sha256/${hash}${url.search}`;
  const stream = /^\/custom\/cache\/stream\/([a-f0-9]{64})$/.exec(url.pathname)?.[1];
  if (stream && !url.search) return `sha256/${stream}`;
  const prepared = /^\/custom\/cache\/res\/([a-f0-9]{64})$/.exec(url.pathname)?.[1];
  const version = url.searchParams.get("b");
  if (prepared && version) return `legacy/${version}/res/${prepared}`;
  if (url.pathname.startsWith("/res/") && version) {
    const format = url.searchParams.get("format");
    if (format && format !== "raw" && format !== "png") return null;
    const fmt = url.searchParams.get("fmt");
    const key = "res://" + decodeURIComponent(url.pathname.slice(5))
      + (format === "png" ? "|format=png" : "")
      + (fmt ? `|fmt=${fmt}` : "");
    return `legacy/${version}/res/${sha256Hex(new TextEncoder().encode(key))}`;
  }
  if (/^\/(res|spines|bg|models)\//.test(url.pathname) && url.searchParams.has("b"))
    return url.pathname + canonicalSearch(url);
  if (url.pathname.startsWith("/app/render-stream/") && url.searchParams.has("build"))
    return url.pathname + canonicalSearch(url);
  if (/^\/app\/.+-[A-Za-z0-9_-]{8,}\.(wasm|js|mjs|css|png|webp|jpg|jpeg|svg|woff2?|ttf|otf|ico)$/i.test(url.pathname) && !url.search)
    return url.pathname;
  return null;
}

// Order-insensitive query string so minted parameter order differences never split one resource into two keys.
function canonicalSearch(url: URL): string {
  const entries = [...url.searchParams.entries()]
    .sort(([aKey, aValue], [bKey, bValue]) => aKey < bKey ? -1 : aKey > bKey ? 1 : aValue < bValue ? -1 : aValue > bValue ? 1 : 0);
  const params = new URLSearchParams();
  for (const [key, value] of entries) params.append(key, value);
  const text = params.toString();
  return text ? `?${text}` : "";
}

type Entry = { bytes: ArrayBuffer; type: string; used: number };
type SizeEntry = { size: number; used: number; pinned?: boolean };
type EvictionRow = { key: IDBValidKey; size: number; used: number; pinned: boolean };
export type CacheStats = { bytes: number; count: number };
type Totals = CacheStats;
const statsListeners = new Set<(stats: CacheStats) => void>();

/** Notified after this page's asset cache totals change, so the picker's MiB figure is not stale. */
export function subscribeCacheStats(listener: (stats: CacheStats) => void): () => void {
  statsListeners.add(listener);
  return () => { statsListeners.delete(listener); };
}

function notifyCacheStats(stats: CacheStats): void {
  for (const listener of statsListeners) {
    try { listener(stats); } catch { /* A UI subscriber must not break a cache write. */ }
  }
}
// Browser quota is dynamic: aim for 8 GiB, but leave headroom for other site data and never claim more
// than this browser actually grants. The 5 GiB floor keeps the cap useful when StorageManager is missing
// or its estimate is unavailable.
export const CACHE_CEILING_BYTES = 8 * 1024 * 1024 * 1024;
export const CACHE_MIN_LIMIT_BYTES = 5 * 1024 * 1024 * 1024;
export const CACHE_RESERVE_BYTES = 512 * 1024 * 1024;
const cacheLimitListeners = new Set<(limit: number) => void>();
let currentCacheLimit = CACHE_MIN_LIMIT_BYTES;
export let cacheLimit = CACHE_MIN_LIMIT_BYTES;
export let cacheLimitLabel = formatCacheLimit(cacheLimit);

function formatCacheLimit(bytes: number): string {
  return `${Number((bytes / (1024 * 1024 * 1024)).toFixed(1))} GiB`;
}
export function getCacheLimit(): number { return currentCacheLimit; }
export function subscribeCacheLimit(listener: (limit: number) => void): () => void {
  cacheLimitListeners.add(listener);
  return () => { cacheLimitListeners.delete(listener); };
}
function setCacheLimit(limit: number): void {
  if (limit === currentCacheLimit) return;
  currentCacheLimit = limit;
  cacheLimit = limit;
  cacheLimitLabel = formatCacheLimit(limit);
  for (const listener of cacheLimitListeners) {
    try { listener(limit); } catch { /* A UI subscriber must not break a cache refresh. */ }
  }
}
/** Recompute this page's own cache ceiling from the browser's current quota. */
export async function refreshCacheLimit(): Promise<number> {
  let limit = CACHE_MIN_LIMIT_BYTES;
  try {
    const estimate = await globalThis.navigator?.storage?.estimate();
    if (typeof estimate?.quota === "number" && Number.isFinite(estimate.quota) && estimate.quota > 0) {
      limit = Math.max(CACHE_MIN_LIMIT_BYTES, Math.min(CACHE_CEILING_BYTES, estimate.quota - CACHE_RESERVE_BYTES));
    }
  } catch { /* Keep the conservative floor when the storage API is unavailable. */ }
  setCacheLimit(limit);
  return limit;
}
const databaseName = "couchcoop-assets";
const databaseVersion = 3;
const totalsKey = "totals";
export type CachePersistenceState = "persistent" | "best-effort" | "unavailable";
let database: Promise<IDBDatabase> | undefined;
let lastUsed = 0;

function nextUsed(seed = Date.now()): number {
  lastUsed = Math.max(seed, lastUsed + 1);
  return lastUsed;
}

// Prefer automatic gameplay copies for eviction. Explicitly predownloaded resources only yield to a
// later predownload, so a game session cannot silently consume the space reserved for them.
export function planEvictions(rows: EvictionRow[], incomingKey: IDBValidKey, incomingSize: number,
  incomingPinned: boolean, limit: number): IDBValidKey[] | null {
  const candidates = rows.filter(row => row.key !== incomingKey);
  let total = incomingSize + candidates.reduce((sum, row) => sum + row.size, 0);
  if (total <= limit) return [];
  const victims: IDBValidKey[] = [];
  const oldestFirst = [...candidates].sort((a, b) => {
    if (a.pinned !== b.pinned) return Number(a.pinned) - Number(b.pinned);
    return a.used - b.used || String(a.key).localeCompare(String(b.key));
  });
  for (const row of oldestFirst) {
    if (total <= limit) break;
    if (row.pinned && !incomingPinned) continue;
    victims.push(row.key);
    total -= row.size;
  }
  return total <= limit ? victims : null;
}

function db(): Promise<IDBDatabase> {
  if (!database) {
    database = new Promise<IDBDatabase>((resolve, reject) => {
      const open = indexedDB.open(databaseName, databaseVersion);
      open.onupgradeneeded = (event) => {
        const oldVersion = event.oldVersion;
        const transaction = open.transaction!;
        const assets = open.result.objectStoreNames.contains("assets")
          ? transaction.objectStore("assets") : open.result.createObjectStore("assets");
        const sizes = open.result.objectStoreNames.contains("sizes")
          ? transaction.objectStore("sizes") : open.result.createObjectStore("sizes");
        const meta = open.result.objectStoreNames.contains("meta")
          ? transaction.objectStore("meta") : open.result.createObjectStore("meta");
        let bytes = 0;
        let count = 0;
        const finish = () => { meta.put({ bytes, count } satisfies Totals, totalsKey); };
        const cursor = (oldVersion < 2 ? assets : sizes).openCursor();
        cursor.onsuccess = () => {
          const row = cursor.result;
          if (!row) { finish(); return; }
          if (oldVersion < 2) {
            const size = row.value.bytes.byteLength;
            sizes.put({ size, used: row.value.used, pinned: false }, row.key);
            bytes += size;
            count += 1;
          } else {
            bytes += row.value.size;
            count += 1;
          }
          row.continue();
        };
      };
      open.onsuccess = () => {
        open.result.onversionchange = () => { open.result.close(); database = undefined; };
        resolve(open.result);
      };
      open.onerror = () => reject(open.error);
      open.onblocked = () => reject(new Error("请关闭其他旧版游戏标签页，再刷新此页面升级缓存"));
    }).catch(error => {
      database = undefined;
      throw error;
    });
  }
  return database;
}

function discardDatabase(): void {
  const pending = database;
  database = undefined;
  void pending?.then(opened => opened.close(), () => {});
}

function storageManager(): StorageManager | undefined {
  try { return globalThis.navigator?.storage; }
  catch { return undefined; }
}

export async function cachePersistenceState(): Promise<CachePersistenceState> {
  const storage = storageManager();
  if (!storage?.persisted) return "unavailable";
  try { return await storage.persisted() ? "persistent" : "best-effort"; }
  catch { return "unavailable"; }
}

export async function requestCachePersistence(): Promise<CachePersistenceState> {
  const storage = storageManager();
  if (!storage?.persist) return cachePersistenceState();
  try { return await storage.persist() ? "persistent" : "best-effort"; }
  catch { return "best-effort"; }
}

export async function clearAssetCache(): Promise<void> {
  const opened = await db();
  await new Promise<void>((resolve, reject) => {
    const tx = opened.transaction(["assets", "sizes", "meta"], "readwrite");
    tx.objectStore("assets").clear();
    tx.objectStore("sizes").clear();
    tx.objectStore("meta").put({ bytes: 0, count: 0 } satisfies Totals, totalsKey);
    tx.oncomplete = () => { resolve(); notifyCacheStats({ bytes: 0, count: 0 }); };
    tx.onerror = tx.onabort = () => reject(tx.error ?? new Error("无法清空网页资源缓存"));
  });
  lastUsed = 0;
}

export async function readAsset(key: string, options: { pin?: boolean; touch?: boolean } = {}): Promise<Entry | undefined> {
  try {
    const database = await db();
    return await new Promise((resolve, reject) => {
      const tx = database.transaction(["assets", "sizes"], "readwrite");
      const assetRequest = tx.objectStore("assets").get(key);
      const sizeRequest = tx.objectStore("sizes").get(key);
      let entry: Entry | undefined;
      let size: SizeEntry | undefined;
      let pending = 2;
      const ready = () => {
        if (--pending) return;
        if (!entry) return;
        const alreadyPinned = size?.pinned === true;
        const pinned = options.pin === true || alreadyPinned;
        // `touch:false` suppresses the recency write, not an explicit pin request. Returning early
        // whenever options.pin was set also skipped pinning an existing unpinned entry.
        if (options.touch === false && (!options.pin || alreadyPinned)) return;
        // Rewriting only the small metadata row touches recency without cloning the resource bytes.
        tx.objectStore("sizes").put({ size: entry.bytes.byteLength, used: nextUsed(),
          pinned } satisfies SizeEntry, key);
      };
      assetRequest.onsuccess = () => { entry = assetRequest.result; ready(); };
      sizeRequest.onsuccess = () => { size = sizeRequest.result; ready(); };
      tx.oncomplete = () => resolve(entry);
      // A full metadata store must not turn a usable cached resource into a network miss.
      tx.onerror = tx.onabort = () => entry ? resolve(entry) : reject(tx.error);
    });
  } catch { return undefined; }
}

/**
 * Pin or refresh an existing entry using metadata only. Both records must exist; no asset bytes are read.
 * Returns true once both records were observed, even if the metadata-only write later fails, so an intact
 * cached value is never turned into a network miss. `touch:false` suppresses recency writes.
 */
export async function ensureAsset(key: string, options: { pin?: boolean; touch?: boolean } = {}): Promise<boolean> {
  try {
    const database = await db();
    return await new Promise<boolean>(resolve => {
      const tx = database.transaction(["assets", "sizes"], "readwrite");
      const assetRequest = tx.objectStore("assets").getKey(key);
      const sizeRequest = tx.objectStore("sizes").get(key);
      let assetPresent = false;
      let size: SizeEntry | undefined;
      let pending = 2;
      let observed = false;
      const ready = () => {
        if (--pending) return;
        if (!assetPresent || !size) return;
        observed = true;
        const alreadyPinned = size.pinned === true;
        const pinned = options.pin === true || alreadyPinned;
        // `touch:false` suppresses recency, not an explicit pin request. Only update metadata when needed.
        if (options.touch === false && (!options.pin || alreadyPinned)) return;
        tx.objectStore("sizes").put({ size: size.size, used: nextUsed(), pinned } satisfies SizeEntry, key);
      };
      assetRequest.onsuccess = () => { assetPresent = assetRequest.result !== undefined; ready(); };
      sizeRequest.onsuccess = () => { size = sizeRequest.result as SizeEntry | undefined; ready(); };
      tx.oncomplete = () => resolve(observed);
      // A metadata write failure must not hide bytes that were already present.
      tx.onerror = tx.onabort = () => resolve(observed);
    });
  } catch { return false; }
}
// Existence-only check against the small metadata store: never loads the resource byte array into memory.
export async function hasAsset(key: string): Promise<boolean> {
  try {
    const database = await db();
    return await new Promise<boolean>(resolve => {
      const request = database.transaction("sizes").objectStore("sizes").getKey(key);
      request.onsuccess = () => resolve(request.result !== undefined);
      request.onerror = () => resolve(false);
    });
  } catch { return false; }
}

/** Return the requested keys present in the metadata index using one read-only transaction. */
export async function existingAssetKeys(keys: readonly string[]): Promise<Set<string>> {
  const requested = new Set(keys);
  const present = new Set<string>();
  if (requested.size === 0) return present;
  try {
    const database = await db();
    await new Promise<void>(resolve => {
      const request = database.transaction("sizes").objectStore("sizes").getAllKeys();
      request.onsuccess = () => {
        for (const key of request.result) if (typeof key === "string" && requested.has(key)) present.add(key);
        resolve();
      };
      request.onerror = () => resolve();
    });
  } catch { /* Unavailable storage behaves like a miss, as hasAsset does. */ }
  return present;
}
export async function cacheStats(): Promise<{ bytes: number; count: number }> {
  const database = await db();
  return new Promise((resolve, reject) => {
    const request = database.transaction("meta").objectStore("meta").get(totalsKey);
    request.onsuccess = () => {
      const totals = request.result as Totals | undefined;
      if (totals) { resolve({ bytes: totals.bytes, count: totals.count }); return; }
      // A database created before the meta store has no totals row. Scan once so a later write repairs it.
      const stats = { bytes: 0, count: 0 };
      const cursor = database.transaction("sizes").objectStore("sizes").openCursor();
      cursor.onsuccess = () => {
        const row = cursor.result;
        if (!row) { resolve(stats); return; }
        stats.bytes += row.value.size; stats.count++; row.continue();
      };
      cursor.onerror = () => reject(cursor.error);
    };
    request.onerror = () => reject(request.error);
  });
}
export async function writeAsset(key: string, entry: Entry, strict = false, pin = false,
  limit = currentCacheLimit): Promise<void> {
  if (entry.bytes.byteLength > limit) { if (strict) throw new Error("资源超过缓存容量"); return; }
  try {
    const database = await db();
    await new Promise<void>((resolve, reject) => {
      const tx = database.transaction(["assets", "sizes", "meta"], "readwrite");
      const store = tx.objectStore("assets");
      const sizes = tx.objectStore("sizes");
      const meta = tx.objectStore("meta");
      let failure: Error | undefined;
      let committedTotals: Totals | undefined;
      let totals: Totals | undefined;
      let existing: SizeEntry | undefined;
      let pending = 2;
      const ready = () => {
        if (--pending) return;
        const effectivePin = pin || existing?.pinned === true;
        const baseBytes = totals ? Math.max(0, totals.bytes - (existing?.size ?? 0)) : 0;
        const baseCount = totals ? Math.max(0, totals.count - (existing ? 1 : 0)) : 0;
        const commit = (victims: IDBValidKey[], evictedBytes: number, evictedCount: number,
          exactBaseBytes: number, exactBaseCount: number) => {
          for (const victim of victims) { store.delete(victim); sizes.delete(victim); }
          const used = nextUsed(entry.used);
          store.put({ ...entry, used }, key);
          sizes.put({ size: entry.bytes.byteLength, used, pinned: effectivePin } satisfies SizeEntry, key);
          committedTotals = { bytes: exactBaseBytes - evictedBytes + entry.bytes.byteLength,
            count: exactBaseCount - evictedCount + 1 };
          meta.put(committedTotals, totalsKey);
        };
        if (totals && baseBytes + entry.bytes.byteLength <= limit) {
          commit([], 0, 0, baseBytes, baseCount);
          return;
        }
        const rows: EvictionRow[] = [];
        const cursor = sizes.openCursor();
        cursor.onsuccess = () => {
          const row = cursor.result;
          if (row) {
            if (row.key !== key)
              rows.push({ key: row.key, size: row.value.size, used: row.value.used, pinned: row.value.pinned === true });
            row.continue();
            return;
          }
          const exactBaseBytes = rows.reduce((sum, row) => sum + row.size, 0);
          const exactBaseCount = rows.length;
          const victims = planEvictions(rows, key, entry.bytes.byteLength, effectivePin, limit);
          if (victims === null) {
            if (strict) {
              failure = new Error("缓存空间不足，无法保留全部预下载资源");
              tx.abort();
            }
            return;
          }
          const victimSet = new Set(victims);
          let evictedBytes = 0, evictedCount = 0;
          for (const row of rows) if (victimSet.has(row.key)) { evictedBytes += row.size; evictedCount++; }
          commit(victims, evictedBytes, evictedCount, exactBaseBytes, exactBaseCount);
        };
        cursor.onerror = () => { failure = cursor.error instanceof Error ? cursor.error : undefined; tx.abort(); };
      };
      const totalsRequest = meta.get(totalsKey);
      totalsRequest.onsuccess = () => { totals = totalsRequest.result as Totals | undefined; ready(); };
      totalsRequest.onerror = () => { failure = totalsRequest.error instanceof Error ? totalsRequest.error : undefined; tx.abort(); };
      const existingRequest = sizes.get(key);
      existingRequest.onsuccess = () => { existing = existingRequest.result as SizeEntry | undefined; ready(); };
      existingRequest.onerror = () => { failure = existingRequest.error instanceof Error ? existingRequest.error : undefined; tx.abort(); };
      tx.oncomplete = () => { resolve(); if (committedTotals) notifyCacheStats(committedTotals); };
      tx.onerror = tx.onabort = () => reject(failure ?? tx.error);
    });
  } catch (error) { if (strict) throw error; /* Storage denial must not stop gameplay. */ }
}

function isStaleVersionKey(key: IDBValidKey, currentToken: string): boolean {
  if (typeof key !== "string") return false;
  if (key.startsWith("legacy/")) {
    const resource = key.lastIndexOf("/res/");
    const separator = resource > 7 ? resource : key.indexOf("/", 7);
    if (separator > 7) return key.slice(7, separator) !== currentToken;
  }
  if (/^\/(res|spines|bg|models)\//.test(key)) {
    try {
      const token = new URL(key, "http://localhost").searchParams.get("b");
      if (token && token !== currentToken) return true;
    } catch { return false; }
  }
  return false;
}

export async function pruneStaleVersionAssets(currentToken: string): Promise<number> {
  if (!currentToken) return 0;
  if (typeof indexedDB === "undefined" || typeof indexedDB.open !== "function") return 0;
  try {
    const database = await db();
    return await new Promise<number>((resolve, reject) => {
      const tx = database.transaction(["assets", "sizes", "meta"], "readwrite");
      const assets = tx.objectStore("assets");
      const sizes = tx.objectStore("sizes");
      const meta = tx.objectStore("meta");
      let removed = 0;
      let keptBytes = 0;
      let keptCount = 0;
      const cursor = sizes.openCursor();
      cursor.onsuccess = () => {
        const row = cursor.result;
        if (!row) {
          meta.put({ bytes: keptBytes, count: keptCount } satisfies Totals, totalsKey);
          return;
        }
        if (isStaleVersionKey(row.key, currentToken)) {
          assets.delete(row.key);
          sizes.delete(row.key);
          removed++;
        } else {
          keptBytes += row.value.size;
          keptCount++;
        }
        row.continue();
      };
      tx.oncomplete = () => { resolve(removed); notifyCacheStats({ bytes: keptBytes, count: keptCount }); };
      tx.onerror = tx.onabort = () => reject(tx.error);
    });
  } catch (error) {
    // A closed or broken connection stays cached otherwise, making every later retry fail the same way.
    discardDatabase();
    throw error;
  }
}
