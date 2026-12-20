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
    return url.pathname + url.search;
  if (/^\/app\/.+-[A-Za-z0-9_-]{8,}\.(wasm|js|mjs|css|png|webp|jpg|jpeg|svg|woff2?|ttf|otf|ico)$/i.test(url.pathname) && !url.search)
    return url.pathname;
  return null;
}

type Entry = { bytes: ArrayBuffer; type: string; used: number };
type SizeEntry = { size: number; used: number; pinned?: boolean };
type EvictionRow = { key: IDBValidKey; size: number; used: number; pinned: boolean };
export const cacheLimit = 2 * 1024 * 1024 * 1024;
const databaseName = "couchcoop-assets";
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
      const open = indexedDB.open(databaseName, 2);
      open.onupgradeneeded = () => {
        const assets = open.result.objectStoreNames.contains("assets") ? open.transaction!.objectStore("assets") : open.result.createObjectStore("assets");
        const sizes = open.result.createObjectStore("sizes");
        const cursor = assets.openCursor();
        cursor.onsuccess = () => {
          const row = cursor.result;
          if (row) { sizes.put({ size: row.value.bytes.byteLength, used: row.value.used, pinned: false }, row.key); row.continue(); }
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
    const tx = opened.transaction(["assets", "sizes"], "readwrite");
    tx.objectStore("assets").clear();
    tx.objectStore("sizes").clear();
    tx.oncomplete = () => resolve();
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
        const pinned = options.pin === true || size?.pinned === true;
        if (options.touch === false && (!options.pin || pinned)) return;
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
export async function cacheStats(): Promise<{ bytes: number; count: number }> {
  const database = await db();
  return new Promise((resolve, reject) => {
    const stats = { bytes: 0, count: 0 };
    const request = database.transaction("sizes").objectStore("sizes").openCursor();
    request.onsuccess = () => {
      const row = request.result;
      if (!row) { resolve(stats); return; }
      stats.bytes += row.value.size; stats.count++; row.continue();
    };
    request.onerror = () => reject(request.error);
  });
}
export async function writeAsset(key: string, entry: Entry, strict = false, pin = false,
  limit = cacheLimit): Promise<void> {
  if (entry.bytes.byteLength > limit) { if (strict) throw new Error("资源超过缓存容量"); return; }
  try {
    const database = await db();
    await new Promise<void>((resolve, reject) => {
      const tx = database.transaction(["assets", "sizes"], "readwrite");
      const store = tx.objectStore("assets");
      const sizes = tx.objectStore("sizes");
      const rows: EvictionRow[] = [];
      let failure: Error | undefined;
      const cursor = sizes.openCursor();
      cursor.onsuccess = () => {
        const row = cursor.result;
        if (row) {
          rows.push({ key: row.key, size: row.value.size, used: row.value.used, pinned: row.value.pinned === true });
          row.continue();
          return;
        }
        const existing = rows.find(row => row.key === key);
        const effectivePin = pin || existing?.pinned === true;
        const victims = planEvictions(rows, key, entry.bytes.byteLength, effectivePin, limit);
        if (victims === null) {
          if (strict) {
            failure = new Error("缓存空间不足，无法保留全部预下载资源");
            tx.abort();
          }
          return;
        }
        for (const victim of victims) { store.delete(victim); sizes.delete(victim); }
        const used = nextUsed(entry.used);
        store.put({ ...entry, used }, key);
        sizes.put({ size: entry.bytes.byteLength, used, pinned: effectivePin } satisfies SizeEntry, key);
      };
      tx.oncomplete = () => resolve();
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
      const tx = database.transaction(["assets", "sizes"], "readwrite");
      const assets = tx.objectStore("assets");
      const sizes = tx.objectStore("sizes");
      let removed = 0;
      const cursor = sizes.openCursor();
      cursor.onsuccess = () => {
        const row = cursor.result;
        if (!row) return;
        if (isStaleVersionKey(row.key, currentToken)) {
          assets.delete(row.key);
          sizes.delete(row.key);
          removed++;
        }
        row.continue();
      };
      tx.oncomplete = () => resolve(removed);
      tx.onerror = tx.onabort = () => reject(tx.error);
    });
  } catch (error) {
    // A closed or broken connection stays cached otherwise, making every later retry fail the same way.
    discardDatabase();
    throw error;
  }
}
