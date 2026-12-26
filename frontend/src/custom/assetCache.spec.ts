import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createHash } from "node:crypto";
import { IDBFactory } from "fake-indexeddb";

let cache: typeof import("./assetCache");

beforeEach(async () => {
  vi.resetModules();
  vi.stubGlobal("indexedDB", new IDBFactory());
  cache = await import("./assetCache");
});
afterEach(() => { vi.unstubAllGlobals(); });

function resource(size: number, used: number): { bytes: ArrayBuffer; type: string; used: number } {
  return { bytes: new Uint8Array(size).buffer, type: "application/octet-stream", used };
}

function openAtVersion(factory: IDBFactory, version: number): Promise<IDBDatabase> {
  return new Promise((resolve, reject) => {
    const request = factory.open("couchcoop-assets", version);
    request.onsuccess = () => resolve(request.result);
    request.onerror = () => reject(request.error);
  });
}

function deleteDatabase(factory: IDBFactory): Promise<void> {
  return new Promise((resolve, reject) => {
    const request = factory.deleteDatabase("couchcoop-assets");
    request.onsuccess = () => resolve();
    request.onerror = () => reject(request.error);
  });
}

describe("persistent resource keys", () => {
  const hash = "a".repeat(64);
  it("reuses identical content across seat routes", () => {
    expect(cache.assetKey(new URL(`http://host/render-stream/first/resources/sha256/${hash}`)))
      .toBe(cache.assetKey(new URL(`http://host/render-stream/second/resources/sha256/${hash}`)));
  });
  it("keeps representations and asset versions separate", () => {
    expect(cache.assetKey(new URL(`http://host/resources/sha256/${hash}?format=basis`)))
      .not.toBe(cache.assetKey(new URL(`http://host/resources/sha256/${hash}`)));
    expect(cache.assetKey(new URL("http://host/res/art?b=one")))
      .not.toBe(cache.assetKey(new URL("http://host/res/art?b=two")));
  });
  it("excludes session state and unversioned assets", () => {
    expect(cache.assetKey(new URL("http://host/session"))).toBeNull();
    expect(cache.assetKey(new URL("http://host/res/art"))).toBeNull();
  });
  it("matches a bulk catalog entry to the original classic URL", () => {
    const hash = createHash("sha256").update("res://images/图片.png|format=png").digest("hex");
    expect(cache.assetKey(new URL("http://host/res/images/%E5%9B%BE%E7%89%87.png?format=png&b=version")))
      .toBe(cache.assetKey(new URL(`http://host/custom/cache/res/${hash}?b=version`)));
  });
  it("separates fmt variants without changing bulk catalog matching", () => {
    const hash = createHash("sha256").update("res://images/art.png").digest("hex");
    const bulk = cache.assetKey(new URL(`http://host/custom/cache/res/${hash}?b=version`));
    const raw = cache.assetKey(new URL("http://host/res/images/art.png?b=version"));
    const astc = cache.assetKey(new URL("http://host/res/images/art.png?b=version&fmt=astc"));
    const png = cache.assetKey(new URL("http://host/res/images/art.png?b=version&format=png"));
    const pngAstc = cache.assetKey(new URL("http://host/res/images/art.png?b=version&format=png&fmt=astc"));

    expect(raw).toBe(bulk);
    expect(astc).not.toBe(bulk);
    expect(pngAstc).not.toBe(png);
  });
  it("canonicalizes query order and recognizes build-qualified core resources", () => {
    expect(cache.assetKey(new URL("http://host/spines/a.tscn?anim=idle&b=v1")))
      .toBe(cache.assetKey(new URL("http://host/spines/a.tscn?b=v1&anim=idle")));
    expect(cache.assetKey(new URL("http://host/spines/scenes/creature_visuals/ironclad.tscn?node=Visuals&anim=attack&still=1&b=test-version")))
      .toBe("/spines/scenes/creature_visuals/ironclad.tscn?anim=attack&b=test-version&node=Visuals&still=1");
    expect(cache.assetKey(new URL("http://host/spines/scenes/x.tscn?node=Visuals&anim=hurt&mat=a0c26fecf2008375&still=1&b=test-version")))
      .toBe("/spines/scenes/x.tscn?anim=hurt&b=test-version&mat=a0c26fecf2008375&node=Visuals&still=1");
    expect(cache.assetKey(new URL("http://host/app/render-stream/rs_gsw_wasm_bg.wasm?build=t1")))
      .toBe(cache.assetKey(new URL("http://host/app/render-stream/rs_gsw_wasm_bg.wasm?build=t1")));
    expect(cache.assetKey(new URL("http://host/app/render-stream/rs_gsw_wasm_bg.wasm"))).toBeNull();
  });
  it("continues when storage is unavailable", async () => {
    vi.resetModules();
    vi.stubGlobal("indexedDB", undefined);
    const unavailable = await import("./assetCache");
    expect(await unavailable.readAsset("missing")).toBeUndefined();
  });
});

