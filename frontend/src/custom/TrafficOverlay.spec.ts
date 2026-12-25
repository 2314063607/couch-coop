import { flushPromises, mount } from "@vue/test-utils";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const net = vi.hoisted(() => ({
  rtt: null as number | null,
  listeners: new Set<() => void>(),
  emit() { for (const listener of [...this.listeners]) listener(); }
}));

vi.mock("./network", () => ({
  installNetwork: vi.fn(),
  getMeasuredRttMs: () => net.rtt,
  subscribeRealtimeActivity: (listener: () => void) => {
    net.listeners.add(listener);
    return () => { net.listeners.delete(listener); };
  }
}));
vi.mock("@/mirror/mirrorSettings", () => ({ mirrorSettings: { refreshRate: 12 } }));

beforeEach(() => {
  vi.resetModules();
  net.rtt = null;
  net.listeners.clear();
  document.documentElement.lang = "zh-Hans";
  localStorage.clear();
});

afterEach(() => {
  vi.useRealTimers();
  document.documentElement.lang = "en";
});

describe("RttWindow", () => {
  it("rejects invalid samples and computes nearest-rank p50/p95", async () => {
    const { RttWindow } = await import("./trafficRtt");
    const window = new RttWindow(50, 60_000);
    for (const bad of [-1, NaN, Infinity, 30_000]) {
      expect(window.record(bad, 1_000)).toBe(false);
    }
    expect(window.record(10, NaN)).toBe(false);
    expect(window.summary(1_000).currentMs).toBeNull();
    expect(window.summary(1_000).stale).toBe(true);

    for (let i = 1; i <= 10; i++) expect(window.record(i * 10, 1_000 + i)).toBe(true);
    const summary = window.summary(1_010);
    expect(summary.currentMs).toBe(100);
    expect(summary.p50).toBe(50);
    expect(summary.p95).toBe(100);
    expect(summary.count).toBe(10);
  });

  it("caps the window size and prunes expired samples using the monotonic clock", async () => {
    const { RttWindow } = await import("./trafficRtt");
    const capped = new RttWindow(3, 60_000);
    for (const value of [10, 20, 30, 40]) capped.record(value, value);
    const summary = capped.summary(40);
    expect(summary.count).toBe(3);
    expect(summary.currentMs).toBe(40);
    expect(summary.p50).toBe(30); // nearest-rank of [20, 30, 40] at index ceil(1.5)-1 = 1

    const aged = new RttWindow(50, 10_000);
    aged.record(20, 0);
    aged.record(40, 9_000);
    const fresh = aged.summary(11_000, 20_000);
    expect(fresh.count).toBe(1);
    expect(fresh.currentMs).toBe(40);
    expect(fresh.stale).toBe(false);

    const stale = aged.summary(30_000, 20_000);
    expect(stale.count).toBe(0);
    expect(stale.ageMs).toBe(21_000);
    expect(stale.stale).toBe(true);
  });
});

describe("createWsRttMonitor", () => {
  it("records only new passive RTT values from activity notifications and tracks staleness", async () => {
    const { createWsRttMonitor } = await import("./trafficRtt");
    let clock = 1_000;
    let measured: number | null = 30;
    let listener: (() => void) | undefined;
    const unsubscribe = vi.fn();
    const monitor = createWsRttMonitor({
      readRtt: () => measured,
      subscribe: cb => { listener = cb; return unsubscribe; },
      now: () => clock,
      staleMs: 15_000
    });

    monitor.start();
    expect(monitor.state.currentMs).toBe(30);
    expect(monitor.state.count).toBe(1);
    expect(monitor.state.stale).toBe(false);

    // Unrelated WS frames re-notify activity without changing getMeasuredRttMs: must not duplicate samples.
    for (let i = 0; i < 20; i++) listener!();
    expect(monitor.state.count).toBe(1);

    clock += 50;
    measured = 90;
    listener!();
    clock += 50;
    measured = 60;
    listener!();
    expect(monitor.state.count).toBe(3);
    expect(monitor.state.currentMs).toBe(60);
    expect(monitor.state.p50).toBe(60);

    // Negative/invalid readouts are ignored.
    measured = -5;
    listener!();
    expect(monitor.state.count).toBe(3);

    clock += 15_001;
    monitor.refresh();
    expect(monitor.state.stale).toBe(true);
    expect(monitor.state.ageMs).toBe(15_001);

    // Ref-counted subscription so multiple mounts do not tear each other down.
    monitor.start();
    monitor.stop();
    expect(unsubscribe).not.toHaveBeenCalled();
    monitor.stop();
    expect(unsubscribe).toHaveBeenCalledTimes(1);
  });
});

