import { beforeEach, describe, expect, it, vi } from "vitest";
vi.mock("./assetCache", () => ({ cacheLimit: 2147483648, cacheStats: vi.fn(async () => ({ bytes: 0, count: 0 })),
  readAsset: vi.fn(async () => undefined), writeAsset: vi.fn(async () => {}), assetKey: vi.fn(() => "key") }));
import { readAsset, writeAsset } from "./assetCache";
import { loadCatalog, precache } from "./precache";
describe("bulk resource cache", () => {
  const item = { url: "/custom/cache/res/hash?b=version", key: "key", bytes: 4 };
  beforeEach(() => { vi.clearAllMocks(); vi.mocked(readAsset).mockResolvedValue(undefined); });
  it("loads the selected renderer catalog and rejects mixed resource paths", async () => {
    vi.stubGlobal("location", new URL("http://localhost/"));
    const stream = { ...item, url: "/custom/cache/stream/" + "a".repeat(64) };
    const fetcher = vi.fn(async () => Response.json({ scope: "host-cached-stream-resources", items: [stream], totalBytes: 4 }));
    vi.stubGlobal("fetch", fetcher);
    expect((await loadCatalog(undefined, "stream")).items).toEqual([stream]);
    expect(fetcher).toHaveBeenCalledWith("/custom/cache/catalog?renderer=stream", expect.anything());
    fetcher.mockResolvedValue(Response.json({ scope: "host-cached-stream-resources", items: [item] }));
    await expect(loadCatalog(undefined, "stream")).rejects.toThrow("无效");
  });
  it("rejects a stream resource with the wrong SHA-256 before caching it", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => new Response(new Uint8Array(4))));
    await expect(precache({ scope: "host-cached-stream-resources", items: [{ ...item, key: "sha256/" + "a".repeat(64) }], totalBytes: 4 },
      new AbortController().signal, vi.fn())).rejects.toThrow("校验失败");
    expect(writeAsset).not.toHaveBeenCalled();
  });
  it("skips cached resources on a repeat download", async () => {
    vi.mocked(readAsset).mockResolvedValue({ bytes: new ArrayBuffer(4), type: "x", used: 1 });
    const fetcher = vi.fn(); vi.stubGlobal("fetch", fetcher);
    await precache({ scope: "host-cached-resources", items: [item], totalBytes: 4 }, new AbortController().signal, vi.fn());
    expect(fetcher).not.toHaveBeenCalled();
    expect(writeAsset).not.toHaveBeenCalled();
  });
  it("does not call an evicted or failed write a completed pack", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => new Response(new Uint8Array(4))));
    await expect(precache({ scope: "host-cached-resources", items: [item], totalBytes: 4 }, new AbortController().signal, vi.fn()))
      .rejects.toThrow("部分缓存未能保留");
    expect(writeAsset).toHaveBeenCalledWith("key", expect.objectContaining({ bytes: expect.any(ArrayBuffer) }), true);
  });
  it("refuses oversized packs before downloading", async () => {
    const fetcher = vi.fn(); vi.stubGlobal("fetch", fetcher);
    await expect(precache({ scope: "host-cached-resources", items: [item], totalBytes: 2147483649 }, new AbortController().signal, vi.fn())).rejects.toThrow("超过");
    expect(fetcher).not.toHaveBeenCalled();
  });
  it("honors cancellation before downloading", async () => {
    const stop = new AbortController(); stop.abort();
    await expect(precache({ scope: "host-cached-resources", items: [item], totalBytes: 4 }, stop.signal, vi.fn())).rejects.toThrow();
  });
});