describe("cache retention", () => {
  it("starts at a conservative 5 GiB ceiling and adjusts to the browser quota", async () => {
    expect(cache.getCacheLimit()).toBe(5 * 1024 * 1024 * 1024);
    vi.stubGlobal("navigator", { storage: { estimate: vi.fn(async () => ({ quota: 10 * 1024 ** 3, usage: 0 })) } });
    expect(await cache.refreshCacheLimit()).toBe(8 * 1024 ** 3);
    expect(cache.getCacheLimit()).toBe(8 * 1024 ** 3);
    expect(cache.cacheLimitLabel).toBe("8 GiB");
    vi.mocked(navigator.storage).estimate.mockResolvedValue({ quota: 6 * 1024 ** 3, usage: 0 });
    expect(await cache.refreshCacheLimit()).toBe(5.5 * 1024 ** 3);
    vi.mocked(navigator.storage).estimate.mockResolvedValue({ quota: 2 * 1024 ** 3, usage: 0 });
    expect(await cache.refreshCacheLimit()).toBe(5 * 1024 ** 3);
    vi.stubGlobal("navigator", {});
    expect(await cache.refreshCacheLimit()).toBe(5 * 1024 ** 3);
    expect(cache.cacheLimitLabel).toBe("5 GiB");
  });

  it("migrates a version-2 cache and reports its totals", async () => {
    const factory = new IDBFactory();
    vi.stubGlobal("indexedDB", factory);
    vi.resetModules();
    const legacy = await new Promise<IDBDatabase>((resolve, reject) => {
      const request = factory.open("couchcoop-assets", 2);
      request.onupgradeneeded = () => {
        const assets = request.result.createObjectStore("assets");
        const sizes = request.result.createObjectStore("sizes");
        assets.put({ bytes: new Uint8Array(4).buffer, type: "x", used: 1 }, "legacy-key");
        sizes.put({ size: 4, used: 1, pinned: false }, "legacy-key");
      };
      request.onsuccess = () => resolve(request.result);
      request.onerror = () => reject(request.error);
    });
    legacy.close();
    cache = await import("./assetCache");
    expect(await cache.cacheStats()).toEqual({ bytes: 4, count: 1 });
    expect(await cache.readAsset("legacy-key")).toBeDefined();
  });

  it("refreshes recency on a cache hit so a read resource is not treated as oldest", async () => {
    await cache.writeAsset("old", resource(6, 1), false, false, 12);
    await cache.writeAsset("keep", resource(6, 2), false, false, 12);
    expect(await cache.readAsset("old")).toBeDefined();
    await cache.writeAsset("fresh", resource(6, 3), false, false, 12);
    expect(await cache.readAsset("old")).toBeDefined();
    expect(await cache.readAsset("keep")).toBeUndefined();
    expect(await cache.readAsset("fresh")).toBeDefined();
  });

  it("keeps explicitly predownloaded resources when gameplay fills the cache", async () => {
    await cache.writeAsset("preload", resource(6, 1), true, true, 12);
    await cache.writeAsset("game-1", resource(6, 2), false, false, 12);
    await cache.writeAsset("game-2", resource(6, 3), false, false, 12);
    expect(await cache.readAsset("preload")).toBeDefined();
    expect(await cache.readAsset("game-1")).toBeUndefined();
    expect(await cache.readAsset("game-2")).toBeDefined();
  });

  it("declines automatic writes rather than evicting pinned resources", async () => {
    await cache.writeAsset("preload", resource(10, 1), true, true, 16);
    expect(await cache.readAsset("preload")).toBeDefined();
    await cache.writeAsset("game", resource(10, 2), false, false, 16);
    expect(await cache.readAsset("preload")).toBeDefined();
    expect(await cache.readAsset("game")).toBeUndefined();
  });

  it("pins an existing entry when readAsset requests pin with touch:false", async () => {
    await cache.writeAsset("old", resource(4, 1), true, false, 8);
    expect(await cache.readAsset("old", { pin: true, touch: false })).toBeDefined();
    // The entry is now pinned: an unpinned gameplay write must not evict it.
    await cache.writeAsset("game", resource(6, 2), false, false, 8);
    expect(await cache.readAsset("old")).toBeDefined();
    expect(await cache.readAsset("game")).toBeUndefined();
  });

  it("reports present keys from one bulk metadata read and treats empty requests as empty", async () => {
    await cache.writeAsset("a", resource(4, 1));
    await cache.writeAsset("b", resource(4, 2));
    expect(await cache.existingAssetKeys(["a", "missing", "b", "a"])).toEqual(new Set(["a", "b"]));
    expect(await cache.existingAssetKeys([])).toEqual(new Set());
  });

  it("treats an unavailable bulk metadata read as no cached keys", async () => {
    vi.resetModules();
    vi.stubGlobal("indexedDB", undefined);
    const unavailable = await import("./assetCache");
    expect(await unavailable.existingAssetKeys(["a", "b"])).toEqual(new Set());
  });

  it("lets a later predownload replace an older pinned resource when capacity requires it", async () => {
    await cache.writeAsset("old-pack", resource(10, 1), true, true, 16);
    await cache.writeAsset("new-pack", resource(8, 2), true, true, 16);
    expect(await cache.readAsset("old-pack")).toBeUndefined();
    expect(await cache.readAsset("new-pack")).toBeDefined();
  });

  it("clears the entire resource database and can cache again afterwards", async () => {
    await cache.writeAsset("preload", resource(6, 1), true, true);
    await cache.writeAsset("game", resource(4, 2));
    expect(await cache.cacheStats()).toEqual({ bytes: 10, count: 2 });
    await cache.clearAssetCache();
    expect(await cache.cacheStats()).toEqual({ bytes: 0, count: 0 });
    expect(await cache.readAsset("preload")).toBeUndefined();
    await cache.writeAsset("after-clear", resource(3, 3));
    expect(await cache.cacheStats()).toEqual({ bytes: 3, count: 1 });
  });

  it("keys hashed /app/ static assets and prunes only stale versioned entries", async () => {
    expect(cache.assetKey(new URL("http://host/app/rust_prototype_bg-AbCd1234.wasm")))
      .toBe("/app/rust_prototype_bg-AbCd1234.wasm");
    expect(cache.assetKey(new URL("http://host/app/index.html"))).toBeNull();

    await cache.writeAsset("legacy/v1/res/aaa", resource(5, 1), true, true);
    await cache.writeAsset("legacy/v2/res/bbb", resource(6, 2), true, true);
    await cache.writeAsset("/spines/hero.json?b=v1", resource(4, 3));
    await cache.writeAsset("/spines/hero.json?b=v2", resource(4, 4));
    await cache.writeAsset("/bg/forest.png?b=v1", resource(3, 5));
    await cache.writeAsset("/bg/forest.png?b=v2", resource(3, 6));
    await cache.writeAsset("/models/hero.glb?b=v1", resource(7, 7));
    await cache.writeAsset("/models/hero.glb?b=v2", resource(7, 8));
    await cache.writeAsset("sha256/" + "a".repeat(64), resource(8, 9), true, true);
    await cache.writeAsset("/app/rust_prototype_bg-AbCd1234.wasm", resource(7, 10));

    const removed = await cache.pruneStaleVersionAssets("v2");
    expect(removed).toBe(4);
    expect(await cache.readAsset("legacy/v1/res/aaa")).toBeUndefined();
    expect(await cache.readAsset("/spines/hero.json?b=v1")).toBeUndefined();
    expect(await cache.readAsset("/bg/forest.png?b=v1")).toBeUndefined();
    expect(await cache.readAsset("/models/hero.glb?b=v1")).toBeUndefined();
    expect(await cache.readAsset("legacy/v2/res/bbb")).toBeDefined();
    expect(await cache.readAsset("/spines/hero.json?b=v2")).toBeDefined();
    expect(await cache.readAsset("/bg/forest.png?b=v2")).toBeDefined();
    expect(await cache.readAsset("/models/hero.glb?b=v2")).toBeDefined();
    expect(await cache.readAsset("sha256/" + "a".repeat(64))).toBeDefined();
    expect(await cache.readAsset("/app/rust_prototype_bg-AbCd1234.wasm")).toBeDefined();
  });
});

