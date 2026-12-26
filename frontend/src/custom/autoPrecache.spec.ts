import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  AUTO_BATCH_MAX_BYTES,
  AUTO_BATCH_MAX_ITEMS,
  AUTO_MAX_RTT_MS,
  AUTO_QUIET_MS,
  POST_ABORT_QUIET_MS,
  installAutoPrecache,
  pickAutoBatch
} from "./autoPrecache";

const KiB = 1024;
const item = (key: string, bytes = 1024, renderer = "classic") => ({
  url: renderer === "stream" ? `/custom/cache/stream/${key}` : `/custom/cache/res/${key}?b=v1`,
  key,
  bytes
});

function activityHarness() {
  let cb: (() => void) | undefined;
  const unsubscribe = vi.fn();
  return {
    emit: () => { cb?.(); },
    subscribe: vi.fn((listener: () => void) => {
      cb = listener;
      return () => { cb = undefined; unsubscribe(); };
    }),
    unsubscribe
  };
}

function gateHarness() {
  let manualListener: (() => void) | undefined;
  let rttListener: (() => void) | undefined;
  const unsubscribeManual = vi.fn();
  const unsubscribeRtt = vi.fn();
  return {
    emitManual: () => { manualListener?.(); },
    emitRtt: () => { rttListener?.(); },
    subscribeManual: vi.fn((listener: () => void) => {
      manualListener = listener;
      return () => { manualListener = undefined; unsubscribeManual(); };
    }),
    subscribeRtt: vi.fn((listener: () => void) => {
      rttListener = listener;
      return () => { rttListener = undefined; unsubscribeRtt(); };
    }),
    unsubscribeManual,
    unsubscribeRtt
  };
}

const catalogOf = (items: ReturnType<typeof item>[]) => async (
  _signal?: AbortSignal, renderer = "classic"
) => ({
  scope: renderer === "stream" ? "host-cached-stream-resources" : "host-cached-resources",
  items: renderer === "classic" ? items.filter(i => !i.url.startsWith("/custom/cache/stream/")) : items.filter(i => i.url.startsWith("/custom/cache/stream/")),
  totalBytes: items.reduce((sum, i) => sum + i.bytes, 0)
});

async function flushMicrotasks(): Promise<void> {
  for (let i = 0; i < 10; i++) await Promise.resolve();
}

