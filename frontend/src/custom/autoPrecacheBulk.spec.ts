import { IDBDatabase, IDBFactory } from "fake-indexeddb";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import { installAutoPrecache } from "./autoPrecache";
import { writeAsset } from "./assetCache";

const presentItems = Array.from({ length: 32 }, (_, index) => ({
  url: `/custom/cache/res/present-${index}?b=v1`,
  key: `present-${index}`,
  bytes: 1
}));
const missingItem = { url: "/custom/cache/res/missing?b=v1", key: "missing", bytes: 1 };

describe("auto precache bulk existence scan", () => {
  let stopAuto: (() => void) | undefined;

  beforeEach(async () => {
    vi.stubGlobal("indexedDB", new IDBFactory());
    Object.defineProperty(document, "hidden", { configurable: true, value: false });
    for (const item of presentItems) {
      await writeAsset(item.key, { bytes: new Uint8Array(1).buffer, type: "application/octet-stream", used: 1 });
    }
  });

  afterEach(() => {
    stopAuto?.();
    stopAuto = undefined;
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  });

  it("finds one missing key in a 33-item catalog with a bounded number of size-store transactions", async () => {
    const transaction = vi.spyOn(IDBDatabase.prototype, "transaction");
    const precache = vi.fn(async (catalog: { items: { key: string }[]; totalBytes: number }) => ({
      items: catalog.items.length,
      bytes: catalog.items.length,
      totalItems: catalog.items.length,
      totalBytes: catalog.totalBytes,
      partial: false
    }));
    stopAuto = installAutoPrecache({
      loadCatalog: async (_signal, renderer = "classic") => renderer === "classic"
        ? { scope: "host-cached-resources", items: [...presentItems, missingItem], totalBytes: 33 }
        : { scope: "host-cached-stream-resources", items: [], totalBytes: 0 },
      precache: precache as never,
      persist: async () => true,
      isManualRunning: () => false,
      subscribeActivity: () => () => {},
      getMeasuredRttMs: () => null,
      quietMs: 5
    });

    await vi.waitFor(() => expect(precache).toHaveBeenCalledTimes(1), { timeout: 2_000, interval: 10 });
    expect(precache.mock.calls[0]![0].items.map(item => item.key)).toEqual(["missing"]);
    const sizeTransactions = transaction.mock.calls.filter(([stores]) =>
      stores === "sizes" || (Array.isArray(stores) && stores.includes("sizes")));
    expect(sizeTransactions.length).toBeLessThanOrEqual(2);
  });
});