describe("version pruning", () => {
  it("returns zero when IndexedDB is unavailable", async () => {
    vi.stubGlobal("indexedDB", undefined);
    await expect(cache.pruneStaleVersionAssets("v2")).resolves.toBe(0);
  });

  it("rejects an IndexedDB open failure and recovers on retry", async () => {
    const factory = new IDBFactory();
    vi.stubGlobal("indexedDB", factory);
    const newer = await openAtVersion(factory, 4);
    newer.close();

    await expect(cache.pruneStaleVersionAssets("v2")).rejects.toMatchObject({ name: "VersionError" });
    await deleteDatabase(factory);
    await expect(cache.pruneStaleVersionAssets("v2")).resolves.toBe(0);
  });

  it("rejects a transaction failure and recovers on retry", async () => {
    const factory = new IDBFactory();
    const realOpen = factory.open.bind(factory);
    let opened: IDBDatabase | undefined;
    const tracked = {
      open(name: string, version?: number) {
        const request = realOpen(name, version);
        request.addEventListener("success", () => { opened = request.result; });
        return request;
      }
    } as unknown as IDBFactory;
    vi.stubGlobal("indexedDB", tracked);

    await cache.writeAsset("legacy/v1/res/old", resource(4, 1), true, true);
    expect(opened).toBeDefined();
    opened!.close();

    await expect(cache.pruneStaleVersionAssets("v2")).rejects.toMatchObject({ name: "InvalidStateError" });
    await expect(cache.pruneStaleVersionAssets("v2")).resolves.toBe(1);
    expect(await cache.readAsset("legacy/v1/res/old")).toBeUndefined();
  });

  it("keeps legacy entries whose complete token contains URL-significant characters", async () => {
    const token = "release/2026?fmt=astc&x=%23";
    const current = cache.assetKey(new URL(`http://host/res/images/art.png?b=${encodeURIComponent(token)}`))!;
    const stale = cache.assetKey(new URL("http://host/res/images/art.png?b=old"))!;
    await cache.writeAsset(current, resource(4, 1), true, true);
    await cache.writeAsset(stale, resource(4, 2), true, true);

    await expect(cache.pruneStaleVersionAssets("")).resolves.toBe(0);
    expect(await cache.readAsset(current)).toBeDefined();
    expect(await cache.readAsset(stale)).toBeDefined();

    await expect(cache.pruneStaleVersionAssets(token)).resolves.toBe(1);
    expect(await cache.readAsset(current)).toBeDefined();
    expect(await cache.readAsset(stale)).toBeUndefined();
  });
});

describe("browser storage persistence", () => {
  it("reports when the page cannot use the persistent storage API", async () => {
    vi.stubGlobal("navigator", {});
    expect(await cache.cachePersistenceState()).toBe("unavailable");
    expect(await cache.requestCachePersistence()).toBe("unavailable");
  });

  it("requests persistent storage and reports a best-effort result honestly", async () => {
    const persist = vi.fn(async () => false);
    vi.stubGlobal("navigator", { storage: { persisted: vi.fn(async () => false), persist } });
    expect(await cache.cachePersistenceState()).toBe("best-effort");
    expect(await cache.requestCachePersistence()).toBe("best-effort");
    expect(persist).toHaveBeenCalledOnce();
  });

  it("reports when the browser grants persistent storage", async () => {
    vi.stubGlobal("navigator", { storage: { persisted: vi.fn(async () => true), persist: vi.fn(async () => true) } });
    expect(await cache.cachePersistenceState()).toBe("persistent");
    expect(await cache.requestCachePersistence()).toBe("persistent");
  });
});