describe("auto background predownload", () => {
  beforeEach(() => {
    vi.useFakeTimers();
    Object.defineProperty(document, "hidden", { configurable: true, value: false });
  });
  afterEach(() => { vi.useRealTimers(); vi.restoreAllMocks(); vi.unstubAllGlobals(); });

  it("packs small batches within the 2-item / 512 KiB budgets and falls back to one large item", () => {
    expect(AUTO_BATCH_MAX_ITEMS).toBe(2);
    expect(AUTO_BATCH_MAX_BYTES).toBe(512 * 1024);
    expect(AUTO_QUIET_MS).toBe(4_000);
    expect(POST_ABORT_QUIET_MS).toBe(6_000);

    const items = [
      item("a", 200 * KiB), item("huge", 600 * KiB), item("b", 300 * KiB), item("c", 100 * KiB)
    ];
    const batch = pickAutoBatch(items);
    expect(batch.map(i => i.key)).toEqual(["a", "b"]);
    expect(batch.reduce((sum, i) => sum + i.bytes, 0)).toBeLessThanOrEqual(AUTO_BATCH_MAX_BYTES);

    // Oversized items are skipped while later small items still fit the byte budget.
    expect(pickAutoBatch([item("big", 300 * KiB), item("bigger", 300 * KiB), item("ok", 200 * KiB)], 5)
      .map(i => i.key)).toEqual(["big", "ok"]);
    expect(pickAutoBatch([item("exact", 512 * KiB)]).map(i => i.key)).toEqual(["exact"]);
    // Once only large items remain, the cap no longer drops them: take the smallest as a one-item batch.
    expect(pickAutoBatch([item("only-big", 512 * KiB + 1)]).map(i => i.key)).toEqual(["only-big"]);
    expect(pickAutoBatch([item("large-b", 2 * 1024 * KiB), item("large-a", 600 * KiB)])
      .map(i => i.key)).toEqual(["large-a"]);
  });

  it("prefetches missing items in quiet windows with pin:false and small batches", async () => {
    const stored = new Set<string>();
    const loadCatalog = vi.fn(catalogOf([item("a"), item("b"), item("c", 1024, "stream")]));
    const precache = vi.fn(async (catalog: { items: { key: string }[]; totalBytes: number },
      _signal?: AbortSignal, _progress?: unknown, _options?: { pin?: boolean }) => {
      for (const entry of catalog.items) stored.add(entry.key);
      return { items: catalog.items.length, bytes: catalog.items.length * 1024,
        totalItems: catalog.items.length, totalBytes: catalog.items.length * 1024, partial: false };
    });
    const persist = vi.fn(async () => true);
    const activity = activityHarness();
    const stop = installAutoPrecache({
      loadCatalog: loadCatalog as never,
      precache: precache as never,
      existingAssetKeys: async keys => new Set(keys.filter(key => stored.has(key))),
      isManualRunning: () => false,
      persist,
      subscribeActivity: activity.subscribe,
      getMeasuredRttMs: () => null
    });
    try {
      window.dispatchEvent(new Event("keydown"));
      window.dispatchEvent(new Event("pointerdown"));
      expect(persist).toHaveBeenCalledTimes(1);

      await vi.advanceTimersByTimeAsync(AUTO_QUIET_MS - 1);
      expect(precache).not.toHaveBeenCalled();
      await vi.advanceTimersByTimeAsync(1);
      await flushMicrotasks();
      expect(precache).toHaveBeenCalledTimes(1);
      expect(precache.mock.calls[0]![0].items.length).toBeLessThanOrEqual(2);

      await vi.advanceTimersByTimeAsync(AUTO_QUIET_MS);
      await flushMicrotasks();
      expect(stored.size).toBe(3);
      for (const call of precache.mock.calls) {
        expect(call[3]).toMatchObject({ pin: false });
        expect(call[0].items.length).toBeLessThanOrEqual(2);
        expect(call[0].totalBytes).toBeLessThanOrEqual(AUTO_BATCH_MAX_BYTES);
      }
      stop();
      expect(activity.unsubscribe).toHaveBeenCalledTimes(1);
    } finally { stop(); }
  });

  it("drains items above the small-batch byte cap and loads the catalog only once per idle run", async () => {
    const items = [
      item("huge-a", AUTO_BATCH_MAX_BYTES + 1),
      item("huge-b", 2 * 1024 * KiB),
      item("huge-c", 700 * KiB)
    ];
    const stored = new Set<string>();
    const loadCatalog = vi.fn(catalogOf(items));
    const precache = vi.fn(async (catalog: { items: { key: string; bytes: number }[]; totalBytes: number }) => {
      for (const entry of catalog.items) stored.add(entry.key);
      return { items: catalog.items.length, bytes: catalog.items.reduce((sum, entry) => sum + entry.bytes, 0),
        totalItems: catalog.items.length, totalBytes: catalog.totalBytes, partial: false };
    });
    const activity = activityHarness();
    const stop = installAutoPrecache({
      loadCatalog: loadCatalog as never,
      precache: precache as never,
      existingAssetKeys: async keys => new Set(keys.filter(key => stored.has(key))),
      isManualRunning: () => false,
      persist: vi.fn(async () => true),
      subscribeActivity: activity.subscribe,
      getMeasuredRttMs: () => null
    });
    try {
      await vi.advanceTimersByTimeAsync(AUTO_QUIET_MS);
      await flushMicrotasks();
      for (let i = 0; i < 3; i++) { await vi.advanceTimersByTimeAsync(1); await flushMicrotasks(); }
      expect(precache).toHaveBeenCalledTimes(3);
      expect(precache.mock.calls.map(call => (call[0] as { items: { key: string }[] }).items.map(i => i.key)))
        .toEqual([["huge-a"], ["huge-c"], ["huge-b"]]);
      expect(stored.size).toBe(3);
      expect(loadCatalog).toHaveBeenCalledTimes(2); // classic + stream once for the whole idle drain

      activity.emit();
      await vi.advanceTimersByTimeAsync(60_000);
      expect(precache).toHaveBeenCalledTimes(3);
      expect(loadCatalog).toHaveBeenCalledTimes(2);
    } finally { stop(); }
  });

  it("resets the single idle debounce timer on external activity and waits quietMs of silence", async () => {
    const precache = vi.fn(async (catalog: { items: { key: string }[] }) => ({
      items: catalog.items.length, bytes: 0, totalItems: catalog.items.length, totalBytes: 0, partial: false
    }));
    const activity = activityHarness();
    const stop = installAutoPrecache({
      loadCatalog: catalogOf([item("a")]) as never,
      precache: precache as never,
      existingAssetKeys: async () => new Set(),
      isManualRunning: () => false,
      persist: vi.fn(async () => true),
      subscribeActivity: activity.subscribe,
      getMeasuredRttMs: () => null
    });
    try {
      await vi.advanceTimersByTimeAsync(3_000);
      activity.emit();
      await vi.advanceTimersByTimeAsync(AUTO_QUIET_MS - 1);
      expect(precache).not.toHaveBeenCalled();
      await vi.advanceTimersByTimeAsync(1);
      await flushMicrotasks();
      expect(precache).toHaveBeenCalledTimes(1);
    } finally { stop(); }
  });

  it("immediately aborts an in-flight batch on external realtime activity and does not restart during cooldown", async () => {
    const signals: AbortSignal[] = [];
    const precache = vi.fn((_catalog: unknown, signal?: AbortSignal) => new Promise((_resolve, reject) => {
      signals.push(signal!);
      const fail = () => reject(new DOMException("aborted", "AbortError"));
      if (signal?.aborted) fail();
      else signal?.addEventListener("abort", fail, { once: true });
    }));
    const loadCatalog = vi.fn(catalogOf([item("a", 100 * KiB), item("b", 100 * KiB)]));
    const activity = activityHarness();
    const stop = installAutoPrecache({
      loadCatalog: loadCatalog as never,
      precache: precache as never,
      existingAssetKeys: async () => new Set(),
      isManualRunning: () => false,
      persist: vi.fn(async () => true),
      subscribeActivity: activity.subscribe,
      getMeasuredRttMs: () => null
    });
    try {
      await vi.advanceTimersByTimeAsync(AUTO_QUIET_MS);
      await flushMicrotasks();
      expect(precache).toHaveBeenCalledTimes(1);
      expect(signals[0]!.aborted).toBe(false);

      activity.emit(); // e.g. a WebSocket delta frame arrives mid-download
      expect(signals[0]!.aborted).toBe(true); // synchronous abort, before any timer runs
      await vi.advanceTimersByTimeAsync(0);
      await flushMicrotasks();

      await vi.advanceTimersByTimeAsync(POST_ABORT_QUIET_MS - 1);
      expect(precache).toHaveBeenCalledTimes(1);

      await vi.advanceTimersByTimeAsync(1);
      await flushMicrotasks();
      expect(precache).toHaveBeenCalledTimes(2);
      expect(signals[1]!.aborted).toBe(false);
    } finally { stop(); }
  });

  it("does not start when measured RTT exceeds 120ms and resumes when RTT recovers, while unknown RTT is allowed", async () => {
    let rtt = 180;
    const precache = vi.fn(async (catalog: { items: { key: string }[] }) => ({
      items: catalog.items.length, bytes: 0, totalItems: catalog.items.length, totalBytes: 0, partial: false
    }));
    const activity = activityHarness();
    const stop = installAutoPrecache({
      loadCatalog: catalogOf([item("a")]) as never,
      precache: precache as never,
      existingAssetKeys: async () => new Set(),
      isManualRunning: () => false,
      persist: vi.fn(async () => true),
      subscribeActivity: activity.subscribe,
      getMeasuredRttMs: () => rtt
    });
    try {
      expect(AUTO_MAX_RTT_MS).toBe(120);
      await vi.advanceTimersByTimeAsync(60_000);
      expect(precache).not.toHaveBeenCalled();

      rtt = 120; // exactly at threshold is still allowed
      activity.emit();
      await vi.advanceTimersByTimeAsync(AUTO_QUIET_MS);
      await flushMicrotasks();
      expect(precache).toHaveBeenCalledTimes(1);
    } finally { stop(); }

    vi.stubGlobal("navigator", { onLine: true, connection: { effectiveType: "4g", saveData: false } });
    const zeroRttPrecache = vi.fn(async () => ({ items: 1, bytes: 1024, totalItems: 1, totalBytes: 1024, partial: false }));
    const stopZero = installAutoPrecache({
      loadCatalog: catalogOf([item("z")]) as never,
      precache: zeroRttPrecache as never,
      existingAssetKeys: async () => new Set(),
      isManualRunning: () => false,
      persist: vi.fn(async () => true),
      subscribeActivity: activityHarness().subscribe,
      getMeasuredRttMs: () => 0
    });
    try {
      await vi.advanceTimersByTimeAsync(AUTO_QUIET_MS + 100);
      await flushMicrotasks();
      expect(zeroRttPrecache).toHaveBeenCalledTimes(1); // rtt <= 0 means unmeasured and does not block
    } finally { stopZero(); }
  });

  it("stays paused on saveData or 2g connections and while offline", async () => {
    for (const connection of [{ effectiveType: "4g", saveData: true }, { effectiveType: "2g", saveData: false }]) {
      vi.stubGlobal("navigator", { onLine: true, connection });
      const precache = vi.fn();
      const stop = installAutoPrecache({
        quietMs: 500,
        loadCatalog: vi.fn(catalogOf([item("a")])) as never,
        precache: precache as never,
        existingAssetKeys: async () => new Set(),
        isManualRunning: () => false,
        persist: vi.fn(async () => true),
        subscribeActivity: activityHarness().subscribe,
        getMeasuredRttMs: () => null
      });
      try {
        await vi.advanceTimersByTimeAsync(20_000);
        expect(precache).not.toHaveBeenCalled();
      } finally { stop(); }
    }

    vi.stubGlobal("navigator", { onLine: true, connection: { effectiveType: "4g", saveData: false } });
    const offlinePrecache = vi.fn(async (catalog: { items: { key: string }[] }) => ({
      items: catalog.items.length, bytes: 0, totalItems: catalog.items.length, totalBytes: 0, partial: false
    }));
    const stopOffline = installAutoPrecache({
      quietMs: 1_000,
      loadCatalog: vi.fn(catalogOf([item("a")])) as never,
      precache: offlinePrecache as never,
      existingAssetKeys: async () => new Set(),
      isManualRunning: () => false,
      persist: vi.fn(async () => true),
      subscribeActivity: activityHarness().subscribe,
      getMeasuredRttMs: () => null
    });
    try {
      window.dispatchEvent(new Event("offline"));
      await vi.advanceTimersByTimeAsync(20_000);
      expect(offlinePrecache).not.toHaveBeenCalled();
      window.dispatchEvent(new Event("online"));
      await vi.advanceTimersByTimeAsync(1_000);
      await flushMicrotasks();
      expect(offlinePrecache).toHaveBeenCalledTimes(1);
    } finally { stopOffline(); }
  });

  it("keeps manual predownload and hidden document pauses", async () => {
    const precache = vi.fn();
    let manual = true;
    Object.defineProperty(document, "hidden", { configurable: true, value: false });
    const stop = installAutoPrecache({
      quietMs: 1_000,
      loadCatalog: vi.fn(catalogOf([item("a")])) as never,
      precache: precache as never,
      existingAssetKeys: async () => new Set(),
      isManualRunning: () => manual,
      persist: vi.fn(async () => true),
      subscribeActivity: activityHarness().subscribe,
      getMeasuredRttMs: () => null
    });
    try {
      await vi.advanceTimersByTimeAsync(10_000);
      expect(precache).not.toHaveBeenCalled();
      manual = false;
      document.dispatchEvent(new Event("visibilitychange"));
      Object.defineProperty(document, "hidden", { configurable: true, value: true });
      document.dispatchEvent(new Event("visibilitychange"));
      await vi.advanceTimersByTimeAsync(10_000);
      expect(precache).not.toHaveBeenCalled();
    } finally { stop(); }
  });

  it("resumes after a manual predownload ends without waiting for another activity event", async () => {
    let manual = true;
    const gates = gateHarness();
    const precache = vi.fn(async (catalog: { items: { key: string }[] }) => ({
      items: catalog.items.length, bytes: 0, totalItems: catalog.items.length, totalBytes: 0, partial: false
    }));
    const stop = installAutoPrecache({
      quietMs: 100,
      loadCatalog: catalogOf([item("a")]) as never,
      precache: precache as never,
      existingAssetKeys: async () => new Set(),
      isManualRunning: () => manual,
      persist: vi.fn(async () => true),
      subscribeActivity: activityHarness().subscribe,
      subscribeManual: gates.subscribeManual,
      subscribeRtt: gates.subscribeRtt,
      getMeasuredRttMs: () => null
    });
    try {
      await vi.advanceTimersByTimeAsync(5_000);
      expect(precache).not.toHaveBeenCalled();
      manual = false;
      gates.emitManual();
      await vi.advanceTimersByTimeAsync(49);
      expect(precache).not.toHaveBeenCalled();
      await vi.advanceTimersByTimeAsync(1);
      await flushMicrotasks();
      expect(precache).toHaveBeenCalledTimes(1);
    } finally { stop(); }
    expect(gates.unsubscribeManual).toHaveBeenCalledTimes(1);
    expect(gates.unsubscribeRtt).toHaveBeenCalledTimes(1);
  });

  it("aborts an in-flight batch when manual predownload starts and resumes after it ends", async () => {
    let manual = false;
    const gates = gateHarness();
    const signals: AbortSignal[] = [];
    const precache = vi.fn((_catalog: unknown, signal?: AbortSignal) => new Promise((_resolve, reject) => {
      signals.push(signal!);
      const fail = () => reject(new DOMException("aborted", "AbortError"));
      if (signal?.aborted) fail();
      else signal?.addEventListener("abort", fail, { once: true });
    }));
    const stop = installAutoPrecache({
      quietMs: 100,
      loadCatalog: catalogOf([item("a")]) as never,
      precache: precache as never,
      existingAssetKeys: async () => new Set(),
      isManualRunning: () => manual,
      persist: vi.fn(async () => true),
      subscribeActivity: activityHarness().subscribe,
      subscribeManual: gates.subscribeManual,
      subscribeRtt: gates.subscribeRtt,
      getMeasuredRttMs: () => null
    });
    try {
      await vi.advanceTimersByTimeAsync(100);
      await flushMicrotasks();
      expect(precache).toHaveBeenCalledTimes(1);
      manual = true;
      gates.emitManual();
      expect(signals[0]!.aborted).toBe(true);
      await vi.advanceTimersByTimeAsync(10_000);
      await flushMicrotasks();
      expect(precache).toHaveBeenCalledTimes(1);
      manual = false;
      gates.emitManual();
      await vi.advanceTimersByTimeAsync(50);
      await flushMicrotasks();
      expect(precache).toHaveBeenCalledTimes(2);
    } finally { stop(); }
  });

  it("pauses and resumes on RTT gate changes without treating low RTT updates as activity", async () => {
    let rtt = 180;
    const gates = gateHarness();
    const precache = vi.fn(async (catalog: { items: { key: string }[] }) => ({
      items: catalog.items.length, bytes: 0, totalItems: catalog.items.length, totalBytes: 0, partial: false
    }));
    const stop = installAutoPrecache({
      quietMs: 100,
      loadCatalog: catalogOf([item("a")]) as never,
      precache: precache as never,
      existingAssetKeys: async () => new Set(),
      isManualRunning: () => false,
      persist: vi.fn(async () => true),
      subscribeActivity: activityHarness().subscribe,
      subscribeManual: gates.subscribeManual,
      subscribeRtt: gates.subscribeRtt,
      getMeasuredRttMs: () => rtt
    });
    try {
      await vi.advanceTimersByTimeAsync(500);
      expect(precache).not.toHaveBeenCalled();
      rtt = 80;
      gates.emitRtt();
      await vi.advanceTimersByTimeAsync(50);
      await flushMicrotasks();
      expect(precache).toHaveBeenCalledTimes(1);

      // Once satisfied, low-RTT samples neither reset anything nor run a catalog check.
      rtt = 40;
      gates.emitRtt();
      await vi.advanceTimersByTimeAsync(10_000);
      expect(precache).toHaveBeenCalledTimes(1);
    } finally { stop(); }
  });

  it("does not let cooperative gate aborts inflate the backoff for a real failure", async () => {
    let manual = false;
    const gates = gateHarness();
    const signals: AbortSignal[] = [];
    const precache = vi.fn((_catalog: unknown, signal?: AbortSignal) => {
      if (signals.length === 0) {
        return new Promise((_resolve, reject) => {
          signals.push(signal!);
          signal?.addEventListener("abort", () => reject(new DOMException("aborted", "AbortError")), { once: true });
        });
      }
      return Promise.reject(new Error("real failure"));
    });
    const stop = installAutoPrecache({
      quietMs: 100,
      loadCatalog: catalogOf([item("a")]) as never,
      precache: precache as never,
      existingAssetKeys: async () => new Set(),
      isManualRunning: () => manual,
      persist: vi.fn(async () => true),
      subscribeActivity: activityHarness().subscribe,
      subscribeManual: gates.subscribeManual,
      subscribeRtt: gates.subscribeRtt,
      getMeasuredRttMs: () => null
    });
    try {
      await vi.advanceTimersByTimeAsync(100);
      await flushMicrotasks();
      manual = true;
      gates.emitManual();
      expect(signals[0]!.aborted).toBe(true);
      await vi.advanceTimersByTimeAsync(0);
      await flushMicrotasks();
      manual = false;
      gates.emitManual();
      await vi.advanceTimersByTimeAsync(50);
      await flushMicrotasks();
      expect(precache).toHaveBeenCalledTimes(2); // the first real failure
      await vi.advanceTimersByTimeAsync(99);
      expect(precache).toHaveBeenCalledTimes(2);
      await vi.advanceTimersByTimeAsync(1);
      await flushMicrotasks();
      expect(precache).toHaveBeenCalledTimes(3);
    } finally { stop(); }
  });

  it("defers a skipped partial item behind active work and retries it with backoff instead of marking satisfied", async () => {
    const stored = new Set<string>();
    const items = [item("gone"), item("ok"), item("later-1"), item("later-2")];
    const loadCatalog = vi.fn(catalogOf(items));
    const precache = vi.fn(async (batch: { items: { key: string; bytes: number }[]; totalBytes: number }) => {
      for (const entry of batch.items) if (entry.key !== "gone") stored.add(entry.key);
      const kept = batch.items.filter(entry => stored.has(entry.key));
      return { items: kept.length, bytes: kept.reduce((sum, entry) => sum + entry.bytes, 0),
        totalItems: batch.items.length, totalBytes: batch.totalBytes, partial: kept.length < batch.items.length };
    });
    const stop = installAutoPrecache({
      quietMs: 100,
      loadCatalog: loadCatalog as never,
      precache: precache as never,
      existingAssetKeys: async keys => new Set(keys.filter(key => stored.has(key))),
      verifyAsset: async key => stored.has(key),
      isManualRunning: () => false,
      persist: vi.fn(async () => true),
      subscribeActivity: activityHarness().subscribe,
      getMeasuredRttMs: () => null
    });
    try {
      for (let i = 0; i < 300 && precache.mock.calls.length < 3; i++) {
        await vi.advanceTimersByTimeAsync(5);
        await flushMicrotasks();
      }
      const attempts = precache.mock.calls.map(call =>
        (call[0] as { items: { key: string }[] }).items.map(entry => entry.key));
      expect(attempts.slice(0, 3)).toEqual([["gone", "ok"], ["later-1", "later-2"], ["gone"]]);
      expect(stored).toEqual(new Set(["ok", "later-1", "later-2"]));
      expect(loadCatalog).toHaveBeenCalledTimes(2); // no extra catalog reload for a deferred retry
      expect(precache).toHaveBeenCalledTimes(3);
      await vi.advanceTimersByTimeAsync(49);
      await flushMicrotasks();
      expect(precache).toHaveBeenCalledTimes(3);
    } finally { stop(); }
  });

  it("rotates a failing deferred item behind its healthy peer without sweeping the active queue", async () => {
    const stored = new Set<string>();
    const items = [item("gone-1"), item("gone-2"), item("ok-1"), item("ok-2")];
    const loadCatalog = vi.fn(catalogOf(items));
    const precache = vi.fn(async (batch: { items: { key: string; bytes: number }[]; totalBytes: number }) => {
      const keys = batch.items.map(entry => entry.key);
      if (keys.includes("gone-1") && keys.length === 1) throw new Error("gone-1 is permanently bad");
      if (keys.includes("gone-1")) {
        return { items: 0, bytes: 0, totalItems: batch.items.length, totalBytes: batch.totalBytes, partial: true };
      }
      for (const entry of batch.items) stored.add(entry.key);
      return { items: batch.items.length, bytes: batch.totalBytes,
        totalItems: batch.items.length, totalBytes: batch.totalBytes, partial: false };
    });
    const stop = installAutoPrecache({
      quietMs: 100,
      loadCatalog: loadCatalog as never,
      precache: precache as never,
      existingAssetKeys: async keys => new Set(keys.filter(key => stored.has(key))),
      verifyAsset: async key => stored.has(key),
      isManualRunning: () => false,
      persist: vi.fn(async () => true),
      subscribeActivity: activityHarness().subscribe,
      getMeasuredRttMs: () => null
    });
    try {
      for (let i = 0; i < 400 && !(stored.has("gone-2") && precache.mock.calls.length >= 5); i++) {
        await vi.advanceTimersByTimeAsync(5);
        await flushMicrotasks();
      }
      const attempts = precache.mock.calls.map(call =>
        (call[0] as { items: { key: string }[] }).items.map(entry => entry.key));
      expect(attempts.slice(0, 5)).toEqual([
        ["gone-1", "gone-2"], ["ok-1", "ok-2"], ["gone-1"], ["gone-2"], ["gone-1"]
      ]);
      expect(stored).toEqual(new Set(["ok-1", "ok-2", "gone-2"]));
      expect(precache).toHaveBeenCalledTimes(5);
      await vi.advanceTimersByTimeAsync(49);
      await flushMicrotasks();
      expect(precache).toHaveBeenCalledTimes(5);
    } finally { stop(); }
  });
});
