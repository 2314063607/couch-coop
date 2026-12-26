import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
vi.mock("./assetCache", () => ({ cacheLimit: 5 * 1024 * 1024 * 1024, cacheLimitLabel: "5 GiB",
  getCacheLimit: () => 5 * 1024 * 1024 * 1024, refreshCacheLimit: vi.fn(async () => 5 * 1024 * 1024 * 1024),
  cacheStats: vi.fn(async () => ({ bytes: 0, count: 0 })),
  ensureAsset: vi.fn(async () => false), writeAsset: vi.fn(async () => {}), assetKey: vi.fn(() => "key") }));
import { cacheStats, ensureAsset, refreshCacheLimit, writeAsset } from "./assetCache";
import { PRECACHE_REQUEST_HEADER, PRECACHE_REQUEST_VALUE } from "./precacheRequest";
import {
  beginManualPrecache,
  endManualPrecache,
  loadCatalog,
  precache,
  PRECACHE_IDLE_TIMEOUT_MS,
  PRECACHE_REQUEST_TIMEOUT_MS,
  subscribeManualPrecache
} from "./precache";
describe("bulk resource cache", () => {
  const item = { url: "/custom/cache/res/hash?b=version", key: "key", bytes: 4 };
  beforeEach(() => {
    vi.clearAllMocks();
    vi.mocked(cacheStats).mockResolvedValue({ bytes: 0, count: 0 });
    vi.mocked(refreshCacheLimit).mockResolvedValue(5 * 1024 * 1024 * 1024);
    vi.mocked(ensureAsset).mockResolvedValue(false);
    vi.mocked(writeAsset).mockResolvedValue(undefined);
  });
  afterEach(() => { vi.useRealTimers(); vi.restoreAllMocks(); vi.unstubAllGlobals(); });
  function trackCacheWrites(): void {
    const stored = new Set<string>();
    vi.mocked(ensureAsset).mockImplementation(async key => stored.has(key));
    vi.mocked(writeAsset).mockImplementation(async key => { stored.add(key); });
  }
  it("loads the selected renderer catalog and rejects mixed resource paths", async () => {
    vi.stubGlobal("location", new URL("http://localhost/"));
    const stream = { ...item, url: "/custom/cache/stream/" + "a".repeat(64) };
    const fetcher = vi.fn(async () => Response.json({ scope: "host-cached-stream-resources", items: [stream], totalBytes: 4 }));
    vi.stubGlobal("fetch", fetcher);
    expect((await loadCatalog(undefined, "stream")).items).toEqual([stream]);
    expect(fetcher).toHaveBeenCalledWith("/custom/cache/catalog?renderer=stream", expect.anything());
    fetcher.mockResolvedValue(Response.json({ scope: "host-cached-stream-resources", items: [item] }));
    await expect(loadCatalog(undefined, "stream")).rejects.toThrow("无效");
    const modelIcon = { ...item, url: "/models/characters/IRONCLAD/icon?b=version" };
    fetcher.mockResolvedValue(Response.json({ scope: "host-cached-resources", items: [modelIcon], totalBytes: 4 }));
    expect((await loadCatalog(undefined, "classic")).items).toEqual([modelIcon]);
    const spineStill = { ...item, url: "/spines/scenes/x.tscn?node=Visuals&anim=attack&still=1&b=version" };
    fetcher.mockResolvedValue(Response.json({ scope: "host-cached-resources", items: [spineStill], totalBytes: 4 }));
    expect((await loadCatalog(undefined, "classic")).items).toEqual([spineStill]);
    fetcher.mockResolvedValue(Response.json({ scope: "host-cached-stream-resources", items: [modelIcon], totalBytes: 4 }));
    await expect(loadCatalog(undefined, "stream")).rejects.toThrow("无效");
    const coreUrl = "/app/render-stream/rs_gsw_wasm_client.js?build=afdc09b104c9";
    const core = { ...item, url: coreUrl };
    fetcher.mockResolvedValue(Response.json({ scope: "host-cached-resources", items: [core], totalBytes: 4 }));
    expect((await loadCatalog(undefined, "classic")).items).toEqual([core]);
    fetcher.mockResolvedValue(Response.json({ scope: "host-cached-stream-resources", items: [core], totalBytes: 4 }));
    expect((await loadCatalog(undefined, "stream")).items).toEqual([core]);
    const unbuilt = { ...item, url: "/app/render-stream/rs_gsw_wasm_client.js" };
    fetcher.mockResolvedValue(Response.json({ scope: "host-cached-stream-resources", items: [unbuilt], totalBytes: 4 }));
    await expect(loadCatalog(undefined, "stream")).rejects.toThrow("无效");
  });
  it("notifies manual gate subscribers only on the first begin and last end", () => {
    const listener = vi.fn();
    const unsubscribe = subscribeManualPrecache(listener);
    try {
      beginManualPrecache();
      beginManualPrecache();
      expect(listener).toHaveBeenCalledTimes(1);
      endManualPrecache();
      expect(listener).toHaveBeenCalledTimes(1);
      endManualPrecache();
      expect(listener).toHaveBeenCalledTimes(2);
      endManualPrecache();
      expect(listener).toHaveBeenCalledTimes(2);
    } finally {
      unsubscribe();
      endManualPrecache();
    }
  });
  it("rejects a stream resource with the wrong SHA-256 before caching it", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => new Response(new Uint8Array(4))));
    await expect(precache({ scope: "host-cached-stream-resources", items: [{ ...item, key: "sha256/" + "a".repeat(64) }], totalBytes: 4 },
      new AbortController().signal, vi.fn())).rejects.toThrow("校验失败");
    expect(writeAsset).not.toHaveBeenCalled();
  });
  it("isolates a stale or corrupt item for automatic prefetch while caching its healthy peer", async () => {
    trackCacheWrites();
    const fetcher = vi.fn(async (url: string) => url.includes("bad")
      ? new Response(new Uint8Array(3))
      : new Response(new Uint8Array(4)));
    vi.stubGlobal("fetch", fetcher);
    const bad = { ...item, key: "bad", url: "/custom/cache/res/bad?b=version", bytes: 4 };
    const good = { ...item, key: "good", url: "/custom/cache/res/good?b=version", bytes: 4 };
    const plan = await precache({ scope: "host-cached-resources", items: [bad, good], totalBytes: 8 },
      new AbortController().signal, vi.fn(), { pin: false, isolateInvalid: true });
    expect(plan).toMatchObject({ items: 1, partial: true });
    expect(vi.mocked(writeAsset).mock.calls.map(call => call[0])).toEqual(["good"]);
  });
  it("does not isolate a server error even when automatic prefetch enables isolateInvalid", async () => {
    const fetcher = vi.fn(async (url: string) => url.includes("bad")
      ? new Response("failed", { status: 500 })
      : new Response(new Uint8Array(4)));
    vi.stubGlobal("fetch", fetcher);
    const bad = { ...item, key: "bad", url: "/custom/cache/res/bad?b=version", bytes: 4 };
    const good = { ...item, key: "good", url: "/custom/cache/res/good?b=version", bytes: 4 };
    await expect(precache({ scope: "host-cached-resources", items: [bad, good], totalBytes: 8 },
      new AbortController().signal, vi.fn(), { pin: false, isolateInvalid: true })).rejects.toThrow("500");
  });
  it("skips cached resources on a repeat download", async () => {
    vi.mocked(ensureAsset).mockResolvedValue(true);
    const fetcher = vi.fn(); vi.stubGlobal("fetch", fetcher);
    const progress = vi.fn();
    await precache({ scope: "host-cached-resources", items: [item], totalBytes: 4 }, new AbortController().signal, progress);
    expect(fetcher).not.toHaveBeenCalled();
    expect(writeAsset).not.toHaveBeenCalled();
    expect(ensureAsset).toHaveBeenCalledWith("key", { pin: true });
    expect(ensureAsset).toHaveBeenCalledWith("key", { pin: true, touch: false });
    expect(progress).toHaveBeenCalledWith(1, 4);
  });
  it("marks every catalog download as precache-owned", async () => {
    trackCacheWrites();
    const fetcher = vi.fn(async (_url: RequestInfo | URL, _init?: RequestInit) => new Response(new Uint8Array(4)));
    vi.stubGlobal("fetch", fetcher);
    await precache({ scope: "host-cached-resources", items: [item], totalBytes: 4 },
      new AbortController().signal, vi.fn());
    expect(fetcher).toHaveBeenCalledTimes(1);
    expect(new Headers(fetcher.mock.calls[0]?.[1]?.headers).get(PRECACHE_REQUEST_HEADER))
      .toBe(PRECACHE_REQUEST_VALUE);
  });
  it("does not call an evicted or failed write a completed pack", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => new Response(new Uint8Array(4))));
    await expect(precache({ scope: "host-cached-resources", items: [item], totalBytes: 4 }, new AbortController().signal, vi.fn()))
      .rejects.toThrow("部分缓存未能保留");
    expect(writeAsset).toHaveBeenCalledWith("key", expect.objectContaining({ bytes: expect.any(ArrayBuffer) }), true, true, 5 * 1024 ** 3);
  });
  it("keeps the catalog prefix that fits and reports a partial plan", async () => {
    vi.mocked(ensureAsset).mockResolvedValue(true);
    const fetcher = vi.fn(); vi.stubGlobal("fetch", fetcher);
    const first = { ...item, key: "first", bytes: 5_000_000_000 };
    const second = { ...item, key: "second", bytes: 1_000_000_000 };
    const onPlan = vi.fn();
    const plan = await precache({ scope: "host-cached-resources", items: [first, second], totalBytes: 6_000_000_000 },
      new AbortController().signal, vi.fn(), { onPlan });
    expect(plan).toEqual({ items: 1, bytes: 5_000_000_000, totalItems: 2, totalBytes: 6_000_000_000, partial: true });
    expect(onPlan).toHaveBeenCalledWith(plan);
    expect(ensureAsset).toHaveBeenCalledTimes(2);
    expect(ensureAsset).toHaveBeenCalledWith("first", { pin: true });
    expect(ensureAsset).not.toHaveBeenCalledWith("second", expect.anything());
    expect(fetcher).not.toHaveBeenCalled();
  });
  it("skips an oversized item to keep fitting smaller items and tolerates evicted 404 items", async () => {
    trackCacheWrites();
    const fetcher = vi.fn(async (url: string) => url.includes("gone")
      ? new Response("missing", { status: 404 })
      : new Response(new Uint8Array(4)));
    vi.stubGlobal("fetch", fetcher);
    const big = { ...item, key: "big", url: "/custom/cache/res/big?b=version", bytes: 6_000_000_000 };
    const small = { ...item, key: "small", url: "/custom/cache/res/small?b=version", bytes: 4 };
    const gone = { ...item, key: "gone", url: "/custom/cache/res/gone?b=version", bytes: 4 };
    const plan = await precache({ scope: "host-cached-resources", items: [big, small, gone], totalBytes: big.bytes + 8 },
      new AbortController().signal, vi.fn(), { pin: false });
    expect(plan.items).toBe(1);
    expect(plan.partial).toBe(true);
    expect(writeAsset).toHaveBeenCalledWith("small", expect.anything(), true, false, 5 * 1024 ** 3);
  });
  it("refuses a single resource larger than the cache limit", async () => {
    const fetcher = vi.fn(); vi.stubGlobal("fetch", fetcher);
    await expect(precache({ scope: "host-cached-resources", items: [{ ...item, bytes: 5_368_709_121 }], totalBytes: 5_368_709_121 },
      new AbortController().signal, vi.fn())).rejects.toThrow("超过 5 GiB");
    expect(fetcher).not.toHaveBeenCalled();
  });
  it("counts reclaimable cache bytes when checking the browser storage estimate", async () => {
    trackCacheWrites();
    vi.mocked(cacheStats).mockResolvedValue({ bytes: 2_000_000_000, count: 10 });
    vi.stubGlobal("navigator", { storage: { estimate: vi.fn(async () => ({ quota: 2_000_000_050, usage: 2_000_000_000 })) } });
    vi.stubGlobal("fetch", vi.fn(async () => new Response(new Uint8Array(100))));
    await expect(precache({ scope: "host-cached-resources", items: [{ ...item, bytes: 100 }], totalBytes: 100 },
      new AbortController().signal, vi.fn())).resolves.toMatchObject({ items: 1, bytes: 100, partial: false });
    expect(refreshCacheLimit).toHaveBeenCalled();
  });
  it("honors cancellation before downloading", async () => {
    const stop = new AbortController(); stop.abort();
    await expect(precache({ scope: "host-cached-resources", items: [item], totalBytes: 4 }, stop.signal, vi.fn())).rejects.toThrow();
  });
  it("retries transient network failures twice with jittered backoff", async () => {
    vi.useFakeTimers();
    vi.spyOn(Math, "random").mockReturnValue(0);
    trackCacheWrites();
    const fetcher = vi.fn()
      .mockRejectedValueOnce(new TypeError("network dropped"))
      .mockRejectedValueOnce(new TypeError("network dropped"))
      .mockResolvedValueOnce(new Response(new Uint8Array(4)));
    vi.stubGlobal("fetch", fetcher);

    const run = precache({ scope: "host-cached-resources", items: [item], totalBytes: 4 }, new AbortController().signal, vi.fn());
    const completion = expect(run).resolves.toMatchObject({ items: 1, bytes: 4, partial: false });
    await vi.runAllTimersAsync();
    await completion;
    expect(fetcher).toHaveBeenCalledTimes(3);
  });
  it("times out a stalled response after the idle window and recovers on retry", async () => {
    vi.useFakeTimers();
    vi.spyOn(Math, "random").mockReturnValue(0);
    trackCacheWrites();
    let calls = 0;
    const fetcher = vi.fn((_url: RequestInfo | URL, init?: RequestInit) => {
      calls++;
      if (calls === 1) {
        return new Promise<Response>((_resolve, reject) => {
          init?.signal?.addEventListener("abort", () => reject(init.signal?.reason), { once: true });
        });
      }
      return Promise.resolve(new Response(new Uint8Array(4)));
    });
    vi.stubGlobal("fetch", fetcher);

    const run = precache({ scope: "host-cached-resources", items: [item], totalBytes: 4 }, new AbortController().signal, vi.fn());
    const completion = expect(run).resolves.toMatchObject({ items: 1, bytes: 4, partial: false });
    await vi.advanceTimersByTimeAsync(PRECACHE_IDLE_TIMEOUT_MS);
    await vi.runAllTimersAsync();
    await completion;
    expect(fetcher).toHaveBeenCalledTimes(2);
  });
  it("resets the idle timeout whenever a streaming response delivers bytes", async () => {
    vi.useFakeTimers();
    trackCacheWrites();
    let streamController!: ReadableStreamDefaultController<Uint8Array>;
    const stream = new ReadableStream<Uint8Array>({ start(controller) { streamController = controller; } });
    const fetcher = vi.fn(async () => new Response(stream));
    vi.stubGlobal("fetch", fetcher);

    const run = precache({ scope: "host-cached-resources", items: [item], totalBytes: 4 }, new AbortController().signal, vi.fn());
    const completion = expect(run).resolves.toMatchObject({ items: 1, bytes: 4, partial: false });
    for (let index = 0; index < 4; index++) {
      await vi.advanceTimersByTimeAsync(10_000);
      streamController.enqueue(new Uint8Array([index]));
      await vi.advanceTimersByTimeAsync(0);
    }
    streamController.close();

    await completion;
    expect(fetcher).toHaveBeenCalledTimes(1);
  });
  it("falls back to arrayBuffer with timeout protection when no body reader is available", async () => {
    vi.useFakeTimers();
    vi.spyOn(Math, "random").mockReturnValue(0);
    trackCacheWrites();
    const arrayBuffer = vi.fn(() => new Promise<ArrayBuffer>(() => {}));
    const fallbackResponse = {
      ok: true,
      status: 200,
      headers: new Headers(),
      body: null,
      arrayBuffer
    } as unknown as Response;
    const fetcher = vi.fn()
      .mockResolvedValueOnce(fallbackResponse)
      .mockResolvedValueOnce(new Response(new Uint8Array(4)));
    vi.stubGlobal("fetch", fetcher);

    const run = precache({ scope: "host-cached-resources", items: [item], totalBytes: 4 }, new AbortController().signal, vi.fn());
    const completion = expect(run).resolves.toMatchObject({ items: 1, bytes: 4, partial: false });
    await vi.advanceTimersByTimeAsync(PRECACHE_REQUEST_TIMEOUT_MS);
    await vi.runAllTimersAsync();
    await completion;

    expect(arrayBuffer).toHaveBeenCalledTimes(1);
    expect(fetcher).toHaveBeenCalledTimes(2);
  });
  it("downloads uncached resources with bounded concurrency and monotonic progress", async () => {
    trackCacheWrites();
    const items = Array.from({ length: 5 }, (_, index) => ({
      url: `/custom/cache/res/${index}?b=version`,
      key: `key-${index}`,
      bytes: 4
    }));
    const pending: Array<() => void> = [];
    let active = 0, maxActive = 0;
    const fetcher = vi.fn(() => new Promise<Response>(resolve => {
      active++;
      maxActive = Math.max(maxActive, active);
      pending.push(() => {
        active--;
        resolve(new Response(new Uint8Array(4)));
      });
    }));
    vi.stubGlobal("fetch", fetcher);
    const progress = vi.fn();

    const run = precache({ scope: "host-cached-resources", items, totalBytes: 20 }, new AbortController().signal, progress);
    await vi.waitFor(() => expect(fetcher).toHaveBeenCalledTimes(2));
    expect(maxActive).toBe(2);
    for (let completed = 0; completed < items.length; completed++) {
      await vi.waitFor(() => expect(pending.length).toBeGreaterThan(0));
      pending.shift()!();
    }
    await expect(run).resolves.toMatchObject({ items: 5, bytes: 20, partial: false });

    expect(maxActive).toBe(2);
    expect(ensureAsset).toHaveBeenCalledWith("key-0", { pin: true });
    expect(ensureAsset).toHaveBeenCalledWith("key-0", { pin: true, touch: false });
    expect(progress).toHaveBeenCalledTimes(6);
    expect(progress.mock.calls[0]).toEqual([0, 0]);
    expect(progress.mock.calls.at(-1)).toEqual([5, 20]);
    for (let index = 1; index < progress.mock.calls.length; index++) {
      expect(progress.mock.calls[index][0]).toBeGreaterThan(progress.mock.calls[index - 1][0]);
    }
  });
});
