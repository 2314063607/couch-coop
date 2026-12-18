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
    const key = "res://" + decodeURIComponent(url.pathname.slice(5)) + (format === "png" ? "|format=png" : "");
    return `legacy/${version}/res/${sha256Hex(new TextEncoder().encode(key))}`;
  }
  if (/^\/(res|spines|bg|models)\//.test(url.pathname) && url.searchParams.has("b"))
    return url.pathname + url.search;
  return null;
}

type Entry = { bytes: ArrayBuffer; type: string; used: number };
export const cacheLimit = 2 * 1024 * 1024 * 1024;
let database: Promise<IDBDatabase> | undefined;
function db(): Promise<IDBDatabase> {
  return database ??= new Promise((resolve, reject) => {
    const open = indexedDB.open("couchcoop-assets", 2);
    open.onupgradeneeded = () => {
      const assets = open.result.objectStoreNames.contains("assets") ? open.transaction!.objectStore("assets") : open.result.createObjectStore("assets");
      const sizes = open.result.createObjectStore("sizes");
      const cursor = assets.openCursor();
      cursor.onsuccess = () => {
        const row = cursor.result;
        if (row) { sizes.put({ size: row.value.bytes.byteLength, used: row.value.used }, row.key); row.continue(); }
      };
    };
    open.onsuccess = () => {
      open.result.onversionchange = () => { open.result.close(); database = undefined; };
      resolve(open.result);
    };
    open.onerror = () => reject(open.error);
    open.onblocked = () => reject(new Error("请关闭其他旧版游戏标签页，再刷新此页面升级缓存"));
  });
}
export async function readAsset(key: string): Promise<Entry | undefined> {
  try {
    const database = await db();
    return await new Promise((resolve, reject) => {
      const request = database.transaction("assets").objectStore("assets").get(key);
      request.onsuccess = () => resolve(request.result);
      request.onerror = () => reject(request.error);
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
export async function writeAsset(key: string, entry: Entry, strict = false): Promise<void> {
  if (entry.bytes.byteLength > cacheLimit) { if (strict) throw new Error("资源超过缓存容量"); return; }
  try {
    const database = await db();
    await new Promise<void>((resolve, reject) => {
      const tx = database.transaction(["assets", "sizes"], "readwrite");
      const store = tx.objectStore("assets");
      const sizes = tx.objectStore("sizes");
      const rows: { key: IDBValidKey; size: number; used: number }[] = [];
      const cursor = sizes.openCursor();
      cursor.onsuccess = () => {
        const row = cursor.result;
        if (row) {
          if (row.key !== key) rows.push({ key: row.key, size: row.value.size, used: row.value.used });
          row.continue();
          return;
        }
        let total = rows.reduce((sum, row) => sum + row.size, entry.bytes.byteLength);
        for (const row of rows.sort((a, b) => a.used - b.used)) {
          if (total <= cacheLimit) break;
          store.delete(row.key);
          sizes.delete(row.key);
          total -= row.size;
        }
        store.put(entry, key);
        sizes.put({ size: entry.bytes.byteLength, used: entry.used }, key);
      };
      tx.oncomplete = () => resolve();
      tx.onerror = tx.onabort = () => reject(tx.error);
    });
  } catch (error) { if (strict) throw error; /* Storage denial must not stop gameplay. */ }
}
