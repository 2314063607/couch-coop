import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { installAutoPrecache, pickAutoBatch } from "./autoPrecache";
import { traffic } from "./traffic";

const item = (key: string, bytes = 1024, renderer = "classic") => ({
  url: renderer === "stream" ? `/custom/cache/stream/${key}` : `/custom/cache/res/${key}?b=v1`,
  key,
  bytes
});

describe("auto background predownload", () => {
  beforeEach(() => {
    vi.useFakeTimers();
    Object.defineProperty(document, "hidden", { configurable: true, value: false });
  });
  afterEach(() => { vi.useRealTimers(); vi.restoreAllMocks(); vi.unstubAllGlobals(); });

  it("packs small batches within item and byte budgets", () => {
    const items = [item("a", 10), item("big", 999), item("b", 8), item("c", 8)];
    expect(pickAutoBatch(items, 3, 20).map(i => i.key)).toEqual(["a", "b"]);
  });

  it("prefetches missing items in idle windows with pin:false and waits through busy traffic", async () => {
    const stored = new Set<string>();
    const loadCatalog = vi.fn(async (_s?: AbortSignal, renderer = "classic") => ({
      scope: renderer === "stream" ? "host-cached-stream-resources" : "host-cached-resources",
      items: renderer === "classic" ? [item("a"), item("b")] : [item("c", 1024, "stream")],
      totalBytes: 3 * 1024
    }));
    const precache = vi.fn(async (catalog: { items: { key: string }[] },
      _signal?: AbortSignal, _progress?: unknown, _options?: { pin?: boolean }) => {
      for (const entry of catalog.items) stored.add(entry.key);
      return { items: catalog.items.length, bytes: catalog.items.length * 1024,
        totalItems: catalog.items.length, totalBytes: catalog.items.length * 1024, partial: false };
    });
    const persist = vi.fn(async () => true);
    const stop = installAutoPrecache({
      quietMs: 1000,
      loadCatalog: loadCatalog as never,
      precache: precache as never,
      hasAsset: async key => stored.has(key),
      isManualRunning: () => false,
      persist
    });
    try {
      window.dispatchEvent(new Event("pointerdown"));
      expect(persist).toHaveBeenCalledTimes(1);

      await vi.advanceTimersByTimeAsync(500);
      expect(precache).not.toHaveBeenCalled();
      traffic.received += 128; // network traffic resets the quiet window
      await vi.advanceTimersByTimeAsync(0);
      await vi.advanceTimersByTimeAsync(900);
      expect(precache).not.toHaveBeenCalled();

      // Quiet long enough for classic batch, post-batch settle, then stream batch.
      for (let i = 0; i < 12; i++) await vi.advanceTimersByTimeAsync(2000);
      expect(stored.size).toBe(3);
      for (const call of precache.mock.calls) expect(call[3]).toMatchObject({ pin: false });
    } finally { stop(); }
  });

  it("stays paused while offline or on a metered/2g connection", async () => {
    vi.stubGlobal("navigator", { onLine: true, connection: { effectiveType: "2g", saveData: false } });
    const precache = vi.fn();
    const stop = installAutoPrecache({
      quietMs: 500,
      loadCatalog: vi.fn(async () => ({ scope: "host-cached-resources", items: [item("a")], totalBytes: 4 })) as never,
      precache: precache as never,
      hasAsset: async () => false,
      isManualRunning: () => false,
      persist: vi.fn(async () => true)
    });
    try {
      await vi.advanceTimersByTimeAsync(20_000);
      expect(precache).not.toHaveBeenCalled();
      window.dispatchEvent(new Event("offline"));
      await vi.advanceTimersByTimeAsync(20_000);
      expect(precache).not.toHaveBeenCalled();
    } finally { stop(); }
  });
});
