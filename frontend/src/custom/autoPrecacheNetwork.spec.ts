import { createHash } from "node:crypto";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { IDBFactory } from "fake-indexeddb";

import { installAutoPrecache } from "./autoPrecache";
import { assetKey, clearAssetCache, readAsset } from "./assetCache";
import { installNetwork } from "./network";
import { precache, type CacheRenderer, type Catalog, type CatalogItem } from "./precache";

const iconUrl = "http://localhost/models/characters/IRONCLAD/icon?b=v1";
const streamBytes = new Uint8Array([1, 2, 3, 4]);
const streamHash = createHash("sha256").update(streamBytes).digest("hex");
const streamUrl = `http://localhost/custom/cache/stream/${streamHash}`;

const items: CatalogItem[] = [
  { url: iconUrl, key: assetKey(new URL(iconUrl))!, bytes: 4 },
  { url: streamUrl, key: assetKey(new URL(streamUrl))!, bytes: streamBytes.byteLength }
];

function catalogFor(renderer: CacheRenderer): Catalog {
  const selected = renderer === "stream" ? items.filter(item => item.url === streamUrl)
    : items.filter(item => item.url === iconUrl);
  return {
    scope: renderer === "stream" ? "host-cached-stream-resources" : "host-cached-resources",
    items: selected,
    totalBytes: selected.reduce((sum, item) => sum + item.bytes, 0)
  };
}

const originalFetch = globalThis.fetch;
const originalWebSocket = globalThis.WebSocket;
const indexedDBFactory = new IDBFactory();

describe("auto precache through the real network wrapper", () => {
  let stopAuto: (() => void) | undefined;

  beforeEach(async () => {
    vi.stubGlobal("indexedDB", indexedDBFactory);
    await clearAssetCache();
    Object.defineProperty(document, "hidden", { configurable: true, value: false });
  });

  afterEach(() => {
    stopAuto?.();
    stopAuto = undefined;
    globalThis.fetch = originalFetch;
    globalThis.WebSocket = originalWebSocket;
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  });

  it("downloads a model icon and then a stream item without aborting its own batch", async () => {
    const nativeFetch = vi.fn(async (request: Request | URL | string) => {
      const url = new URL(typeof request === "string" ? request : request instanceof URL ? request.href : request.url);
      if (url.href === iconUrl) return new Response(new Uint8Array([9, 8, 7, 6]), { status: 200 });
      if (url.href === streamUrl) return new Response(streamBytes, { status: 200 });
      return new Response("missing", { status: 404 });
    });
    vi.stubGlobal("fetch", nativeFetch as unknown as typeof fetch);
    installNetwork(vi.fn());

    let aborted = false;
    const realPrecache = precache;
    const precacheSpy = vi.fn((catalog: Catalog, signal: AbortSignal,
      progress: (done: number, bytes: number) => void) => {
      signal.addEventListener("abort", () => { aborted = true; }, { once: true });
      return realPrecache(catalog, signal, progress, { pin: false });
    });
    stopAuto = installAutoPrecache({
      loadCatalog: async (_signal, renderer = "classic") => catalogFor(renderer),
      precache: precacheSpy as unknown as typeof precache,
      quietMs: 5,
      postAbortQuietMs: 20
    });

    await vi.waitFor(async () => {
      expect(await readAsset(items[0]!.key)).toBeDefined();
      expect(await readAsset(items[1]!.key)).toBeDefined();
    }, { timeout: 4_000, interval: 20 });
    expect(aborted).toBe(false);
    expect(precacheSpy).toHaveBeenCalledTimes(1);
  });

  it("does not leave a wrong-hash stream response cached before precache rejects it", async () => {
    const corrupted = new Uint8Array([5, 6, 7, 8]);
    const nativeFetch = vi.fn(async () => new Response(corrupted, { status: 200 }));
    vi.stubGlobal("fetch", nativeFetch as unknown as typeof fetch);
    installNetwork(vi.fn());

    await expect(precache(catalogFor("stream"), new AbortController().signal, vi.fn(), { pin: false }))
      .rejects.toThrow("校验失败");
    // Give any fire-and-forget clone write a chance to land; a correct precache-owned request has none.
    await new Promise(resolve => setTimeout(resolve, 50));
    expect(await readAsset(items[1]!.key)).toBeUndefined();
  });
});