describe("buildRttDisplay and isZhLocale", () => {
  it("formats zh/en RTT lines, high-latency warning above 120ms, and stale hint", async () => {
    const { buildRttDisplay, isZhLocale } = await import("./trafficRtt");
    expect(isZhLocale("zh-Hans")).toBe(true);
    expect(isZhLocale("zh-CN")).toBe(true);
    expect(isZhLocale("en")).toBe(false);

    const normal = buildRttDisplay({ currentMs: 42.4, p50: 40.2, p95: 55.6, stale: false }, true);
    expect(normal.high).toBe(false);
    expect(normal.line).toBe("WS RTT 当前 42 ms · p50 40 ms / p95 56 ms");
    expect(normal.hint).toContain("RTT 为 WebSocket 探测往返延迟");
    expect(normal.hint).not.toContain("网络延迟偏高");

    const high = buildRttDisplay({ currentMs: 150, p50: 100, p95: 160, stale: false }, true);
    expect(high.high).toBe(true);
    expect(high.hint).toContain("网络延迟偏高");
    expect(high.hint).toContain("RTT 为 WebSocket 探测往返延迟");

    const en = buildRttDisplay({ currentMs: 45, p50: 40, p95: 50, stale: false }, false);
    expect(en.line).toContain("WS RTT 45 ms");
    expect(en.hint).toContain("RTT is WebSocket probe round-trip latency");

    const stale = buildRttDisplay({ currentMs: 40, p50: 40, p95: 40, stale: true }, true);
    expect(stale.stale).toBe(true);
    expect(stale.line).toContain("暂无实时数据");
    expect(stale.hint).toContain("延迟浮层");
  });
});

describe("TrafficOverlay.vue RTT display", () => {
  async function mountOverlay() {
    const { default: TrafficOverlay } = await import("./TrafficOverlay.vue");
    return mount(TrafficOverlay);
  }

  it("keeps collapsed one-line UI free of RTT and shows current/p50/p95 with hints when expanded", async () => {
    net.rtt = 35.6;
    const wrapper = await mountOverlay();
    const toggle = wrapper.get(".traffic-title button:last-child");
    expect(toggle.text()).toBe("流量约 0.00 MiB · 0.0 KiB/s");
    expect(wrapper.find('[data-testid="ws-rtt"]').exists()).toBe(false);
    expect(wrapper.text()).not.toContain("RTT");

    await toggle.trigger("click");
    expect(wrapper.get('[data-testid="ws-rtt"]').text()).toContain("WS RTT 当前 36 ms");
    expect(wrapper.get('[data-testid="ws-rtt"]').text()).toContain("p50 36 ms");
    expect(wrapper.get('[data-testid="ws-rtt"]').text()).toContain("p95 36 ms");
    expect(wrapper.get('[data-testid="ws-rtt-hint"]').text()).toContain("RTT 为 WebSocket 探测往返延迟");
    expect(wrapper.get('[data-testid="ws-rtt"]').classes()).not.toContain("ws-rtt-high");

    net.rtt = 185;
    net.emit();
    await flushPromises();
    expect(wrapper.get('[data-testid="ws-rtt"]').text()).toContain("185 ms");
    expect(wrapper.get('[data-testid="ws-rtt-hint"]').text()).toContain("网络延迟偏高");
    expect(wrapper.get('[data-testid="ws-rtt"]').classes()).toContain("ws-rtt-high");

    // Collapsing restores the compact header without RTT rows.
    await wrapper.get(".traffic-title button:last-child").trigger("click");
    expect(wrapper.find('[data-testid="ws-rtt"]').exists()).toBe(false);
    expect(wrapper.text()).not.toContain("RTT");
    wrapper.unmount();
  });

  it("renders English RTT copy when document lang is not zh and guides enabling probes when no RTT exists", async () => {
    document.documentElement.lang = "en";
    const wrapper = await mountOverlay();
    await wrapper.get(".traffic-title button:last-child").trigger("click");
    expect(wrapper.get('[data-testid="ws-rtt"]').text()).toContain("not available");
    expect(wrapper.get('[data-testid="ws-rtt-hint"]').text()).toContain("latency overlay");
    wrapper.unmount();
  });
});
