import { flushPromises, mount } from "@vue/test-utils";
import { nextTick } from "vue";
import { beforeEach, describe, expect, it, vi } from "vitest";
import CacheDownloadPanel from "./CacheDownloadPanel.vue";

const mocks = vi.hoisted(() => ({
  cacheStats: vi.fn(),
  cachePersistenceState: vi.fn(),
  requestCachePersistence: vi.fn(),
  refreshCacheLimit: vi.fn(async () => 5 * 1024 ** 3),
  subscribeCacheLimit: vi.fn(),
  clearAssetCache: vi.fn(),
  subscribeCacheStats: vi.fn(),
  loadCatalog: vi.fn(),
  precache: vi.fn()
}));

vi.mock("./assetCache", () => ({
  cacheLimit: 5 * 1024 * 1024 * 1024,
  cacheLimitLabel: "5 GiB",
  refreshCacheLimit: mocks.refreshCacheLimit,
  subscribeCacheLimit: mocks.subscribeCacheLimit,
  cacheStats: mocks.cacheStats,
  cachePersistenceState: mocks.cachePersistenceState,
  requestCachePersistence: mocks.requestCachePersistence,
  clearAssetCache: mocks.clearAssetCache,
  subscribeCacheStats: mocks.subscribeCacheStats
}));
vi.mock("./precache", () => ({ loadCatalog: mocks.loadCatalog, precache: mocks.precache,
  beginManualPrecache: () => {}, endManualPrecache: () => {} }));

beforeEach(() => {
  vi.clearAllMocks();
  mocks.cacheStats.mockResolvedValue({ bytes: 10 * 1048576, count: 2 });
  mocks.refreshCacheLimit.mockResolvedValue(5 * 1024 ** 3);
  mocks.subscribeCacheLimit.mockReturnValue(() => {});
  mocks.cachePersistenceState.mockResolvedValue("persistent");
  mocks.requestCachePersistence.mockResolvedValue("persistent");
  mocks.clearAssetCache.mockResolvedValue(undefined);
  mocks.subscribeCacheStats.mockReturnValue(() => {});
  mocks.loadCatalog.mockResolvedValue({ scope: "host-cached-stream-resources",
    items: [{ url: "/custom/cache/stream/a", key: "sha256/a", bytes: 4 }], totalBytes: 4 });
  mocks.precache.mockResolvedValue(undefined);
});

describe("CacheDownloadPanel", () => {
  it("shows the current cache size and persistence protection", async () => {
    const wrapper = mount(CacheDownloadPanel);
    await flushPromises();
    expect(wrapper.text()).toContain("网页缓存 10.0 MiB / 5 GiB（随浏览器可用配额动态调整）。");
    expect(wrapper.get('[data-testid="cache-persistence"]').text()).toContain("已启用持久存储保护");
    expect(wrapper.get('[data-testid="clear-cache"]').attributes("disabled")).toBeUndefined();
  });

  it("updates the displayed cache size when background predownloads add entries", async () => {
    let notify: ((stats: { bytes: number; count: number }) => void) | undefined;
    let limitListener: (limit: number) => void = () => {};
    mocks.subscribeCacheStats.mockImplementation((listener: typeof notify) => { notify = listener; return () => {}; });
    mocks.subscribeCacheLimit.mockImplementation((listener: (limit: number) => void) => { limitListener = listener; return () => {}; });
    const wrapper = mount(CacheDownloadPanel);
    await flushPromises();
    notify?.({ bytes: 50 * 1048576, count: 5 });
    await nextTick();
    expect(wrapper.text()).toContain("网页缓存 50.0 MiB / 5 GiB（随浏览器可用配额动态调整）。");
    const { cacheLimitLabel: label } = await import("./assetCache");
    limitListener(8 * 1024 ** 3);
    await nextTick();
    expect(wrapper.text()).toContain(`网页缓存 50.0 MiB / ${label}（随浏览器可用配额动态调整）。`);
    wrapper.unmount();
  });

  it("requests persistent storage when a predownload starts", async () => {
    const wrapper = mount(CacheDownloadPanel);
    await flushPromises();
    expect(mocks.refreshCacheLimit).toHaveBeenCalledTimes(1);
    mocks.refreshCacheLimit.mockClear();
    const button = wrapper.findAll("button").find(value => value.text() === "预下载新渲染器资源");
    await button!.trigger("click");
    await flushPromises();
    expect(mocks.requestCachePersistence).toHaveBeenCalledOnce();
    expect(mocks.refreshCacheLimit).toHaveBeenCalledOnce();
    expect(mocks.loadCatalog).toHaveBeenCalledOnce();
    expect(mocks.precache).toHaveBeenCalledOnce();
  });

  it("reports a partial predownload when the catalog exceeds the cache limit", async () => {
    mocks.loadCatalog.mockResolvedValue({ scope: "host-cached-stream-resources",
      items: [{ url: "/custom/cache/stream/a", key: "sha256/a", bytes: 5_500_000_000 },
        { url: "/custom/cache/stream/b", key: "sha256/b", bytes: 1_000_000_000 }], totalBytes: 6_500_000_000 });
    mocks.precache.mockImplementation(async (_catalog, _signal, _progress, options) => {
      const plan = { items: 1, bytes: 5_500_000_000, totalItems: 2, totalBytes: 6_500_000_000, partial: true };
      options?.onPlan?.(plan);
      return plan;
    });
    const wrapper = mount(CacheDownloadPanel);
    await flushPromises();
    const button = wrapper.findAll("button").find(value => value.text() === "预下载新渲染器资源");
    await button!.trigger("click");
    await flushPromises();
    expect(wrapper.get('[role="status"]').text()).toContain("超过 5 GiB 缓存上限");
  });

  it("requires confirmation and supports cancelling before clearing the cache", async () => {
    const wrapper = mount(CacheDownloadPanel);
    await flushPromises();
    await wrapper.get('[data-testid="clear-cache"]').trigger("click");
    expect(wrapper.get('[role="alertdialog"]').text()).toContain("主机缓存、Mod 和存档不受影响");
    expect(mocks.clearAssetCache).not.toHaveBeenCalled();
    await wrapper.get('[data-testid="cancel-clear"]').trigger("click");
    expect(wrapper.find('[role="alertdialog"]').exists()).toBe(false);
    expect(mocks.clearAssetCache).not.toHaveBeenCalled();
  });

  it("clears only after the explicit confirmation and reports the empty cache", async () => {
    const wrapper = mount(CacheDownloadPanel);
    await flushPromises();
    await wrapper.get('[data-testid="clear-cache"]').trigger("click");
    await wrapper.get('[data-testid="confirm-clear"]').trigger("click");
    await flushPromises();
    expect(mocks.clearAssetCache).toHaveBeenCalledOnce();
    expect(wrapper.text()).toContain("网页缓存 0.0 MiB / 5 GiB");
    expect(wrapper.get('[role="status"]').text()).toContain("网页资源缓存已清空");
  });
});
