import { assetKey, cacheLimit, cacheStats, readAsset, writeAsset } from "./assetCache";
import { sha256Hex } from "../../../../godot-scenewire/render-stream/scripts/lib/sha256";

export type CatalogItem = { url: string; key: string; bytes: number };
export type Catalog = { scope: string; items: CatalogItem[]; totalBytes: number };
export type CacheRenderer = "classic" | "stream";
export async function loadCatalog(signal?: AbortSignal, renderer: CacheRenderer = "classic"): Promise<Catalog> {
  const response = await fetch(`/custom/cache/catalog${renderer === "stream" ? "?renderer=stream" : ""}`, { cache: "no-store", signal });
  if (!response.ok) throw new Error("主机尚未启用资源目录，请安装新版主机 Mod 后重启游戏");
  const value = await response.json() as Catalog;
  if (value.scope !== (renderer === "stream" ? "host-cached-stream-resources" : "host-cached-resources") || !Array.isArray(value.items)) throw new Error("主机资源目录不可用");
  const seen = new Set<string>();
  const items = value.items.filter(item => {
    const url = new URL(item.url, location.href);
    if (url.origin !== location.origin || !url.pathname.startsWith(renderer === "stream" ? "/custom/cache/stream/" : "/custom/cache/res/")
      || assetKey(url) !== item.key || !Number.isSafeInteger(item.bytes) || item.bytes < 0) throw new Error("主机资源目录无效");
    if (seen.has(item.key)) return false;
    seen.add(item.key); return true;
  });
  return { ...value, items, totalBytes: items.reduce((sum, item) => sum + item.bytes, 0) };
}
export async function precache(catalog: Catalog, signal: AbortSignal,
  progress: (done: number, bytes: number) => void): Promise<void> {
  if (catalog.totalBytes > cacheLimit) throw new Error("这份资源目录超过 2 GiB 缓存上限，无法完整保留");
  await cacheStats(); // Storage must actually be available before starting a download.
  let missingBytes = 0;
  for (const item of catalog.items) {
    signal.throwIfAborted();
    if (!await readAsset(item.key)) missingBytes += item.bytes;
  }
  if (navigator.storage?.estimate) {
    const estimate = await navigator.storage.estimate();
    if (estimate.quota !== undefined && estimate.usage !== undefined
      && missingBytes > Math.max(0, estimate.quota - estimate.usage)) throw new Error("浏览器剩余存储不足，请腾出空间后再下载");
  }
  let done = 0, bytes = 0;
  for (const item of catalog.items) {
    signal.throwIfAborted();
    if (!await readAsset(item.key)) {
      const response = await fetch(item.url, { signal });
      if (!response.ok) throw new Error(`资源下载失败（${response.status}），可再次点击继续`);
      const body = await response.arrayBuffer();
      if (body.byteLength !== item.bytes) throw new Error("主机资源已变化，请刷新资源目录");
      if (item.key.startsWith("sha256/") && sha256Hex(new Uint8Array(body)) !== item.key.slice(7))
        throw new Error("新渲染器资源校验失败，请重新下载");
      await writeAsset(item.key, { bytes: body, type: response.headers.get("Content-Type") ?? "application/octet-stream", used: Date.now() }, true);
    }
    bytes += item.bytes; progress(++done, bytes);
  }
  for (const item of catalog.items) {
    signal.throwIfAborted();
    if (!await readAsset(item.key)) throw new Error("部分缓存未能保留，请检查浏览器空间后重试");
  }
}
