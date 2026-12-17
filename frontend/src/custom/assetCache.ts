// Content-addressed resources can survive changes to the seat route on plain HTTP.
export function assetKey(url: URL): string | null {
  const hash = /\/resources\/sha256\/([a-f0-9]{64})$/.exec(url.pathname)?.[1];
  if (hash) return `sha256/${hash}${url.search}`;
  if (/^\/(res|spines|bg|models)\//.test(url.pathname) && url.searchParams.has("b"))
    return url.pathname + url.search;
  return null;
}

type Entry = { bytes: ArrayBuffer; type: string; used: number };
const limit = 512 * 1024 * 1024;
let database: Promise<IDBDatabase> | undefined;
function db(): Promise<IDBDatabase> {
  return database ??= new Promise((resolve, reject) => {
    const open = indexedDB.open("couchcoop-assets", 1);
    open.onupgradeneeded = () => open.result.createObjectStore("assets");
    open.onsuccess = () => resolve(open.result);
    open.onerror = () => reject(open.error);
    open.onblocked = () => reject(new Error("Asset database blocked"));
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
export async function writeAsset(key: string, entry: Entry): Promise<void> {
  if (entry.bytes.byteLength > limit) return;
  try {
    const database = await db();
    await new Promise<void>((resolve, reject) => {
      const tx = database.transaction("assets", "readwrite");
      const store = tx.objectStore("assets");
      const rows: { key: IDBValidKey; size: number; used: number }[] = [];
      const cursor = store.openCursor();
      cursor.onsuccess = () => {
        const row = cursor.result;
        if (row) {
          if (row.key !== key) rows.push({ key: row.key, size: row.value.bytes.byteLength, used: row.value.used });
          row.continue();
          return;
        }
        let total = rows.reduce((sum, row) => sum + row.size, entry.bytes.byteLength);
        for (const row of rows.sort((a, b) => a.used - b.used)) {
          if (total <= limit) break;
          store.delete(row.key);
          total -= row.size;
        }
        store.put(entry, key);
      };
      tx.oncomplete = () => resolve();
      tx.onerror = tx.onabort = () => reject(tx.error);
    });
  } catch { /* Storage denial or a full disk must not stop gameplay. */ }
}
